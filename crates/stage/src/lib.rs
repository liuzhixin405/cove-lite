//! The MVP stage machine (design 0003) of cove-lite.
//!
//! - [`engine`]: [`Agent`] runs one task: clarify (optional) → locate → execute ⇄ step
//!   verification → overall verification → summary, or stops with a report. Every
//!   model call, action, observation, check and state change goes to the session's
//!   event log (0004 §5).
//! - [`model`]: the [`Model`] trait over `cl_model::Client`, and [`ScriptedModel`] for
//!   tests.
//! - [`ui`]: the [`Ui`] trait (progress lines, confirmations, answers).
//! - [`config`]: [`StageConfig`] and the limits of 0003 §4.
//! - [`prompts`]: the stage prompts (0003 §10).
//! - [`loops`]: loop detection (0003 §6).
//! - [`report`]: summary checklist and stop report (0003 §3.7, §8).

pub mod config;
pub mod engine;
pub mod loops;
pub mod model;
pub mod prompts;
pub mod report;
pub mod ui;
mod analog;
mod declared;
mod defs;
mod test_first;

pub use config::{ClarifyPolicy, Limits, StageConfig, SummaryCall, needs_clarify};
pub use engine::{Agent, Counts, StageError, StageResult, StopReason, describe_action};
pub use model::{Model, Scripted, ScriptedModel, Seen};
pub use ui::{Confirm, RecordingUi, Say, Ui};
