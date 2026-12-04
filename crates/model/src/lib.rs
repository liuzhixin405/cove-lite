//! Model access: llama.cpp OpenAI-compatible client (0006).
//!
//! MVP scope: llama.cpp only. `/props` probing, exact counting through
//! `/apply-template` + `/tokenize`, streamed chat completions with cancellation,
//! retry and timeouts, the `schema` and `text` action output modes, the flat action
//! schema with program-side validation, overflow classification and usage capture.
//! Other services, the `tools` mode and the strong model are 【演进】.

pub mod actions;
pub mod client;
pub mod config;
pub mod error;
pub mod props;
pub mod sse;
pub mod text;
pub mod usage;

pub use actions::{
    ActionDef, ActionSet, CLARIFY_ACTIONS, EXECUTE_ACTIONS, LOCATE_ACTIONS, Note, ParamDef,
    ParamType, SchemaMode, SchemaOptions, ValidatedAction, ValidationError,
};
pub use client::{ActionReply, Client, server_root};
pub use config::{
    CallOptions, ClientConfig, Message, OutputMode, Progress, RetryPolicy, Role, SchemaWrapper,
    TextFormat, ThinkingSwitch, Timeouts,
};
pub use error::{
    ModelError, OverflowPattern, TimeoutKind, classify_http, llama_cpp_overflow_patterns,
};
pub use props::ServerProps;
pub use text::{extract_json_object, parse_hybrid};
pub use usage::{ReasoningSource, ReasoningStats, ReportedUsage, Timings, UsageRecord};
pub use tokio_util::sync::CancellationToken;

#[cfg(test)]
mod tests;
