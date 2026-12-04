//! Usage, cache hits and speed of one call (0006 §9), recorded by `model_call` events
//! (0004 §5).

use serde::{Deserialize, Serialize};
use serde_json::Value;

/// llama.cpp `timings` (0006 L5). Context in use = `prompt_n + cache_n + predicted_n`.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct Timings {
    pub cache_n: Option<u64>,
    pub prompt_n: Option<u64>,
    pub prompt_ms: Option<f64>,
    pub prompt_per_second: Option<f64>,
    pub predicted_n: Option<u64>,
    pub predicted_ms: Option<f64>,
    pub predicted_per_second: Option<f64>,
}

impl Timings {
    pub(crate) fn from_value(value: &Value) -> Option<Self> {
        let object = value.as_object()?;
        let int = |key: &str| object.get(key).and_then(Value::as_u64);
        let float = |key: &str| object.get(key).and_then(Value::as_f64);
        Some(Self {
            cache_n: int("cache_n"),
            prompt_n: int("prompt_n"),
            prompt_ms: float("prompt_ms"),
            prompt_per_second: float("prompt_per_second"),
            predicted_n: int("predicted_n"),
            predicted_ms: float("predicted_ms"),
            predicted_per_second: float("predicted_per_second"),
        })
    }
}

/// OpenAI-style `usage` as the server reported it.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct ReportedUsage {
    pub prompt_tokens: Option<u64>,
    pub completion_tokens: Option<u64>,
    /// `usage.prompt_tokens_details.cached_tokens` (0006 L6, unconfirmed).
    pub cached_tokens: Option<u64>,
}

impl ReportedUsage {
    pub(crate) fn from_value(value: &Value) -> Option<Self> {
        value.as_object()?;
        Some(Self {
            prompt_tokens: value["prompt_tokens"].as_u64(),
            completion_tokens: value["completion_tokens"].as_u64(),
            cached_tokens: value
                .pointer("/prompt_tokens_details/cached_tokens")
                .and_then(Value::as_u64),
        })
    }
}

/// Where the reasoning came from (0006 §6).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ReasoningSource {
    #[default]
    None,
    /// `delta.reasoning_content`.
    Field,
    /// `<think>…</think>` inside the content.
    Tags,
}

/// Reasoning is never returned as content; only its size and time are kept.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct ReasoningStats {
    pub source: ReasoningSource,
    pub chars: usize,
    /// From the first reasoning delta to the first answer delta (or the end).
    pub duration_ms: u64,
}

/// One `model_call` record (0004 §5).
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct UsageRecord {
    /// The caller's local count (`CallOptions::estimated_input_tokens`).
    pub estimated_input_tokens: Option<usize>,
    /// Whether `estimated_input_tokens` came from `/apply-template` + `/tokenize`.
    pub estimated_exact: bool,
    /// `usage.prompt_tokens`, else `timings.prompt_n + cache_n`.
    pub reported_input_tokens: Option<u64>,
    /// `usage.completion_tokens`, else `timings.predicted_n`.
    pub output_tokens: Option<u64>,
    /// `false` when the server reported no usage at all (0006 §9: mark as estimated).
    pub server_reported: bool,
    pub cached_tokens: Option<u64>,
    pub timings: Option<Timings>,
    pub finish_reason: Option<String>,
    pub reasoning: ReasoningStats,
    /// From sending the final attempt to the end of the stream.
    pub duration_ms: u64,
    /// From sending the final attempt to the first content or reasoning token.
    pub first_token_ms: Option<u64>,
    /// Attempts made, including retries (1 = no retry).
    pub attempts: u32,
    pub content_chars: usize,
}

impl UsageRecord {
    pub(crate) fn fill_reported(&mut self, usage: Option<&ReportedUsage>) {
        if let Some(usage) = usage {
            self.reported_input_tokens = usage.prompt_tokens;
            self.output_tokens = usage.completion_tokens;
            self.cached_tokens = usage.cached_tokens;
        }
        if let Some(t) = &self.timings {
            if self.reported_input_tokens.is_none()
                && let Some(prompt_n) = t.prompt_n
            {
                self.reported_input_tokens = Some(prompt_n + t.cache_n.unwrap_or(0));
            }
            if self.output_tokens.is_none() {
                self.output_tokens = t.predicted_n;
            }
        }
        self.server_reported = self.reported_input_tokens.is_some() || self.output_tokens.is_some();
    }
}
