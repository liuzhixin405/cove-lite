//! `ModelError` and the overflow classification of 0006 §8 / 0002 §7.

use std::sync::OnceLock;

use regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::actions::ValidationError;
use crate::usage::UsageRecord;

/// Error bodies are kept up to this many bytes.
pub(crate) const BODY_SNIPPET: usize = 4096;

/// Which timeout fired (0006 §7).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TimeoutKind {
    /// No content or reasoning token within `first_token` of sending the request.
    FirstToken,
    /// No data for `stall` once the reply had started.
    Stall,
}

#[derive(Debug, thiserror::Error)]
pub enum ModelError {
    /// Context overflow matched a measured pattern (tier 1); `window` is the server's
    /// real window when the error names it.
    #[error("context overflow (window {window:?}): {body}")]
    Overflow {
        status: u16,
        window: Option<usize>,
        body: String,
    },
    /// HTTP 400/413 with only generic keywords (tier 2): rebuild at 75% T and retry once.
    #[error("suspected context overflow (HTTP {status}): {body}")]
    SuspectedOverflow { status: u16, body: String },
    /// `finish_reason = length`: the action was cut off.
    #[error("response truncated (finish_reason = length)")]
    ResponseTruncated {
        raw: String,
        usage: Box<UsageRecord>,
    },
    /// No action could be extracted from the reply.
    #[error("unparseable reply: {reason}")]
    Unparseable {
        reason: String,
        raw: String,
        usage: Box<UsageRecord>,
    },
    /// An action object was found but failed program-side validation (feeds L0).
    #[error("invalid action: {}", summarize(errors))]
    InvalidAction {
        action: Value,
        errors: Vec<ValidationError>,
        usage: Box<UsageRecord>,
    },
    /// Connection failure or a broken stream, after the retries ran out.
    #[error("network error: {0}")]
    Network(String),
    #[error("timeout: {0:?}")]
    Timeout(TimeoutKind),
    /// Unexpected content type, invalid SSE frame, bad probe JSON.
    #[error("protocol error: {0}")]
    Protocol(String),
    #[error("cancelled")]
    Cancelled,
    #[error("HTTP {status}: {body}")]
    Http { status: u16, body: String },
}

fn summarize(errors: &[ValidationError]) -> String {
    errors
        .iter()
        .map(|e| e.message.as_str())
        .collect::<Vec<_>>()
        .join("; ")
}

impl ModelError {
    /// Usage of the call when the server did answer (for the `model_call` event).
    pub fn usage(&self) -> Option<&UsageRecord> {
        match self {
            Self::ResponseTruncated { usage, .. }
            | Self::Unparseable { usage, .. }
            | Self::InvalidAction { usage, .. } => Some(usage),
            _ => None,
        }
    }

    /// Whether the transport layer retries this error (2s/4s/8s).
    pub(crate) fn retryable(&self) -> bool {
        match self {
            Self::Network(_) | Self::Timeout(TimeoutKind::Stall) => true,
            Self::Http { status, .. } => *status >= 500,
            _ => false,
        }
    }
}

/// A measured overflow pattern (0006 §8 tier 1), stored with the capability record.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct OverflowPattern {
    /// Case-insensitive substring of the error body.
    pub contains: String,
    /// Regex whose first capture group is the real window, e.g. `"n_ctx"\s*:\s*(\d+)`.
    #[serde(default)]
    pub window_regex: Option<String>,
}

