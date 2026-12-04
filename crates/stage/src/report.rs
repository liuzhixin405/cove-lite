//! Program-generated reports: the summary checklist (0003 §3.7) and the stop report
//! (0003 §8). No model call is needed for either.

use std::collections::HashMap;

use cl_state::{ChangeKind, EventKind, FactKind, Outcome, Session, Stage};

/// Lines added and removed in one file since the task started.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FileStat {
    pub file: String,
    pub added: usize,
    pub removed: usize,
    /// `created`, `edited`, `shell` or `deleted`.
    pub kind: &'static str,
}

/// One check run, from the event log.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CheckRun {
    pub scope: String,
    pub command: String,
    pub passed: bool,
    pub errors: Vec<String>,
}

/// Per-line multiset difference: exact for pure additions/removals, a close bound
/// otherwise; good enough for a `+N -M` summary.
pub fn line_diff(old: &str, new: &str) -> (usize, usize) {
    let mut counts: HashMap<&str, isize> = HashMap::new();
    for line in old.lines() {
        *counts.entry(line).or_default() += 1;
    }
    for line in new.lines() {
        *counts.entry(line).or_default() -= 1;
    }
    let removed = counts.values().filter(|n| **n > 0).map(|n| *n as usize).sum();
    let added = counts.values().filter(|n| **n < 0).map(|n| (-*n) as usize).sum();
    (added, removed)
}

/// Diff statistics of every file the task changed: its content before the task's first
/// operation on it (from that operation's checkpoint) against the workspace now.
pub fn diff_stats(session: &Session) -> Vec<FileStat> {
    let state = session.state();
    let mut order: Vec<&str> = Vec::new();
    let mut first: HashMap<&str, (&str, ChangeKind)> = HashMap::new();
    for change in &state.changes {
        if change.file.is_empty() {
            continue;
        }
        if !first.contains_key(change.file.as_str()) {
            order.push(&change.file);
            first.insert(&change.file, (&change.op_id, change.kind));
        }
    }
    let root = session.workspace().root();
    order
        .into_iter()
        .map(|file| {
            let (op_id, kind) = first[file];
            let now = std::fs::read(cl_state::util::join_rel(root, file)).ok();
            let before = match kind {
                ChangeKind::Create => Some(Vec::new()),
                ChangeKind::Edit => {
                    std::fs::read(session.paths().checkpoint(op_id).join("original")).ok()
                }
                ChangeKind::Shell => None,
            };
            let text = |b: &Option<Vec<u8>>| {
                b.as_deref()
                    .map(|b| String::from_utf8_lossy(b).into_owned())
                    .unwrap_or_default()
            };
            let (added, removed) = match &before {
                Some(_) => line_diff(&text(&before), &text(&now)),
                None => (0, 0),
            };
            let kind = match (kind, now.is_some()) {
                (_, false) => "deleted",
                (ChangeKind::Create, _) => "created",
                (ChangeKind::Edit, _) => "edited",
                (ChangeKind::Shell, _) => "shell",
            };
            FileStat {
                file: file.to_owned(),
                added,
                removed,
                kind,
            }
        })
        .collect()
}

/// All check runs logged so far, oldest first.
pub fn checks_run(session: &Session) -> Vec<CheckRun> {
    let Ok(events) = session.events().read_all() else {
        return Vec::new();
    };
    events
        .into_iter()
        .filter(|e| e.kind == EventKind::Check)
        .map(|e| {
            let check: cl_state::CheckData = serde_json::from_value(e.data).unwrap_or_default();
            CheckRun {
                scope: if check.scope.is_empty() { "?".to_owned() } else { check.scope },
                command: if check.command.is_empty() { "?".to_owned() } else { check.command },
                passed: check.passed,
                errors: check.first_errors,
            }
        })
        .collect()
}

fn stats_lines(stats: &[FileStat]) -> String {
    if stats.is_empty() {
        return "  (no files changed)\n".to_owned();
    }
    let mut out = String::new();
    for s in stats {
        if s.kind == "shell" {
            out.push_str(&format!("  {}  (changed by a shell command)\n", s.file));
        } else {
            out.push_str(&format!("  {}  +{} -{}  ({})\n", s.file, s.added, s.removed, s.kind));
        }
    }
    out
}

