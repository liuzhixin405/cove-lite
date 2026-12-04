//! Undo (0008 §5): by step or for the whole task, operation by operation in reverse
//! order, never over a user's change.

use std::collections::BTreeMap;

use cl_infra::{Error, Result};
use serde::{Deserialize, Serialize};

use crate::{
    events::EventKind,
    ops::{ConflictFile, UNKNOWN, restore_from_head},
    schema::{Change, ChangeKind},
    session::Session,
    snapshot::FileEffect,
    util::{self, ABSENT, DELETED},
};

/// What to undo.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UndoScope {
    /// Every change of the task, newest first.
    Task,
    /// The changes of one step (refused for a file a later step changed too).
    Step(u32),
}

/// A shell change that undo did not restore.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ShellLeftover {
    pub file: String,
    pub effect: FileEffect,
    /// It could be restored from `HEAD` (ask the user, then undo again with
    /// `restore_shell_from_head`).
    pub restorable: bool,
}

/// The baseline check after a whole-task undo (0008 §5).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct BaselineReport {
    /// `HEAD` moved since the task started (e.g. a commit by a shell command).
    pub head_changed: bool,
    /// Files dirty before the task that are exactly as they were.
    pub preexisting_intact: Vec<String>,
    /// Files dirty before the task that differ now.
    pub preexisting_changed: Vec<String>,
    /// Touched files back to their baseline content.
    pub touched_restored: Vec<String>,
    /// Touched files that are not back to their baseline content.
    pub touched_differs: Vec<String>,
}

/// What undo did, or why it did nothing.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct UndoReport {
    /// Non-empty: files changed outside the task; nothing was undone.
    pub conflicts: Vec<ConflictFile>,
    /// Files written back to earlier content.
    pub restored: Vec<String>,
    /// Files the task had created, removed.
    pub deleted: Vec<String>,
    /// Directories the task had created, removed because they became empty.
    pub removed_dirs: Vec<String>,
    /// Shell-changed files restored from `HEAD`.
    pub shell_restored: Vec<String>,
    /// Shell changes left as they are; with any of these (or `shell_effects_unknown`)
    /// tell the user undo only guarantees `edit`/`write` changes.
    pub shell_leftovers: Vec<ShellLeftover>,
    /// A non-read-only command ran in a non-git workspace: its effects are unknown.
    pub shell_effects_unknown: bool,
    /// Only for a whole-task undo with a baseline.
    pub baseline: Option<BaselineReport>,
}

