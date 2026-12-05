//! The llama.cpp OpenAI-compatible client: streaming, cancellation, retry, timeouts
//! (0006 §1, §5, §7).
//!
//! Streaming and retry are adapted from cove src/model/provider.rs (`stream`) and
//! src/engine/agent.rs (`STREAM_RETRIES`, 2 s/4 s/8 s) @ c1af460.
//!
//! Only one request is in flight per `Client` (0006 §7): every request, probes
//! included, holds an internal async mutex, so concurrent callers are serialized.

use std::time::Instant;

use futures_util::StreamExt;
use serde_json::{Value, json};
use tokio::sync::Mutex;
use tokio_util::sync::CancellationToken;

use crate::actions::{ActionSet, ValidatedAction};
use crate::config::{CallOptions, ClientConfig, Message, OutputMode, Progress, TextFormat};
use crate::error::{BODY_SNIPPET, ModelError, TimeoutKind, classify_http};
use crate::props::{
    ServerProps, apply_template_body, parse_apply_template, parse_tokenize, tokenize_body,
};
use crate::sse::{Collected, Collector, Delta, SseDecoder, millis};
use crate::text::{extract_json_object, parse_hybrid};
use crate::usage::{ReasoningStats, Timings, UsageRecord};

/// A parsed, validated action and everything measured about the call.
#[derive(Clone, Debug)]
pub struct ActionReply {
    pub action: ValidatedAction,
    /// The object as decoded, before validation dropped foreign fields.
    pub raw: Value,
    /// The answer text with reasoning removed.
    pub text: String,
    pub usage: UsageRecord,
    pub finish_reason: Option<String>,
    pub timings: Option<Timings>,
    pub reasoning: ReasoningStats,
}

pub struct Client {
    config: ClientConfig,
    root: String,
    http: reqwest::Client,
    gate: Mutex<()>,
}

/// `http://host:port` from a base URL that may end in `/` or `/v1`.
pub fn server_root(base_url: &str) -> String {
    let trimmed = base_url.trim().trim_end_matches('/');
    trimmed
        .strip_suffix("/v1")
        .unwrap_or(trimmed)
        .trim_end_matches('/')
        .to_owned()
}

fn loopback(root: &str) -> bool {
    reqwest::Url::parse(root).is_ok_and(|url| {
        matches!(
            url.host_str(),
            Some("127.0.0.1" | "localhost" | "[::1]" | "::1")
        )
    })
}

impl Client {
    pub fn new(config: ClientConfig) -> Result<Self, ModelError> {
        let root = server_root(&config.base_url);
        let mut builder = reqwest::Client::builder().connect_timeout(config.timeouts.probe);
        if loopback(&root) {
            builder = builder.no_proxy();
        }
        let http = builder
            .build()
            .map_err(|err| ModelError::Network(format!("cannot build HTTP client: {err}")))?;
        Ok(Self {
            config,
            root,
            http,
            gate: Mutex::new(()),
        })
    }

    pub fn config(&self) -> &ClientConfig {
        &self.config
    }

    fn url(&self, path: &str) -> String {
        format!("{}{path}", self.root)
    }

    fn authorized(&self, request: reqwest::RequestBuilder) -> reqwest::RequestBuilder {
        match &self.config.api_key {
            Some(key) => request.bearer_auth(key),
            None => request,
        }
    }

    /// One small JSON request with the probe timeout; no retry.
    async fn probe_json(
        &self,
        path: &str,
        body: Option<&Value>,
        cancel: &CancellationToken,
    ) -> Result<Value, ModelError> {
        let _guard = tokio::select! {
            _ = cancel.cancelled() => return Err(ModelError::Cancelled),
            guard = self.gate.lock() => guard,
        };
        let request = match body {
            Some(body) => self.http.post(self.url(path)).json(body),
            None => self.http.get(self.url(path)),
        };
        let request = self.authorized(request).timeout(self.config.timeouts.probe);
        let response = tokio::select! {
            _ = cancel.cancelled() => return Err(ModelError::Cancelled),
            response = request.send() => response.map_err(network)?,
        };
        let status = response.status().as_u16();
        let bytes = tokio::select! {
            _ = cancel.cancelled() => return Err(ModelError::Cancelled),
            bytes = response.bytes() => bytes.map_err(network)?,
        };
        if !(200..300).contains(&status) {
            return Err(classify_http(
                status,
                &String::from_utf8_lossy(&bytes),
                &self.config.overflow_patterns,
            ));
        }
        serde_json::from_slice(&bytes)
            .map_err(|err| ModelError::Protocol(format!("{path} returned invalid JSON: {err}")))
    }

