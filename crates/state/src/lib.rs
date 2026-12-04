//! Task state, session storage, operation state machine, checkpoints and undo
//! (design 0004; 0008 §4, §5).
//!
//! - [`store`]: data directory layout, session ids, permissions, retention (0004 §1).
//! - [`lock`]: the per-workspace lock with stale-lock takeover after recovery (0004 §1).
//! - [`schema`]: `state.json` (0004 §2).
//! - [`facts`]: facts, staleness, task card input (0004 §3, §4).
//! - [`events`]: `events.jsonl` and `outputs/` with redaction (0004 §5).
//! - [`records`]: the typed `data` of the event kinds evaluation reads (0004 §5).
//! - [`ops`]: operation state machine, write order, crash recovery (0004 §6).
//! - [`snapshot`]: task baseline and shell snapshots (0008 §4).
//! - [`undo`]: undo by step or task (0008 §5).
//! - [`session`]: [`Session`] and the session commands (0004 §7).

pub mod events;
pub mod facts;
pub mod lock;
pub mod ops;
pub mod records;
pub mod schema;
pub mod session;
pub mod snapshot;
pub mod store;
pub mod undo;
pub mod util;

pub use events::{Event, EventKind, EventLog, Redactor};
pub use facts::{FACT_MAX_CHARS, FactCheck, FactError, NewFact};
pub use lock::{LockAttempt, LockInfo, StaleLock, WorkspaceLock};
pub use ops::{ConflictFile, CrashPoint, PendingOp, Recovery, RecoveryOutcome, RevertReport};
pub use records::{
    ActionData, CheckData, EventData, ModelCallData, ObservationData, TaskEndData,
};
pub use schema::*;
pub use session::{
    DropInfo, Resumed, Session, SessionSummary, drop_info, drop_session, list_sessions, resume,
};
pub use snapshot::{FileEffect, ShellChange, ShellEffects};
pub use store::{DEFAULT_RETENTION_DAYS, DataDir, SessionPaths};
pub use undo::{BaselineReport, ShellLeftover, UndoReport, UndoScope};

#[cfg(test)]
mod tests;