impl Session {
    /// Undoes the task's (or one step's) changes (0008 §5):
    ///
    /// 1. every file's chain of operations is checked first: its current hash must
    ///    equal the last operation's `after_hash`, otherwise nothing is changed and the
    ///    conflicts are returned;
    /// 2. operations are undone newest first, originals restored atomically;
    /// 3. files created by `write` are removed, and directories it created once empty;
    /// 4. shell changes restorable from `HEAD` are restored only with
    ///    `restore_shell_from_head`; the rest are listed;
    /// 5. a whole-task undo ends with a baseline check.
    ///
    /// An operation still in flight must be committed, reverted or recovered first.
    pub fn undo(&mut self, scope: UndoScope, restore_shell_from_head: bool) -> Result<UndoReport> {
        if let Some(op) = &self.state.current_op {
            return Err(Error::Session(format!(
                "operation {} is in flight; recover or revert it first",
                op.op_id
            )));
        }
        let selected: Vec<usize> = self
            .state
            .changes
            .iter()
            .enumerate()
            .filter(|(_, c)| match scope {
                UndoScope::Task => true,
                UndoScope::Step(step) => c.step == step,
            })
            .map(|(index, _)| index)
            .collect();
        if let UndoScope::Step(step) = scope {
            for &index in &selected {
                let file = &self.state.changes[index].file;
                if !file.is_empty()
                    && self
                        .state
                        .changes
                        .iter()
                        .any(|c| &c.file == file && c.step > step)
                {
                    return Err(Error::Session(format!(
                        "{file} was changed again by a later step; undo that step first"
                    )));
                }
            }
        }
        let mut report = UndoReport::default();
        // Per-file chains in operation order (changes are appended in that order).
        let mut chains: BTreeMap<String, Vec<usize>> = BTreeMap::new();
        for &index in &selected {
            let change = &self.state.changes[index];
            if change.file.is_empty() {
                report.shell_effects_unknown = true;
                continue;
            }
            chains.entry(change.file.clone()).or_default().push(index);
        }

        // 1. Conflict check before touching anything.
        for (file, chain) in &chains {
            let last = &self.state.changes[*chain.last().expect("non-empty chain")];
            let actual = util::hash_file(&util::join_rel(self.workspace.root(), file))?;
            if actual != last.after_hash {
                report.conflicts.push(ConflictFile {
                    file: file.clone(),
                    expected: last.after_hash.clone(),
                    actual,
                });
            }
        }
        if !report.conflicts.is_empty() {
            self.log(
                EventKind::User,
                serde_json::json!({ "undo": "conflict", "files": report.conflicts }),
            )?;
            return Ok(report);
        }

        // 2–4. Undo each chain newest first.
        let info = util::git_info(self.workspace.root())?;
        let mut undone: Vec<usize> = Vec::new();
        let mut dirs = Vec::new();
        let mut fully_undone: Vec<String> = Vec::new();
        for (file, chain) in &chains {
            let mut complete = true;
            let mut deleted = false;
            for &index in chain.iter().rev() {
                let change: Change = self.state.changes[index].clone();
                match change.kind {
                    ChangeKind::Edit | ChangeKind::Create => {
                        let meta = self.load_meta(&change.op_id)?;
                        self.restore_checkpoint(&meta, &mut dirs)?;
                        deleted = !meta.original;
                        undone.push(index);
                    }
                    ChangeKind::Shell => {
                        let effects = self.load_effects(&change.op_id)?;
                        let shell = effects.files.iter().find(|c| &c.file == file);
                        let effect = shell.map_or(FileEffect::Modified, |c| c.effect);
                        let restorable = shell.is_some_and(|c| c.restorable);
                        match (&info, restorable && restore_shell_from_head) {
                            (Some(info), true) => {
                                restore_from_head(self.workspace.root(), info, file)?;
                                report.shell_restored.push(file.clone());
                                deleted = false;
                                undone.push(index);
                            }
                            _ => {
                                report.shell_leftovers.push(ShellLeftover {
                                    file: file.clone(),
                                    effect,
                                    restorable,
                                });
                                complete = false;
                                break;
                            }
                        }
                    }
                }
            }
            if complete {
                fully_undone.push(file.clone());
            }
            let touched = chain.iter().any(|index| undone.contains(index));
            if touched && !report.shell_restored.contains(file) {
                if deleted {
                    report.deleted.push(file.clone());
                } else {
                    report.restored.push(file.clone());
                }
            }
        }
        report.removed_dirs = self.remove_empty_dirs(&dirs);
        if report.shell_effects_unknown {
            undone.extend(
                selected
                    .iter()
                    .copied()
                    .filter(|&i| self.state.changes[i].after_hash == UNKNOWN),
            );
        }

        // Forget the undone changes and their checkpoints.
        let undone_ops: Vec<String> = undone
            .iter()
            .map(|&i| self.state.changes[i].op_id.clone())
            .collect();
        let removed: Vec<Change> = undone
            .iter()
            .map(|&i| self.state.changes[i].clone())
            .collect();
        self.update(|state| state.changes.retain(|c| !removed.contains(c)))?;
        for op_id in undone_ops {
            if !self.state.changes.iter().any(|c| c.op_id == op_id) {
                let _ = std::fs::remove_dir_all(self.paths.checkpoint(&op_id));
            }
        }

        // 5. Baseline check.
        if scope == UndoScope::Task
            && let (Some(baseline), Some(info)) = (self.state.baseline.clone(), &info)
        {
            let root = self.workspace.root();
            let mut check = BaselineReport {
                head_changed: util::git_head(root)? != baseline.head,
                ..Default::default()
            };
            let mut recorded: BTreeMap<&str, &str> = BTreeMap::new();
            for entry in &baseline.dirty {
                recorded.insert(&entry.file, &entry.hash);
                let now = util::hash_file(&util::join_rel(root, &entry.file))?;
                let now = if now == ABSENT {
                    DELETED.to_owned()
                } else {
                    now
                };
                if now == entry.hash {
                    check.preexisting_intact.push(entry.file.clone());
                } else {
                    check.preexisting_changed.push(entry.file.clone());
                }
            }
            for file in &fully_undone {
                let expected = match recorded.get(file.as_str()) {
                    Some(&hash) if hash == DELETED => ABSENT.to_owned(),
                    Some(&hash) => hash.to_owned(),
                    None => util::git_show_head(root, info, file)?
                        .map_or_else(|| ABSENT.to_owned(), |bytes| util::hash_bytes(&bytes)),
                };
                if util::hash_file(&util::join_rel(root, file))? == expected {
                    check.touched_restored.push(file.clone());
                } else {
                    check.touched_differs.push(file.clone());
                }
            }
            report.baseline = Some(check);
        }
        self.log(
            EventKind::User,
            serde_json::json!({ "undo": match scope { UndoScope::Task => "task".to_owned(), UndoScope::Step(n) => format!("step {n}") },
                "report": report }),
        )?;
        Ok(report)
    }
}
