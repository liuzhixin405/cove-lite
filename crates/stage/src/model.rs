//! The model seen by the stage machine: a trait over [`cl_model::Client`] so the loop
//! can run against a scripted fake in tests.

use std::cell::RefCell;
use std::collections::VecDeque;

use cl_model::{
    ActionReply, ActionSet, CallOptions, CancellationToken, Client, Message, ModelError,
    ReasoningStats, Timings, UsageRecord,
};
use serde_json::Value;

/// One model call and an exact input count.
#[allow(async_fn_in_trait)]
pub trait Model {
    /// One action reply (0006 §1 `call`).
    async fn call(
        &self,
        messages: &[Message],
        actions: &ActionSet,
        opts: &CallOptions,
        cancel: &CancellationToken,
    ) -> Result<ActionReply, ModelError>;

    /// Exact input tokens of `messages` as the server renders them; `None` when the
    /// server cannot tell (the estimate is used then).
    async fn count(
        &self,
        messages: &[Message],
        thinking: Option<bool>,
        cancel: &CancellationToken,
    ) -> Option<usize>;
}

impl Model for Client {
    async fn call(
        &self,
        messages: &[Message],
        actions: &ActionSet,
        opts: &CallOptions,
        cancel: &CancellationToken,
    ) -> Result<ActionReply, ModelError> {
        Client::call(self, messages, actions, opts, cancel).await
    }

    async fn count(
        &self,
        messages: &[Message],
        thinking: Option<bool>,
        cancel: &CancellationToken,
    ) -> Option<usize> {
        self.count_rendered_with(messages, thinking, cancel)
            .await
            .ok()
    }
}

impl<T: Model + ?Sized> Model for &T {
    async fn call(
        &self,
        messages: &[Message],
        actions: &ActionSet,
        opts: &CallOptions,
        cancel: &CancellationToken,
    ) -> Result<ActionReply, ModelError> {
        (**self).call(messages, actions, opts, cancel).await
    }

    async fn count(
        &self,
        messages: &[Message],
        thinking: Option<bool>,
        cancel: &CancellationToken,
    ) -> Option<usize> {
        (**self).count(messages, thinking, cancel).await
    }
}

/// One scripted reply.
pub enum Scripted {
    /// An action object, validated against the stage's action set like a real reply.
    Action(Value),
    /// An error the call returns.
    Error(Box<dyn Fn() -> ModelError>),
    /// Cancels the token passed to the call and returns `Cancelled` (simulates Ctrl-C).
    Cancel,
}

/// What a scripted call saw.
#[derive(Clone, Debug)]
pub struct Seen {
    /// The action set name (`clarify`, `locate`, `execute`, `summarize`).
    pub stage: String,
    pub messages: Vec<Message>,
    pub thinking: Option<bool>,
    /// `CallOptions::schema_mode` / `require_action` of the call.
    pub schema_mode: Option<cl_model::SchemaMode>,
    pub require_action: Option<String>,
    pub require_notes: bool,
}

/// A fake model answering from a queue, for tests and dry runs. Reports plausible usage
/// (input = characters / 4) so the event log carries the same fields as a real run.
#[derive(Default)]
pub struct ScriptedModel {
    queue: RefCell<VecDeque<Scripted>>,
    seen: RefCell<Vec<Seen>>,
}

impl ScriptedModel {
    pub fn new(replies: impl IntoIterator<Item = Scripted>) -> Self {
        Self {
            queue: RefCell::new(replies.into_iter().collect()),
            seen: RefCell::new(Vec::new()),
        }
    }

    /// Scripted action objects.
    pub fn actions(values: impl IntoIterator<Item = Value>) -> Self {
        Self::new(values.into_iter().map(Scripted::Action))
    }

    pub fn push(&self, reply: Scripted) {
        self.queue.borrow_mut().push_back(reply);
    }

    pub fn remaining(&self) -> usize {
        self.queue.borrow().len()
    }

    pub fn seen(&self) -> Vec<Seen> {
        self.seen.borrow().clone()
    }
}

impl Model for ScriptedModel {
    async fn call(
        &self,
        messages: &[Message],
        actions: &ActionSet,
        opts: &CallOptions,
        cancel: &CancellationToken,
    ) -> Result<ActionReply, ModelError> {
        self.seen.borrow_mut().push(Seen {
            stage: actions.name.to_owned(),
            messages: messages.to_vec(),
            thinking: opts.thinking,
            schema_mode: opts.schema_mode,
            require_action: opts.require_action.clone(),
            require_notes: opts.require_notes,
        });
        let input: usize = messages.iter().map(|m| m.content.len() / 4 + 4).sum();
        let usage = UsageRecord {
            estimated_input_tokens: opts.estimated_input_tokens,
            estimated_exact: opts.estimated_exact,
            reported_input_tokens: Some(input as u64),
            output_tokens: Some(20),
            server_reported: true,
            timings: Some(Timings {
                cache_n: Some(0),
                prompt_n: Some(input as u64),
                ..Timings::default()
            }),
            finish_reason: Some("stop".into()),
            attempts: 1,
            ..UsageRecord::default()
        };
        let next = self.queue.borrow_mut().pop_front();
        match next {
            None => Err(ModelError::Network("scripted model: no reply left".into())),
            Some(Scripted::Error(make)) => Err(make()),
            Some(Scripted::Cancel) => {
                cancel.cancel();
                Err(ModelError::Cancelled)
            }
            Some(Scripted::Action(value)) => match actions.validate(&value) {
                Ok(action) => Ok(ActionReply {
                    action,
                    text: value.to_string(),
                    raw: value,
                    finish_reason: usage.finish_reason.clone(),
                    timings: usage.timings.clone(),
                    reasoning: ReasoningStats::default(),
                    usage,
                }),
                Err(errors) => Err(ModelError::InvalidAction {
                    action: value,
                    errors,
                    usage: Box::new(usage),
                }),
            },
        }
    }

    async fn count(
        &self,
        _messages: &[Message],
        _thinking: Option<bool>,
        _cancel: &CancellationToken,
    ) -> Option<usize> {
        None
    }
}