pub fn outcome_label(outcome: Option<Outcome>) -> &'static str {
    match outcome {
        Some(Outcome::Passed) => "passed",
        Some(Outcome::Unverified) => "unverified",
        Some(Outcome::Stopped) => "stopped",
        None => "unfinished",
    }
}

/// The summary checklist (0003 §3.7): changed files, checks and their results,
/// unfinished items and recorded assumptions.
pub fn checklist(session: &Session, outcome: Option<Outcome>) -> String {
    let state = session.state();
    let mut out = format!("Outcome: {}\n", outcome_label(outcome));
    if outcome == Some(Outcome::Unverified) {
        let project = &state.project;
        let configured = [&project.check_build, &project.check_test]
            .iter()
            .any(|c| c.as_ref().is_some_and(|a| !a.is_empty()));
        if state.changes.is_empty() {
            out.push_str(
                "  No change was applied, so passing checks do not show the request is done; \
                 please confirm the task really needs no change.\n",
            );
        }
        if !configured {
            out.push_str("  No check command is configured.\n");
        }
    }
    out.push_str("Changed files:\n");
    out.push_str(&stats_lines(&diff_stats(session)));
    let checks = checks_run(session);
    out.push_str("Checks:\n");
    if checks.is_empty() {
        out.push_str("  (none ran)\n");
    }
    // The latest run per (scope, command) is what matters; earlier failures are history.
    let mut latest: Vec<&CheckRun> = Vec::new();
    for check in &checks {
        latest.retain(|c| !(c.scope == check.scope && c.command == check.command));
        latest.push(check);
    }
    for check in latest {
        out.push_str(&format!(
            "  [{}] {} - {}\n",
            check.scope,
            check.command,
            if check.passed { "passed" } else { "failed" }
        ));
    }
    let open: Vec<&str> = state
        .plan
        .iter()
        .filter(|p| p.status != cl_state::StepStatus::Passed)
        .map(|p| p.intent.as_str())
        .collect();
    if !open.is_empty() && outcome != Some(Outcome::Passed) {
        out.push_str("Not done:\n");
        for intent in open {
            out.push_str(&format!("  - {}\n", cl_infra::text::clip_chars(intent, 120)));
        }
    }
    let assumptions: Vec<&cl_state::Fact> = state
        .facts
        .iter()
        .filter(|f| matches!(f.kind, FactKind::Assumption | FactKind::User))
        .collect();
    if !assumptions.is_empty() {
        out.push_str("Assumptions and user notes:\n");
        for f in assumptions {
            out.push_str(&format!("  - {}: {}\n", f.id, f.text));
        }
    }
    out.trim_end().to_owned()
}

/// The stop report (0003 §8): where and why it stopped, the last 3 failures, the
/// changes so far, the failing check and the two ways on.
pub fn stop_report(session: &Session, stage: Stage, reason: &str, detail: &str) -> String {
    let state = session.state();
    let mut out = format!("STOPPED in stage {}: {reason}", stage.as_str());
    if !detail.is_empty() {
        out.push_str(&format!(" ({detail})"));
    }
    out.push('\n');
    if !state.failures.is_empty() {
        out.push_str("Last failures:\n");
        for f in state.failures.iter().rev().take(3) {
            out.push_str(&format!(
                "  - [{}] {}: {}\n",
                f.level,
                f.what,
                cl_infra::text::one_line(&cl_infra::text::clip_chars(&f.error, 200))
            ));
        }
    }
    out.push_str("Changes kept (not rolled back):\n");
    out.push_str(&stats_lines(&diff_stats(session)));
    if let Some(check) = checks_run(session).into_iter().rev().find(|c| !c.passed) {
        out.push_str(&format!("Failing check: {}\n", check.command));
        for e in check.errors.iter().take(3) {
            out.push_str(&format!("  {e}\n"));
        }
    }
    out.push_str(&format!(
        "Next: add information and continue with `cove-lite resume {id} --note \"...\"`, \
         or revert this task's changes with `cove-lite undo {id}`.",
        id = session.id()
    ));
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn line_diff_counts() {
        assert_eq!(line_diff("a\nb\nc\n", "a\nB\nc\nd\n"), (2, 1));
        assert_eq!(line_diff("", "x\ny"), (2, 0));
    }
}
