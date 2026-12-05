//! Stage machine configuration and the limits of 0003 §4.

use std::time::Duration;

use cl_budget::{BudgetParams, Tier};
use cl_model::{OutputMode, SchemaMode};
use cl_safety::permission::Mode;

/// When the clarify stage runs (0003 §1: only when the request lacks acceptance
/// criteria or is ambiguous).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ClarifyPolicy {
    /// A short program heuristic decides (see [`needs_clarify`]).
    Auto,
    Always,
    Never,
}

/// Whether the summary stage asks the model for a short explanation (0003 §3.7).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SummaryCall {
    /// On when T >= 24k, off below.
    Auto,
    On,
    Off,
}

#[derive(Clone, Debug)]
pub struct StageConfig {
    pub mode: Mode,
    /// A user can answer questions and confirmations.
    pub interactive: bool,
    /// The effective window W (configured or reported by the server).
    pub window: usize,
    pub budget_params: BudgetParams,
    /// llama.cpp `id_slot`, pinned for every call so the prefix cache stays in one slot.
    pub id_slot: Option<i64>,
    pub temperature: f32,
    /// Sent as the request's `seed`.
    pub seed: Option<u64>,
    /// Per-stage thinking switch (0006 §6): clarify on, locate/execute off.
    pub thinking_clarify: Option<bool>,
    pub thinking_locate: Option<bool>,
    pub thinking_execute: Option<bool>,
    pub clarify: ClarifyPolicy,
    pub summary_call: SummaryCall,
    /// Timeout of one project check command.
    pub check_timeout: Option<Duration>,
    /// D5: schema output for every MVP stage.
    pub output_mode: OutputMode,
    /// Flat (default, D5/D2) or oneOf action schema.
    pub schema_mode: SchemaMode,
    /// Overrides the tier's execute actions per step (0003 §4), for experiments.
    pub execute_actions: Option<u32>,
}

impl Default for StageConfig {
    fn default() -> Self {
        Self {
            mode: Mode::Ask,
            interactive: false,
            window: cl_budget::formula::DEFAULT_WINDOW,
            budget_params: BudgetParams::default(),
            id_slot: Some(0),
            temperature: 0.2,
            seed: None,
            thinking_clarify: Some(true),
            thinking_locate: Some(false),
            thinking_execute: Some(false),
            clarify: ClarifyPolicy::Auto,
            summary_call: SummaryCall::Auto,
            check_timeout: None,
            output_mode: OutputMode::Schema,
            schema_mode: SchemaMode::Flat,
            execute_actions: None,
        }
    }
}

/// The limits of 0003 §4 for one T bucket; the MVP's implicit step gets twice the
/// execute actions because it carries the whole task.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Limits {
    pub locate_actions: u32,
    pub execute_actions: u32,
    /// K_fix: failed checks of one step (pass-through `verify` checks included).
    pub k_fix: u32,
    /// Overall verification failures that go back to execute; one more stops.
    pub verify_all_rounds: u32,
    /// Model calls of the whole task.
    pub total_calls: u32,
}

impl Limits {
    pub fn for_tier(tier: Tier) -> Self {
        let (locate, execute, total) = match tier {
            Tier::Small => (12, 8, 120),
            Tier::Medium => (16, 10, 150),
            Tier::Large => (20, 12, 180),
        };
        Self {
            locate_actions: locate,
            execute_actions: execute * 2,
            k_fix: 3,
            verify_all_rounds: 2,
            total_calls: total,
        }
    }

    /// No-progress window (0003 §6): half the stage's action limit.
    pub fn no_progress(&self, locate: bool) -> u32 {
        let limit = if locate {
            self.locate_actions
        } else {
            self.execute_actions
        };
        (limit / 2).max(2)
    }
}

/// The `auto` clarify heuristic: skip when the request already names something
/// concrete (a path, an identifier, a test, an error) and is not a bare question.
pub fn needs_clarify(request: &str) -> bool {
    let text = request.trim();
    if text.chars().count() < 25 {
        return true;
    }
    let concrete = text.contains('/')
        || text.contains('\\')
        || text.contains('`')
        || text.contains("::")
        || text.contains('_')
        || text.contains('(')
        || text
            .split_whitespace()
            .any(|w| w.contains('.') && w.len() > 3 && !w.ends_with('.'))
        || ["test", "error", "fail", "bug", "fix", "add", "rename", "implement", "测试", "错误", "修复", "增加", "实现"]
            .iter()
            .any(|w| text.to_lowercase().contains(w));
    let question_only = text.ends_with('?') || text.ends_with('？');
    !concrete || (question_only && text.chars().count() < 80)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn limits_follow_the_tier_table() {
        let small = Limits::for_tier(Tier::Small);
        assert_eq!(
            (small.locate_actions, small.execute_actions, small.total_calls),
            (12, 16, 120)
        );
        assert_eq!(Limits::for_tier(Tier::Large).execute_actions, 24);
        assert_eq!(small.no_progress(true), 6);
    }

    #[test]
    fn clarify_heuristic() {
        assert!(needs_clarify("make it faster"));
        assert!(!needs_clarify(
            "Fix the off-by-one bug in src/lib.rs so that `cargo test` passes"
        ));
        assert!(needs_clarify("could you improve the general quality of things?"));
    }
}
