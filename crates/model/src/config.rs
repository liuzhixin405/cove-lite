//! Client configuration and per-call options (0006 §4, §5, §7).

use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use tokio::sync::mpsc::UnboundedSender;

use crate::actions::{SchemaMode, SchemaOptions};
use crate::error::OverflowPattern;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Role {
    System,
    User,
    Assistant,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Message {
    pub role: Role,
    pub content: String,
}

impl Message {
    pub fn system(content: impl Into<String>) -> Self {
        Self {
            role: Role::System,
            content: content.into(),
        }
    }
    pub fn user(content: impl Into<String>) -> Self {
        Self {
            role: Role::User,
            content: content.into(),
        }
    }
    pub fn assistant(content: impl Into<String>) -> Self {
        Self {
            role: Role::Assistant,
            content: content.into(),
        }
    }
}

/// 0006 §7 defaults: first token 300 s, stall 120 s.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Timeouts {
    /// From sending a request to its first content or reasoning token (prefill).
    pub first_token: Duration,
    /// Longest silence once tokens flow.
    pub stall: Duration,
    /// `/props`, `/apply-template`, `/tokenize`.
    pub probe: Duration,
}

impl Default for Timeouts {
    fn default() -> Self {
        Self {
            first_token: Duration::from_secs(300),
            stall: Duration::from_secs(120),
            probe: Duration::from_secs(10),
        }
    }
}

/// Waits before each retry; the length is the number of retries. Default 2 s, 4 s,
/// 8 s, as cove's `STREAM_RETRIES` (src/engine/agent.rs @ c1af460).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RetryPolicy {
    pub delays: Vec<Duration>,
}

impl Default for RetryPolicy {
    fn default() -> Self {
        Self {
            delays: [2, 4, 8].map(Duration::from_secs).to_vec(),
        }
    }
}

/// How the schema is wrapped into `response_format`; llama.cpp accepts all three
/// (0006 L3). Which one constrains best is for the probe to tell.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case", tag = "kind")]
pub enum SchemaWrapper {
    /// `{"type":"json_schema","json_schema":{"name","strict","schema"}}` (OpenAI).
    OpenAi { strict: bool },
    /// `{"type":"json_schema","schema":…}`.
    JsonSchema,
    /// `{"type":"json_object","schema":…}`.
    JsonObject,
}

impl Default for SchemaWrapper {
    fn default() -> Self {
        Self::OpenAi { strict: true }
    }
}

impl SchemaWrapper {
    pub fn response_format(&self, name: &str, schema: Value) -> Value {
        match self {
            Self::OpenAi { strict } => json!({
                "type": "json_schema",
                "json_schema": {"name": name, "strict": strict, "schema": schema}
            }),
            Self::JsonSchema => json!({"type": "json_schema", "schema": schema}),
            Self::JsonObject => json!({"type": "json_object", "schema": schema}),
        }
    }
}

/// The per-request thinking switch (0006 §6), sent as
/// `chat_template_kwargs: {<key>: <on|off>}`. 【待实测】, hence configurable.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct ThinkingSwitch {
    pub key: String,
    pub on: Value,
    pub off: Value,
}

impl Default for ThinkingSwitch {
    fn default() -> Self {
        Self {
            key: "enable_thinking".into(),
            on: Value::Bool(true),
            off: Value::Bool(false),
        }
    }
}

#[derive(Clone, Debug)]
pub struct ClientConfig {
    /// Server root; a trailing `/` or `/v1` is removed.
    pub base_url: String,
    /// Sent as `model` when set (llama.cpp serves one model and ignores it).
    pub model: Option<String>,
    /// Bearer token for `llama-server --api-key`; never logged.
    pub api_key: Option<String>,
    pub timeouts: Timeouts,
    pub retry: RetryPolicy,
    pub schema_wrapper: SchemaWrapper,
    pub schema_options: SchemaOptions,
    /// Flat (default, D5) or oneOf; `CallOptions::schema_mode` overrides it per call.
    pub schema_mode: SchemaMode,
    pub thinking: ThinkingSwitch,
    /// Measured overflow patterns (0006 §8 tier 1); default: llama.cpp's measured
    /// answer (`llama_cpp_overflow_patterns`, 0006 L8).
    pub overflow_patterns: Vec<OverflowPattern>,
    /// `cache_prompt` (0006 L4); explicit so the server default does not matter.
    pub cache_prompt: bool,
}

impl ClientConfig {
    pub fn new(base_url: impl Into<String>) -> Self {
        Self {
            base_url: base_url.into(),
            model: None,
            api_key: None,
            timeouts: Timeouts::default(),
            retry: RetryPolicy::default(),
            schema_wrapper: SchemaWrapper::default(),
            schema_options: SchemaOptions::default(),
            schema_mode: SchemaMode::default(),
            thinking: ThinkingSwitch::default(),
            overflow_patterns: crate::error::llama_cpp_overflow_patterns(),
            cache_prompt: true,
        }
    }
}

/// `text` mode parser.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TextFormat {
    /// The first complete JSON object.
    #[default]
    Json,
    /// JSON header + SEARCH/REPLACE or fenced body (`text::parse_hybrid`).
    Hybrid,
}

/// Action output mode, selectable per stage (0006 §4). `tools` is 【演进】.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case", tag = "mode", content = "format")]
pub enum OutputMode {
    /// Constrained decoding with the stage's schema (flat or oneOf) in `response_format`.
    Schema,
    Text(TextFormat),
}

/// Streamed progress for display; sending never blocks the call.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Progress {
    Retrying {
        attempt: u32,
        delay: Duration,
        reason: String,
    },
    Reasoning(String),
    Content(String),
}

#[derive(Clone, Debug)]
pub struct CallOptions {
    /// R (0002 §1); thinking counts against it.
    pub max_tokens: u32,
    /// 0006 §5 default 0.2.
    pub temperature: f32,
    pub mode: OutputMode,
    /// `Some(false)` turns thinking off through `chat_template_kwargs`; `None` sends
    /// nothing and leaves the template default.
    pub thinking: Option<bool>,
    /// llama.cpp `id_slot`.
    pub id_slot: Option<i64>,
    /// The caller's local input count, copied into the usage record.
    pub estimated_input_tokens: Option<usize>,
    pub estimated_exact: bool,
    /// Overrides `ClientConfig::schema_mode` for this call (schema mode only).
    pub schema_mode: Option<SchemaMode>,
    /// Constrains this call to one action with its required parameters required
    /// (`ActionSet::schema_with`), e.g. the retry after a missing parameter.
    pub require_action: Option<String>,
    /// Requires `notes` with at least one located item (`ActionSet::schema_requiring`).
    pub require_notes: bool,
    /// Extra top-level request fields (override everything else).
    pub extra: Map<String, Value>,
    pub progress: Option<UnboundedSender<Progress>>,
}

impl CallOptions {
    pub fn new(max_tokens: u32, mode: OutputMode) -> Self {
        Self {
            max_tokens,
            temperature: 0.2,
            mode,
            thinking: None,
            id_slot: None,
            estimated_input_tokens: None,
            estimated_exact: false,
            schema_mode: None,
            require_action: None,
            require_notes: false,
            extra: Map::new(),
            progress: None,
        }
    }
}
