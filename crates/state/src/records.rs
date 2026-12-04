//! The `data` payloads of the event kinds that evaluation reads (0004 搂5, 0007 搂6).
//!
//! One flat field set per kind, written by cl-stage (through [`Session::record`]) and
//! read back by cl-eval's metrics with the same types; every field has a default so an
//! older or partial log still parses. Other kinds (`op`, `user`, other `state_change`
//! payloads such as `{from,to}`) stay free-form JSON.
//!
//! | kind | type | fields |
//! |---|---|---|
//! | `model_call` | [`ModelCallData`] | `actions`, `schema`, `require_action`, `input_tokens_est`, `estimated_exact`, `input_tokens` (server-reported prompt tokens), `output_tokens`, `cache_n`, `prompt_n`, `cached_tokens`, speeds, `finish_reason`, `duration_ms`, `first_token_ms`, `reasoning_chars`, `attempts`, `thinking`, `max_tokens`, `window`, `target`, `retry`, `error` |
//! | `action` | [`ActionData`] | `action_no`, `valid`; valid: `action` (the normalized action object incl. `reason`, `notes`, `verify`, `finish`), `ignored_fields`, `notes_dropped`; invalid: `error_code` (`invalid_action` \| `parse_error` \| `response_truncated`), `raw`, `feedback` |
//! | `observation` | [`ObservationData`] | `tool`, `action_no`, `desc`, `executed`, `mutated`, `truncated`, `error_code`, `match` (edit: `exact` \| `whitespace`), `file`, `output` (`outputs/<seq>.txt`), plus tool-specific extras (`repeated`, `denied`, `created`, shell fields) |
//! | `check` | [`CheckData`] | `scope` (`step` \| `overall`), `kind` (`build` \| `test`), `command`, `argv`, `passed`, `exit_code`, `timed_out`, `duration_ms`, `errors`, `first_errors`, `error` |
//! | `state_change` (end) | [`TaskEndData`] | `outcome` (`passed` \| `unverified` \| `stopped`), `stop_reason`, `detail`, `stopped_in`, `summary` |
//!
//! [`Session::record`]: crate::Session::record

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::EventKind;

/// A typed event payload with its kind.
pub trait EventData: Serialize {
    const KIND: EventKind;
}

/// One model call (`model_call`).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct ModelCallData {
    /// The action set (stage) name.
    pub actions: String,
    /// `flat` or `oneof`.
    pub schema: Option<String>,
    /// The single action this call was constrained to (repair retry).
    pub require_action: Option<String>,
    /// The local input count (exact when `estimated_exact`).
    pub input_tokens_est: Option<u64>,
    pub estimated_exact: bool,
    /// Prompt tokens reported by the server.
    pub input_tokens: Option<u64>,
    pub output_tokens: Option<u64>,
    /// llama.cpp `timings.cache_n` / `timings.prompt_n` (cached / newly processed).
    pub cache_n: Option<u64>,
    pub prompt_n: Option<u64>,
    pub cached_tokens: Option<u64>,
    pub prompt_per_second: Option<f64>,
    pub predicted_per_second: Option<f64>,
    pub finish_reason: Option<String>,
    pub duration_ms: u64,
    pub first_token_ms: Option<u64>,
    pub reasoning_chars: Option<u64>,
    pub attempts: Option<u32>,
    pub thinking: Option<bool>,
    pub max_tokens: u32,
    pub window: u64,
    pub target: u64,
    pub retry: bool,
    /// `overflow`, `suspected_overflow`, `response_truncated`, `unparseable`,
    /// `invalid_action`, `network`, `timeout`, `protocol`, `cancelled`, `http`.
    pub error: Option<String>,
}

impl EventData for ModelCallData {
    const KIND: EventKind = EventKind::ModelCall;
}

/// Invalid-reply codes that count as format errors.
pub const FORMAT_ERROR_CODES: &[&str] = &["invalid_action", "parse_error", "response_truncated"];

/// One action reply (`action`), valid or not.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct ActionData {
    pub action_no: u32,
    pub valid: bool,
    /// The normalized action object (valid replies).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub action: Option<Value>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub ignored_fields: Vec<String>,
    pub notes_dropped: usize,
    /// Invalid replies: one of [`FORMAT_ERROR_CODES`].
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub raw: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub feedback: Option<String>,
}

impl ActionData {
    /// The action name (`action.action`).
    pub fn name(&self) -> Option<&str> {
        self.action.as_ref()?.get("action")?.as_str()
    }

    /// A non-empty field of the action object (`notes`, `verify`, ...).
    pub fn has(&self, field: &str) -> bool {
        match self.action.as_ref().and_then(|a| a.get(field)) {
            None | Some(Value::Null) => false,
            Some(Value::String(s)) => !s.is_empty(),
            Some(Value::Array(a)) => !a.is_empty(),
            Some(Value::Bool(b)) => *b,
            Some(_) => true,
        }
    }
}

impl EventData for ActionData {
    const KIND: EventKind = EventKind::Action;
}

/// A tool result (`observation`); the original output is in `output`.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct ObservationData {
    pub tool: String,
    pub action_no: Option<u32>,
    pub desc: String,
    pub executed: bool,
    pub mutated: bool,
    pub truncated: bool,
    /// cl-tools `ErrorCode` (`not_found`, `ambiguous_match`, `no_match`, `stale_read`, ...).
    pub error_code: Option<String>,
    /// Applied edits: how the search text matched (`exact` or `whitespace`).
    #[serde(rename = "match", skip_serializing_if = "Option::is_none")]
    pub match_kind: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub file: Option<String>,
    /// `outputs/<seq>.txt`, set by the event log.
    pub output: String,
    /// Tool-specific fields, flattened into `data`.
    #[serde(flatten)]
    pub extra: Map<String, Value>,
}

impl EventData for ObservationData {
    const KIND: EventKind = EventKind::Observation;
}

/// Edit error codes that mean the search text did not match.
pub const EDIT_MATCH_FAILURES: &[&str] = &["not_found", "ambiguous_match", "no_match"];

/// One project check run (`check`).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct CheckData {
    /// `step` (a `verify`/`step_done` check) or `overall`.
    pub scope: String,
    /// `build` or `test`.
    pub kind: String,
    pub command: String,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub argv: Vec<String>,
    pub passed: bool,
    pub exit_code: Option<i32>,
    pub timed_out: bool,
    pub duration_ms: Option<u64>,
    /// Parsed error count and the first few rendered errors.
    pub errors: usize,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub first_errors: Vec<String>,
    /// The check could not run at all.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

impl EventData for CheckData {
    const KIND: EventKind = EventKind::Check;
}

/// The end of a task (`state_change` with `outcome`).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct TaskEndData {
    /// `passed`, `unverified` or `stopped`.
    pub outcome: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stop_reason: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stopped_in: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub summary: Option<String>,
}

impl EventData for TaskEndData {
    const KIND: EventKind = EventKind::StateChange;
}