    /// `GET /props` (MVP: confirms llama.cpp and reads `n_ctx`, 0006 §2).
    pub async fn props(&self, cancel: &CancellationToken) -> Result<ServerProps, ModelError> {
        ServerProps::parse(&self.probe_json("/props", None, cancel).await?)
    }

    /// `POST /apply-template`: the prompt exactly as the chat template renders it.
    pub async fn render(
        &self,
        messages: &[Message],
        thinking: Option<bool>,
        cancel: &CancellationToken,
    ) -> Result<String, ModelError> {
        let body = apply_template_body(messages, self.template_kwargs(thinking));
        parse_apply_template(&self.probe_json("/apply-template", Some(&body), cancel).await?)
    }

    /// `POST /tokenize` of already rendered text.
    pub async fn count_tokens(
        &self,
        text: &str,
        cancel: &CancellationToken,
    ) -> Result<usize, ModelError> {
        parse_tokenize(
            &self
                .probe_json("/tokenize", Some(&tokenize_body(text)), cancel)
                .await?,
        )
    }

    /// Exact input tokens of `messages` (0002 §2): render, then tokenize, with the
    /// template default for thinking.
    pub async fn count_rendered(
        &self,
        messages: &[Message],
        cancel: &CancellationToken,
    ) -> Result<usize, ModelError> {
        self.count_rendered_with(messages, None, cancel).await
    }

    /// As `count_rendered`, with the same thinking switch as the call (it changes the
    /// rendered generation prompt of some templates).
    pub async fn count_rendered_with(
        &self,
        messages: &[Message],
        thinking: Option<bool>,
        cancel: &CancellationToken,
    ) -> Result<usize, ModelError> {
        let prompt = self.render(messages, thinking, cancel).await?;
        self.count_tokens(&prompt, cancel).await
    }

    fn template_kwargs(&self, thinking: Option<bool>) -> Option<Value> {
        let switch = &self.config.thinking;
        thinking.map(|on| {
            let value = if on { &switch.on } else { &switch.off };
            json!({ switch.key.clone(): value.clone() })
        })
    }

    /// The `/v1/chat/completions` body (0006 §5).
    pub fn request_body(
        &self,
        messages: &[Message],
        actions: &ActionSet,
        opts: &CallOptions,
    ) -> Value {
        let mut body = json!({
            "messages": messages,
            "stream": true,
            "stream_options": {"include_usage": true},
            "max_tokens": opts.max_tokens,
            "temperature": opts.temperature,
            "cache_prompt": self.config.cache_prompt,
        });
        if let Some(model) = &self.config.model {
            body["model"] = json!(model);
        }
        if let Some(slot) = opts.id_slot {
            body["id_slot"] = json!(slot);
        }
        if opts.mode == OutputMode::Schema {
            let mode = opts.schema_mode.unwrap_or(self.config.schema_mode);
            let schema = actions.schema_requiring(
                mode,
                self.config.schema_options,
                opts.require_action.as_deref(),
                opts.require_notes,
            );
            body["response_format"] = self
                .config
                .schema_wrapper
                .response_format(&format!("{}_action", actions.name), schema);
        }
        if let Some(kwargs) = self.template_kwargs(opts.thinking) {
            body["chat_template_kwargs"] = kwargs;
        }
        if let Some(object) = body.as_object_mut() {
            object.extend(opts.extra.clone());
        }
        body
    }

