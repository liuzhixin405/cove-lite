//! Evaluation runner (0007).
//!
//! - [`task`]: `eval/tasks/<id>/task.toml` and `eval/repos.toml` parsing and validation.
//! - [`proc`]: the single child-process entry point (argv only, isolated env, timeout, tree kill).
//! - [`agent`]: agent kinds (`empty`, `reference`, `timeout`, `crash`, `command:<template>`).
//! - [`runner`]: worktree lifecycle and the per-run pipeline.
//! - [`verdict`]: pass / fail / invalid and the void rule.
//! - [`metrics`]: statistics extracted from the agent's `events.jsonl` (0004 §5).
//! - [`stats`]: deterministic bootstrap and percentiles.
//! - [`report`]: `results.json`, `report.md` and paired comparison.
//! - [`validate`]: the runner self-test with fake agents.

pub mod agent;
pub mod metrics;
pub mod proc;
pub mod report;
pub mod runner;
pub mod stats;
pub mod task;
pub mod util;
pub mod validate;
pub mod verdict;
