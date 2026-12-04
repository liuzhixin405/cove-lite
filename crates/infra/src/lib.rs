//! Infrastructure for cove-lite, mostly copied from cove (commit c1af460) and trimmed:
//!
//! - [`domain`]: `Error`, `Result`, `Progress`.
//! - [`paths`]: `\\?\`-aware path display and comparison keys.
//! - [`persist`]: atomic file replacement, JSON state, cross-process locks.
//! - [`text`]: character-boundary-safe truncation and terminal-safe text.
//! - [`text_encoding`]: UTF-8/GBK/UTF-16 detection and process output decoding.
//! - [`env`]: the child-process environment allowlist (0008 §6).
//! - [`process`]: child processes with limits, cancellation and process-tree kill; git.
//! - [`workspace`]: the workspace path boundary (0008 §1).

pub mod domain;
pub mod env;
pub mod paths;
pub mod persist;
pub mod process;
pub mod text;
pub mod text_encoding;
pub mod workspace;

pub use domain::{Error, Progress, ProgressEvent, Result};
pub use env::EnvPolicy;
pub use workspace::{PathError, ResolvedPath, Workspace};