    /// One model call: stream, parse the action per `opts.mode`, validate it against
    /// `actions`. Network errors, stalls and 5xx are retried at the configured delays;
    /// 4xx never is.
    pub async fn call(
        &self,
        messages: &[Message],
        actions: &ActionSet,
        opts: &CallOptions,
        cancel: &CancellationToken,
    ) -> Result<ActionReply, ModelError> {
        let body = self.request_body(messages, actions, opts);
        let sent = match self.stream_with_retry(&body, opts, cancel).await {
            // The server's grammar sampler threw on this prompt, and the retries (other seeds)
            // failed alike: ask once without decoding constraints. The reply is parsed and
            // validated like any other.
            Err(ModelError::Http { status, body: detail })
                if status >= 500 && detail.contains("grammar") && body.get("response_format").is_some() =>
            {
                if let Some(progress) = &opts.progress {
                    let _ = progress.send(Progress::Retrying {
                        attempt: u32::try_from(self.config.retry.delays.len()).unwrap_or(u32::MAX) + 1,
                        delay: std::time::Duration::ZERO,
                        reason: "the server's grammar sampler failed; asking without decoding constraints".into(),
                    });
                }
                let mut plain = body.clone();
                if let Some(object) = plain.as_object_mut() {
                    object.remove("response_format");
                }
                self.stream_with_retry(&plain, opts, cancel).await?
            }
            other => other?,
        };
        let (collected, started, end, attempts) = sent;
        let mut usage = UsageRecord {
            estimated_input_tokens: opts.estimated_input_tokens,
            estimated_exact: opts.estimated_exact,
            timings: collected.timings.clone(),
            finish_reason: collected.finish_reason.clone(),
            reasoning: collected.reasoning.clone(),
            duration_ms: millis(end - started),
            first_token_ms: collected
                .first_token_at
                .map(|t| millis(t.saturating_duration_since(started))),
            attempts,
            content_chars: collected.answer.chars().count(),
            ..UsageRecord::default()
        };
        usage.fill_reported(collected.usage.as_ref());
        let answer = collected.answer;
        if collected.finish_reason.as_deref() == Some("length") {
            return Err(ModelError::ResponseTruncated {
                raw: answer,
                usage: Box::new(usage),
            });
        }
        let parsed = if answer.trim().is_empty() {
            Err("the reply has no answer text".to_owned())
        } else {
            match opts.mode {
                OutputMode::Schema | OutputMode::Text(TextFormat::Json) => {
                    extract_json_object(&answer).map_err(|e| e.0)
                }
                OutputMode::Text(TextFormat::Hybrid) => parse_hybrid(&answer).map_err(|e| e.0),
            }
        };
        let raw = match parsed {
            Ok(raw) => raw,
            Err(reason) => {
                return Err(ModelError::Unparseable {
                    reason,
                    raw: answer,
                    usage: Box::new(usage),
                });
            }
        };
        match actions.validate(&raw) {
            Ok(action) => Ok(ActionReply {
                action,
                raw,
                text: answer,
                finish_reason: usage.finish_reason.clone(),
                timings: usage.timings.clone(),
                reasoning: usage.reasoning.clone(),
                usage,
            }),
            Err(errors) => Err(ModelError::InvalidAction {
                action: raw,
                errors,
                usage: Box::new(usage),
            }),
        }
    }

    async fn stream_with_retry(
        &self,
        body: &Value,
        opts: &CallOptions,
        cancel: &CancellationToken,
    ) -> Result<(Collected, Instant, Instant, u32), ModelError> {
        let _guard = tokio::select! {
            _ = cancel.cancelled() => return Err(ModelError::Cancelled),
            guard = self.gate.lock() => guard,
        };
        let delays = &self.config.retry.delays;
        let mut retries = 0usize;
        // A server error can depend on the sampled sequence (a llama.cpp grammar exception on
        // one particular token path): the same seed would sample, and fail, the same way.
        let mut body = body.clone();
        let base_seed = body.get("seed").and_then(Value::as_i64);
        loop {
            let started = Instant::now();
            let error = match self.stream_once(&body, opts, cancel, started).await {
                Ok(collected) => {
                    let attempts = u32::try_from(retries).unwrap_or(u32::MAX) + 1;
                    return Ok((collected, started, Instant::now(), attempts));
                }
                Err(err) => err,
            };
            if !error.retryable() || retries >= delays.len() {
                return Err(error);
            }
            let delay = delays[retries];
            retries += 1;
            if let (Some(seed), ModelError::Http { .. }) = (base_seed, &error) {
                body["seed"] = json!(seed.wrapping_add(retries as i64));
            }
            if let Some(progress) = &opts.progress {
                let _ = progress.send(Progress::Retrying {
                    attempt: u32::try_from(retries).unwrap_or(u32::MAX),
                    delay,
                    reason: error.to_string(),
                });
            }
            tokio::select! {
                _ = cancel.cancelled() => return Err(ModelError::Cancelled),
                _ = tokio::time::sleep(delay) => {}
            }
        }
    }

