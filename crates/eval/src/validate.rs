//! Runner self-test with fake agents (0007 "验证" 1 / "评测系统验收").
//!
//! empty → every task fails; reference → every task passes; timeout and crash → fail, and the
//! worktree is removed. Any invalid run also violates the expectations.

use std::fmt::Write;
use std::path::Path;
use std::time::Duration;

use crate::agent::{AgentKind, CRASH_EXIT_CODE};
use crate::runner::{self, RunConfig, RunRecord};
use crate::util::Result;
use crate::verdict::Verdict;

pub const AGENTS: [&str; 4] = ["empty", "reference", "timeout", "crash"];

/// Problems with one record under the given fake agent (empty = as expected).
pub fn check_expectation(agent: &str, r: &RunRecord) -> Vec<String> {
    let mut p = Vec::new();
    if r.verdict == Verdict::Invalid {
        p.push(format!(
            "invalid: {}",
            r.invalid_reason.clone().unwrap_or_default()
        ));
        return p;
    }
    let expected = if agent == "reference" {
        Verdict::Pass
    } else {
        Verdict::Fail
    };
    if r.verdict != expected {
        p.push(format!(
            "expected {}, got {}",
            expected.as_str(),
            r.verdict.as_str()
        ));
    }
    match agent {
        "timeout" if !r.agent_timed_out => p.push("agent was not timed out".into()),
        "crash" if r.agent_exit_code != Some(CRASH_EXIT_CODE) => {
            p.push(format!("crash agent exit code {:?}", r.agent_exit_code))
        }
        "reference" if r.agent_exit_code != Some(0) => p.push("patch.diff did not apply".into()),
        _ => {}
    }
    if !r.cleanup_ok {
        p.push(format!(
            "cleanup: {}",
            r.cleanup_error.clone().unwrap_or_default()
        ));
    } else if !r.worktree.is_empty() && Path::new(&r.worktree).exists() {
        p.push(format!("worktree left behind: {}", r.worktree));
    }
    p
}

pub struct ValidateOutcome {
    pub table: String,
    pub ok: bool,
}

/// Run the four fake agents over all tasks. `base` provides paths, tier, env and filters; its
/// `agent`, `seeds` and `out_dir` are replaced per agent. The timeout agent gets
/// `timeout_agent_limit` instead of the task's timeout.
pub fn validate(base: &RunConfig, timeout_agent_limit: Duration) -> Result<ValidateOutcome> {
    let mut per_agent: Vec<(&str, Vec<RunRecord>)> = Vec::new();
    for agent in AGENTS {
        let mut cfg = base.clone();
        cfg.agent = AgentKind::parse(agent)?;
        cfg.seeds = vec!["0".into()];
        cfg.tiers.truncate(1);
        cfg.out_dir = base.out_dir.join(agent);
        if agent == "timeout" {
            cfg.agent_timeout = Some(timeout_agent_limit);
        }
        if !cfg.quiet {
            eprintln!("== validate: agent `{agent}`");
        }
        let res = runner::run_eval(&cfg)?;
        per_agent.push((agent, res.records));
    }

    let mut ok = true;
    let mut table =
        String::from("| task | empty | reference | timeout | crash |\n|---|---|---|---|---|\n");
    let mut problems = String::new();
    let tasks: Vec<String> = per_agent[0].1.iter().map(|r| r.task.clone()).collect();
    for task in &tasks {
        let mut row = format!("| {task} |");
        for (agent, recs) in &per_agent {
            let Some(r) = recs.iter().find(|r| &r.task == task) else {
                ok = false;
                row.push_str(" missing ✗ |");
                continue;
            };
            let p = check_expectation(agent, r);
            let mark = if p.is_empty() { "✓" } else { "✗" };
            let extra = if r.agent_timed_out { " (timeout)" } else { "" };
            let _ = write!(row, " {}{extra} {mark} |", r.verdict.as_str());
            if !p.is_empty() {
                ok = false;
                let _ = writeln!(problems, "- {task} / {agent}: {}", p.join("; "));
            }
        }
        table.push_str(&row);
        table.push('\n');
    }
    if !problems.is_empty() {
        table.push_str("\nViolations:\n");
        table.push_str(&problems);
    }
    let _ = writeln!(table, "\nresult: {}", if ok { "OK" } else { "FAILED" });
    Ok(ValidateOutcome { table, ok })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expectations() {
        let mut r = crate::report::tests_support::rec("t", Verdict::Fail);
        assert!(check_expectation("empty", &r).is_empty());
        assert!(!check_expectation("reference", &r).is_empty());
        assert!(!check_expectation("timeout", &r).is_empty());
        r.agent_timed_out = true;
        assert!(check_expectation("timeout", &r).is_empty());
        r.cleanup_ok = false;
        assert!(!check_expectation("timeout", &r).is_empty());
        let mut r = crate::report::tests_support::rec("t", Verdict::Invalid);
        r.invalid_reason = Some("setup failed".into());
        assert!(check_expectation("empty", &r)[0].contains("setup failed"));
    }
}