/// llama.cpp's overflow answer, measured by the stage-1 probe (0006 L8, b11060): HTTP
/// 400 (also for a streaming request, before the SSE starts) with
/// `{"error":{"code":400,"message":"request (N tokens) exceeds the available context
/// size (M tokens), try increasing it","type":"exceed_context_size_error",
/// "n_prompt_tokens":N,"n_ctx":M}}`. The window is `n_ctx`, else M from the message.
pub fn llama_cpp_overflow_patterns() -> Vec<OverflowPattern> {
    vec![
        OverflowPattern {
            contains: "exceed_context_size_error".into(),
            window_regex: Some(r#""n_ctx"\s*:\s*(\d+)"#.into()),
        },
        OverflowPattern {
            contains: "exceeds the available context size".into(),
            window_regex: Some(r"available context size \((\d+) tokens\)".into()),
        },
    ]
}

const GENERIC_KEYWORDS: [&str; 5] = ["context", "length", "token", "too long", "exceed"];

/// Classifies a non-success HTTP answer (0006 §8): measured pattern → `Overflow`,
/// 400/413 with generic keywords → `SuspectedOverflow`, otherwise `Http`.
pub fn classify_http(status: u16, body: &str, patterns: &[OverflowPattern]) -> ModelError {
    let body = snippet(body);
    let lower = body.to_ascii_lowercase();
    if let Some(pattern) = patterns
        .iter()
        .find(|p| !p.contains.is_empty() && lower.contains(&p.contains.to_ascii_lowercase()))
    {
        let window = pattern
            .window_regex
            .as_deref()
            .and_then(|re| Regex::new(re).ok())
            .and_then(|re| re.captures(&body)?.get(1)?.as_str().parse().ok())
            .or_else(|| json_window(&body))
            .filter(|w| *w > 0);
        return ModelError::Overflow {
            status,
            window,
            body,
        };
    }
    if matches!(status, 400 | 413) && GENERIC_KEYWORDS.iter().any(|k| lower.contains(k)) {
        return ModelError::SuspectedOverflow { status, body };
    }
    ModelError::Http { status, body }
}

/// `n_ctx` named anywhere in a JSON error body (`error.n_ctx` or top level).
fn json_window(body: &str) -> Option<usize> {
    let value: Value = serde_json::from_str(body).ok()?;
    let n = value
        .pointer("/error/n_ctx")
        .or_else(|| value.get("n_ctx"))?
        .as_u64()?;
    usize::try_from(n).ok()
}

pub(crate) fn snippet(body: &str) -> String {
    if body.len() <= BODY_SNIPPET {
        return body.to_owned();
    }
    let mut end = BODY_SNIPPET;
    while !body.is_char_boundary(end) {
        end -= 1;
    }
    body[..end].to_owned()
}

/// Matches a generic in-stream `{"error": ...}` frame's status code.
pub(crate) fn stream_error_status(value: &Value) -> u16 {
    static CODE: OnceLock<Regex> = OnceLock::new();
    let error = value.get("error").unwrap_or(value);
    if let Some(code) = error.get("code").and_then(Value::as_u64) {
        return u16::try_from(code).unwrap_or(500);
    }
    let text = error.to_string();
    CODE.get_or_init(|| Regex::new(r"\b([45]\d\d)\b").expect("valid regex"))
        .captures(&text)
        .and_then(|c| c[1].parse().ok())
        .unwrap_or(500)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn measured_pattern_is_overflow_with_window() {
        let body = r#"{"error":{"code":400,"message":"request (40000 tokens) exceeds the available context size (32768 tokens), try increasing it","type":"exceed_context_size_error","n_prompt_tokens":40000,"n_ctx":32768}}"#;
        let err = classify_http(400, body, &llama_cpp_overflow_patterns());
        assert!(matches!(
            err,
            ModelError::Overflow {
                window: Some(32768),
                ..
            }
        ));
        // Only the message (e.g. relayed by a proxy): the window comes from its text.
        let body = "request (9000 tokens) exceeds the available context size (8192 tokens), try increasing it";
        assert!(matches!(
            classify_http(400, body, &llama_cpp_overflow_patterns()),
            ModelError::Overflow {
                window: Some(8192),
                ..
            }
        ));
    }

    #[test]
    fn measured_pattern_without_regex_reads_json_n_ctx() {
        let pattern = OverflowPattern {
            contains: "EXCEEDS THE AVAILABLE".into(),
            window_regex: None,
        };
        let body = r#"{"error":{"message":"exceeds the available context","n_ctx":8192}}"#;
        assert!(matches!(
            classify_http(400, body, &[pattern]),
            ModelError::Overflow {
                window: Some(8192),
                ..
            }
        ));
    }

    #[test]
    fn generic_keywords_only_suspect_overflow() {
        let body = r#"{"error":{"message":"the request exceeds the available context size"}}"#;
        assert!(matches!(
            classify_http(400, body, &[]),
            ModelError::SuspectedOverflow { status: 400, .. }
        ));
        // Same text on another status, or a 400 without keywords, is a plain HTTP error.
        assert!(matches!(
            classify_http(404, body, &[]),
            ModelError::Http { status: 404, .. }
        ));
        assert!(matches!(
            classify_http(400, "bad json", &[]),
            ModelError::Http { status: 400, .. }
        ));
    }

    #[test]
    fn retryable_errors() {
        assert!(ModelError::Http { status: 503, body: String::new() }.retryable());
        assert!(!ModelError::Http { status: 400, body: String::new() }.retryable());
        assert!(ModelError::Timeout(TimeoutKind::Stall).retryable());
        assert!(!ModelError::Timeout(TimeoutKind::FirstToken).retryable());
        assert!(!ModelError::Cancelled.retryable());
    }

    #[test]
    fn stream_error_status_from_code_or_text() {
        let v: Value = serde_json::from_str(r#"{"error":{"code":503,"message":"x"}}"#).unwrap();
        assert_eq!(stream_error_status(&v), 503);
        let v: Value = serde_json::from_str(r#"{"error":{"message":"HTTP 400 nope"}}"#).unwrap();
        assert_eq!(stream_error_status(&v), 400);
    }
}