    async fn stream_once(
        &self,
        body: &Value,
        opts: &CallOptions,
        cancel: &CancellationToken,
        started: Instant,
    ) -> Result<Collected, ModelError> {
        let timeouts = self.config.timeouts;
        let first_deadline = tokio::time::Instant::from_std(started + timeouts.first_token);
        let request = self.authorized(self.http.post(self.url("/v1/chat/completions")).json(body));
        let response = tokio::select! {
            _ = cancel.cancelled() => return Err(ModelError::Cancelled),
            sent = tokio::time::timeout_at(first_deadline, request.send()) => match sent {
                Err(_) => return Err(ModelError::Timeout(TimeoutKind::FirstToken)),
                Ok(Err(err)) => return Err(network(err)),
                Ok(Ok(response)) => response,
            },
        };
        let status = response.status();
        if !status.is_success() {
            let body = tokio::select! {
                _ = cancel.cancelled() => return Err(ModelError::Cancelled),
                body = tokio::time::timeout(timeouts.stall, read_capped(response)) => body.unwrap_or_default(),
            };
            return Err(classify_http(
                status.as_u16(),
                &body,
                &self.config.overflow_patterns,
            ));
        }
        let content_type = response
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or_default()
            .to_owned();
        if !content_type.starts_with("text/event-stream") {
            return Err(ModelError::Protocol(format!(
                "expected text/event-stream, got `{content_type}`"
            )));
        }
        let mut stream = response.bytes_stream();
        let mut decoder = SseDecoder::default();
        let mut collector = Collector::new();
        loop {
            let next = if collector.first_token_at.is_none() {
                tokio::time::timeout_at(first_deadline, stream.next())
            } else {
                tokio::time::timeout(timeouts.stall, stream.next())
            };
            // Returning drops `stream`, which closes the connection (cancellation).
            let chunk = tokio::select! {
                _ = cancel.cancelled() => return Err(ModelError::Cancelled),
                chunk = next => match chunk {
                    Err(_) if collector.first_token_at.is_none() => {
                        return Err(ModelError::Timeout(TimeoutKind::FirstToken));
                    }
                    Err(_) => return Err(ModelError::Timeout(TimeoutKind::Stall)),
                    Ok(chunk) => chunk,
                },
            };
            let (frames, ended) = match chunk {
                Some(Ok(bytes)) => (decoder.push(&bytes)?, false),
                Some(Err(err)) => {
                    return Err(ModelError::Network(format!("stream disconnected: {err}")));
                }
                None => (decoder.finish().into_iter().collect(), true),
            };
            for frame in frames {
                let deltas = collector.accept(&frame).map_err(|err| match err {
                    // An in-stream error frame gets the same overflow classification.
                    ModelError::Http { status, body } => {
                        classify_http(status, &body, &self.config.overflow_patterns)
                    }
                    other => other,
                })?;
                for delta in deltas {
                    if let Some(progress) = &opts.progress {
                        let _ = progress.send(match delta {
                            Delta::Content(text) => Progress::Content(text),
                            Delta::Reasoning(text) => Progress::Reasoning(text),
                        });
                    }
                }
            }
            if collector.done {
                return Ok(collector.finish(Instant::now()));
            }
            if ended {
                // EOF without `[DONE]`: fine once a finish_reason arrived.
                if collector.finish_reason.is_some() {
                    return Ok(collector.finish(Instant::now()));
                }
                return Err(ModelError::Network(
                    "stream ended before the reply finished".into(),
                ));
            }
        }
    }
}

fn network(err: reqwest::Error) -> ModelError {
    if err.is_timeout() {
        return ModelError::Network(format!("request timed out: {err}"));
    }
    ModelError::Network(err.to_string())
}

async fn read_capped(response: reqwest::Response) -> String {
    let mut stream = response.bytes_stream();
    let mut body = Vec::new();
    while let Some(Ok(chunk)) = stream.next().await {
        body.extend_from_slice(&chunk);
        if body.len() > BODY_SNIPPET {
            break;
        }
    }
    String::from_utf8_lossy(&body).into_owned()
}

