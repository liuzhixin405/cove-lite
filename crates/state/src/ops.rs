//! The operation state machine, write order and crash recovery (0004 §6), with the
//! operation-level checkpoints and shell snapshots of 0008 §4.
//!
//! Write order of an `edit`/`write` (`state.json` is the only source of truth; events
//! are audit only):
//!
//! 1. new content and expected `after_hash` computed in memory, `op_id` allocated;
//! 2. checkpoint written to `checkpoints/<op_id>/` (temp file + fsync + rename);
//! 3. `state.json`: `current_op.state = prepared`; event;
//! 4. workspace file replaced atomically (same-directory temp file + fsync + rename);
//! 5. `state.json`: `applied` (actual hash verified == expected); event;
//! 6. after the caller's checks: [`Session::commit`] moves the op into `changes` and
//!    clears `current_op`.
//!
//! [`Session::prepare_file_op`] does 1–3, [`Session::apply`] 4–5. Shell commands use
//! [`Session::prepare_shell_op`] (pre-run snapshot instead of a checkpoint) and
//! [`Session::finish_shell_op`] (post-run snapshot and diff). [`Session::recover`]
//! implements the recovery table.

use std::path::Path;

use cl_infra::{Error, ResolvedPath, Result, persist};
use serde::{Deserialize, Serialize};

use crate::{
    events::EventKind,
    schema::{Change, ChangeKind, CurrentOp, OpKind, OpState, Target},
    session::Session,
    snapshot::{self, ShellEffects, Snapshot},
    util::{self, ABSENT},
};

/// Points in the write order where tests can simulate a crash.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CrashPoint {
    /// After step 1 (nothing persisted).
    AfterCompute,
    /// After step 2 (checkpoint written, `current_op` not yet).
    AfterCheckpoint,
    /// After step 3 (`prepared` persisted, workspace untouched).
    AfterPrepared,
    /// After step 4 (workspace written, still `prepared` on disk).
    AfterWrite,
    /// After step 5 (`applied` persisted).
    AfterApplied,
    /// After step 6 (committed).
    AfterCommit,
}

#[cfg(any(test, feature = "fault-injection"))]
thread_local! {
    // Already `const`; the lint misfires on this initializer.
    #[allow(clippy::missing_const_for_thread_local)]
    static CRASH_AT: std::cell::Cell<Option<CrashPoint>> = const { std::cell::Cell::new(None) };
}

/// Makes the next write-order step on this thread fail right after `point`, as if the
/// process died there (fault injection; test builds and the `fault-injection` feature).
#[cfg(any(test, feature = "fault-injection"))]
pub fn set_crash_point(point: Option<CrashPoint>) {
    CRASH_AT.with(|cell| cell.set(point));
}

#[cfg(any(test, feature = "fault-injection"))]
fn crash(point: CrashPoint) -> Result<()> {
    if CRASH_AT.with(|cell| cell.get()) == Some(point) {
        CRASH_AT.with(|cell| cell.set(None));
        return Err(Error::Session(format!("injected crash {point:?}")));
    }
    Ok(())
}

#[cfg(not(any(test, feature = "fault-injection")))]
#[inline(always)]
fn crash(_: CrashPoint) -> Result<()> {
    Ok(())
}

/// `checkpoints/<op_id>/meta.json` of an `edit`/`write`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CheckpointMeta {
    pub op_id: String,
    pub kind: OpKind,
    pub file: String,
    pub before_hash: String,
    pub after_hash: String,
    /// The original bytes are in `checkpoints/<op_id>/original`; `false`: the file did
    /// not exist.
    pub original: bool,
    /// Directories the write will create (workspace-relative, outermost first).
    pub created_dirs: Vec<String>,
}

/// An `edit`/`write` between [`Session::prepare_file_op`] and [`Session::apply`].
#[derive(Debug)]
pub struct PendingOp {
    pub op_id: String,
    path: ResolvedPath,
    bytes: Vec<u8>,
}

/// A file whose hash matches neither side of the op (an external change).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ConflictFile {
    pub file: String,
    /// What the task expected the file to be.
    pub expected: String,
    pub actual: String,
}

/// What crash recovery decided (0004 §6).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RecoveryOutcome {
    /// No operation was in flight.
    Clean,
    /// The op had not taken effect (all hashes == `before_hash`): discarded
    /// (`reverted`). Go back to `execute` and let the model decide again.
    NotApplied { op_id: String },
    /// The op took full effect (all hashes == expected `after_hash`); now `applied`.
    /// Re-run its checks, then [`Session::commit`].
    Applied { op_id: String },
    /// External change: stop and ask the user — keep the workspace as it is
    /// ([`Session::resolve_conflict`]`(true)`) or restore the checkpoint
    /// ([`Session::revert`]).
    Conflict {
        op_id: String,
        files: Vec<ConflictFile>,
    },
    /// A shell command was prepared; whether it ran is unknown. It is never replayed.
    /// The snapshot diff is recorded (op now `applied`); ask the user to continue
    /// ([`Session::commit`]) or undo these files ([`Session::revert`]).
    ShellUncertain {
        op_id: String,
        effects: ShellEffects,
    },
}

/// Result of [`Session::recover`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Recovery {
    /// Checkpoint directories no state referenced (crash before step 3), deleted.
    pub orphans_removed: Vec<String>,
    pub outcome: RecoveryOutcome,
}

/// What [`Session::revert`] did.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RevertReport {
    pub restored: Vec<String>,
    /// Shell changes that could not be restored automatically (listed for the user).
    pub not_restored: Vec<String>,
}

fn op_number(id: &str) -> Option<u32> {
    id.strip_prefix("op-")?.parse().ok()
}

impl Session {
    fn next_op_id(&self) -> Result<(String, String)> {
        let mut max = self
            .state
            .changes
            .iter()
            .filter_map(|c| op_number(&c.op_id))
            .chain(
                self.state
                    .current_op
                    .iter()
                    .filter_map(|op| op_number(&op.op_id)),
            )
            .max()
            .unwrap_or(0);
        if let Ok(entries) = std::fs::read_dir(self.paths.checkpoints()) {
            for entry in entries.flatten() {
                if let Some(n) = entry.file_name().to_str().and_then(op_number) {
                    max = max.max(n);
                }
            }
        }
        Ok((format!("op-{:04}", max + 1), format!("cp-{:04}", max + 1)))
    }

    fn require_no_op(&self) -> Result<()> {
        match &self.state.current_op {
            Some(op) => Err(Error::Session(format!(
                "operation {} is still {:?}; commit, revert or recover it first",
                op.op_id, op.state
            ))),
            None => Ok(()),
        }
    }

    fn log_op(&mut self, op_id: &str, state: &str, extra: serde_json::Value) -> Result<()> {
        let mut data = serde_json::json!({ "op_id": op_id, "state": state });
        if let (Some(map), serde_json::Value::Object(extra)) = (data.as_object_mut(), extra) {
            map.extend(extra);
        }
        self.log(EventKind::Op, data)?;
        Ok(())
    }

    /// Steps 1–3 for an `edit` or `write` of `path` with the complete new content:
    /// computes `before_hash` (or `absent`) and the expected `after_hash`, writes the
    /// checkpoint (original bytes or "did not exist", plus the directories the write
    /// will create), then persists `current_op = prepared`. The workspace is untouched.
    pub fn prepare_file_op(
        &mut self,
        kind: OpKind,
        path: &ResolvedPath,
        new_bytes: Vec<u8>,
    ) -> Result<PendingOp> {
        if kind == OpKind::Shell {
            return Err(Error::Session("use prepare_shell_op for shell".into()));
        }
        self.require_no_op()?;
        let path = self.workspace.check_writable(path)?;
        let original = match std::fs::read(path.abs()) {
            Ok(bytes) => Some(bytes),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => None,
            Err(err) => return Err(persist::io_context("read", path.abs(), err)),
        };
        let before_hash = original
            .as_deref()
            .map_or_else(|| ABSENT.to_owned(), util::hash_bytes);
        let after_hash = util::hash_bytes(&new_bytes);
        let created_dirs = self.missing_dirs(path.abs());
        let (op_id, checkpoint) = self.next_op_id()?;
        crash(CrashPoint::AfterCompute)?;

        let dir = self.paths.checkpoint(&op_id);
        std::fs::create_dir_all(&dir).map_err(|err| persist::io_context("create", &dir, err))?;
        if let Some(original) = &original {
            persist::write_atomic(&dir.join("original"), original, true)?;
        }
        let meta = CheckpointMeta {
            op_id: op_id.clone(),
            kind,
            file: path.rel().to_owned(),
            before_hash: before_hash.clone(),
            after_hash: after_hash.clone(),
            original: original.is_some(),
            created_dirs: created_dirs.clone(),
        };
        persist::write_atomic(&dir.join("meta.json"), &serde_json::to_vec(&meta)?, true)?;
        crash(CrashPoint::AfterCheckpoint)?;

        let op = CurrentOp {
            op_id: op_id.clone(),
            kind,
            state: OpState::Prepared,
            idempotent: true,
            checkpoint,
            targets: vec![Target {
                file: path.rel().to_owned(),
                before_hash: before_hash.clone(),
                after_hash: after_hash.clone(),
            }],
            shell_snapshot: None,
        };
        self.try_update(|state| {
            if state.current_op.is_some() {
                return Err(Error::Session("another operation is in flight".into()));
            }
            state.current_op = Some(op);
            Ok(())
        })?;
        self.log_op(
            &op_id,
            "prepared",
            serde_json::json!({ "kind": kind, "file": path.rel(), "before_hash": before_hash,
                "after_hash": after_hash, "created_dirs": created_dirs }),
        )?;
        crash(CrashPoint::AfterPrepared)?;
        Ok(PendingOp {
            op_id,
            path,
            bytes: new_bytes,
        })
    }

    /// Workspace-relative ancestors of `abs` that do not exist yet, outermost first.
    fn missing_dirs(&self, abs: &Path) -> Vec<String> {
        let root = self.workspace.root();
        let mut missing = Vec::new();
        let mut current = abs.parent();
        while let Some(dir) = current {
            if dir.exists() || !dir.starts_with(root) || dir == root {
                break;
            }
            if let Ok(rel) = dir.strip_prefix(root) {
                missing.push(rel_string(rel));
            }
            current = dir.parent();
        }
        missing.reverse();
        missing
    }

    /// Steps 4–5: replaces the workspace file atomically (creating missing directories),
    /// verifies its hash equals the expected `after_hash`, persists `applied`.
    pub fn apply(&mut self, op: PendingOp) -> Result<()> {
        let current = self
            .state
            .current_op
            .as_ref()
            .filter(|current| current.op_id == op.op_id && current.state == OpState::Prepared)
            .ok_or_else(|| Error::Session(format!("{} is not the prepared op", op.op_id)))?;
        let expected = current.targets[0].after_hash.clone();
        let created = self.workspace.write(&op.path, &op.bytes)?;
        crash(CrashPoint::AfterWrite)?;
        let actual = util::hash_file(op.path.abs())?;
        if actual != expected {
            return Err(Error::Workspace(format!(
                "{} changed while being written (hash {actual}, expected {expected})",
                op.path.rel()
            )));
        }
        self.set_op_state(OpState::Applied)?;
        let created: Vec<String> = created
            .iter()
            .filter_map(|dir| dir.strip_prefix(self.workspace.root()).ok())
            .map(rel_string)
            .collect();
        self.log_op(
            &op.op_id,
            "applied",
            serde_json::json!({ "file": op.path.rel(), "created_dirs": created }),
        )?;
        crash(CrashPoint::AfterApplied)?;
        Ok(())
    }

    fn set_op_state(&mut self, to: OpState) -> Result<()> {
        self.try_update(|state| {
            let op = state
                .current_op
                .as_mut()
                .ok_or_else(|| Error::Session("no operation in flight".into()))?;
            op.state = to;
            Ok(())
        })
    }

    /// Step 6: accepts the `applied` op (its check passed, or failed and is left to the
    /// model — failing is not rolling back): records it in `changes` and clears
    /// `current_op`. Returns the new change records.
    pub fn commit(&mut self) -> Result<Vec<Change>> {
        let op = self
            .state
            .current_op
            .clone()
            .filter(|op| op.state == OpState::Applied)
            .ok_or_else(|| Error::Session("no applied operation to commit".into()))?;
        let step = self.state.step;
        let mut changes: Vec<Change> = op
            .targets
            .iter()
            .map(|target| Change {
                file: target.file.clone(),
                step,
                op_id: op.op_id.clone(),
                checkpoint: op.checkpoint.clone(),
                kind: match op.kind {
                    OpKind::Shell => ChangeKind::Shell,
                    _ if target.before_hash == ABSENT => ChangeKind::Create,
                    _ => ChangeKind::Edit,
                },
                after_hash: target.after_hash.clone(),
            })
            .collect();
        if op.kind == OpKind::Shell && op.shell_snapshot.is_none() {
            // Non-git workspace: effects unknown; keep a marker so undo reports it.
            changes.push(Change {
                file: String::new(),
                step,
                op_id: op.op_id.clone(),
                checkpoint: op.checkpoint.clone(),
                kind: ChangeKind::Shell,
                after_hash: UNKNOWN.to_owned(),
            });
        }
        let recorded = changes.clone();
        self.update(|state| {
            state.changes.extend(recorded);
            state.current_op = None;
        })?;
        if changes.is_empty() {
            let _ = std::fs::remove_dir_all(self.paths.checkpoint(&op.op_id));
        }
        self.log_op(
            &op.op_id,
            "committed",
            serde_json::json!({ "files": changes.iter().map(|c| c.file.clone()).collect::<Vec<_>>() }),
        )?;
        crash(CrashPoint::AfterCommit)?;
        Ok(changes)
    }

    /// Restores the in-flight op from its checkpoint and marks it `reverted` (then
    /// clears `current_op`). For `edit`/`write` the original content (or absence) is
    /// written back unconditionally — call it only when the user or the stage machine
    /// chose to discard the op. For shell, the snapshot diff is taken if not done yet,
    /// files restorable from `HEAD` whose content is still what the command left are
    /// restored, the rest are listed.
    pub fn revert(&mut self) -> Result<RevertReport> {
        let op = self
            .state
            .current_op
            .clone()
            .ok_or_else(|| Error::Session("no operation to revert".into()))?;
        let mut report = RevertReport::default();
        match op.kind {
            OpKind::Shell => {
                let effects = if op.state == OpState::Prepared {
                    self.finish_shell_op()?
                } else {
                    self.load_effects(&op.op_id)?
                };
                let info = util::git_info(self.workspace.root())?;
                for change in effects.files {
                    let path = util::join_rel(self.workspace.root(), &change.file);
                    let ok = change.restorable
                        && info.is_some()
                        && util::hash_file(&path)? == change.after_hash;
                    if ok && let Some(info) = &info {
                        restore_from_head(self.workspace.root(), info, &change.file)?;
                        report.restored.push(change.file);
                    } else {
                        report.not_restored.push(change.file);
                    }
                }
                if !effects.known {
                    report.not_restored.push(UNKNOWN.to_owned());
                }
            }
            _ => {
                let meta = self.load_meta(&op.op_id)?;
                let mut dirs = Vec::new();
                self.restore_checkpoint(&meta, &mut dirs)?;
                self.remove_empty_dirs(&dirs);
                report.restored.push(meta.file);
            }
        }
        self.discard_op(&op.op_id)?;
        Ok(report)
    }

    /// Marks the op `reverted`, then clears it and deletes its checkpoint.
    fn discard_op(&mut self, op_id: &str) -> Result<()> {
        if self
            .state
            .current_op
            .as_ref()
            .is_some_and(|op| op.state != OpState::Reverted)
        {
            self.set_op_state(OpState::Reverted)?;
            self.log_op(op_id, "reverted", serde_json::json!({}))?;
        }
        self.update(|state| state.current_op = None)?;
        let _ = std::fs::remove_dir_all(self.paths.checkpoint(op_id));
        Ok(())
    }

    /// Resolves a recovery [`RecoveryOutcome::Conflict`] by keeping the workspace as it
    /// is: the op is dropped without touching files and facts about them become stale.
    /// (To restore the checkpoint instead, call [`Session::revert`].)
    pub fn resolve_conflict_keep(&mut self) -> Result<()> {
        let op = self
            .state
            .current_op
            .clone()
            .ok_or_else(|| Error::Session("no operation in flight".into()))?;
        let files: Vec<String> = op.targets.iter().map(|t| t.file.clone()).collect();
        self.discard_op(&op.op_id)?;
        self.invalidate_facts(&files)?;
        Ok(())
    }

    pub(crate) fn load_meta(&self, op_id: &str) -> Result<CheckpointMeta> {
        persist::read_json(&self.paths.checkpoint(op_id).join("meta.json")).map_err(|err| {
            Error::Session(format!(
                "checkpoint of {op_id} is missing or unreadable: {err}"
            ))
        })
    }

    /// Writes the checkpoint's original content back (or removes the file it created);
    /// collects the directories the op created for removal once empty.
    pub(crate) fn restore_checkpoint(
        &self,
        meta: &CheckpointMeta,
        dirs: &mut Vec<String>,
    ) -> Result<()> {
        let path = util::join_rel(self.workspace.root(), &meta.file);
        if meta.original {
            let bytes = std::fs::read(self.paths.checkpoint(&meta.op_id).join("original"))?;
            persist::create_dirs(&path)?;
            persist::replace_file(&path, &bytes)?;
        } else {
            match std::fs::remove_file(&path) {
                Err(err) if err.kind() != std::io::ErrorKind::NotFound => {
                    return Err(persist::io_context("remove", &path, err));
                }
                _ => {}
            }
        }
        dirs.extend(meta.created_dirs.iter().cloned());
        Ok(())
    }

    /// Removes the given workspace-relative directories that exist and are empty,
    /// deepest first; returns the removed ones.
    pub(crate) fn remove_empty_dirs(&self, dirs: &[String]) -> Vec<String> {
        let mut dirs: Vec<&String> = dirs.iter().collect();
        dirs.sort_by_key(|dir| std::cmp::Reverse(dir.matches('/').count()));
        dirs.dedup();
        let mut removed = Vec::new();
        for dir in dirs {
            // remove_dir only removes an empty directory.
            if std::fs::remove_dir(util::join_rel(self.workspace.root(), dir)).is_ok() {
                removed.push(dir.clone());
            }
        }
        removed
    }

    /// Before a non-read-only shell command: takes the pre-run snapshot (0008 §4) into
    /// `checkpoints/<op_id>/snapshot.json` (none for a non-git workspace: effects
    /// unknown) and persists `current_op = prepared` (`idempotent = false`). The caller
    /// runs the command, then calls [`Session::finish_shell_op`].
    pub fn prepare_shell_op(&mut self, command: &str) -> Result<String> {
        self.require_no_op()?;
        let snapshot = snapshot::take(self.workspace.root())?;
        let (op_id, checkpoint) = self.next_op_id()?;
        let dir = self.paths.checkpoint(&op_id);
        std::fs::create_dir_all(&dir).map_err(|err| persist::io_context("create", &dir, err))?;
        let shell_snapshot = match &snapshot {
            Some(snapshot) => {
                persist::write_atomic(
                    &dir.join("snapshot.json"),
                    &serde_json::to_vec(snapshot)?,
                    true,
                )?;
                Some(format!("checkpoints/{op_id}/snapshot.json"))
            }
            None => None,
        };
        let op = CurrentOp {
            op_id: op_id.clone(),
            kind: OpKind::Shell,
            state: OpState::Prepared,
            idempotent: false,
            checkpoint,
            targets: Vec::new(),
            shell_snapshot,
        };
        self.try_update(|state| {
            if state.current_op.is_some() {
                return Err(Error::Session("another operation is in flight".into()));
            }
            state.current_op = Some(op);
            Ok(())
        })?;
        self.log_op(
            &op_id,
            "prepared",
            serde_json::json!({ "kind": "shell", "command": command, "snapshot": snapshot.is_some() }),
        )?;
        Ok(op_id)
    }

    /// After the shell command ran (or when recovery cannot tell): takes the post-run
    /// snapshot, diffs it against the pre-run one, records the changed files as the
    /// op's targets, persists `applied`, and marks facts about them stale. Returns the
    /// changed files so the caller can drop their read records.
    pub fn finish_shell_op(&mut self) -> Result<ShellEffects> {
        let op = self
            .state
            .current_op
            .clone()
            .filter(|op| op.kind == OpKind::Shell && op.state == OpState::Prepared)
            .ok_or_else(|| Error::Session("no prepared shell operation".into()))?;
        let dir = self.paths.checkpoint(&op.op_id);
        let effects = match &op.shell_snapshot {
            Some(_) => {
                let before: Snapshot = persist::read_json(&dir.join("snapshot.json"))?;
                let root = self.workspace.root();
                match (util::git_info(root)?, snapshot::take(root)?) {
                    (Some(info), Some(after)) => ShellEffects {
                        known: true,
                        files: snapshot::diff(root, &info, &before, &after)?,
                    },
                    _ => ShellEffects {
                        known: false,
                        files: Vec::new(),
                    },
                }
            }
            None => ShellEffects {
                known: false,
                files: Vec::new(),
            },
        };
        persist::write_atomic(
            &dir.join("effects.json"),
            &serde_json::to_vec(&effects)?,
            true,
        )?;
        let targets: Vec<Target> = effects
            .files
            .iter()
            .map(|change| Target {
                file: change.file.clone(),
                before_hash: change.before_hash.clone(),
                after_hash: change.after_hash.clone(),
            })
            .collect();
        self.try_update(|state| {
            let current = state
                .current_op
                .as_mut()
                .ok_or_else(|| Error::Session("no operation in flight".into()))?;
            current.targets = targets;
            current.state = OpState::Applied;
            Ok(())
        })?;
        self.log_op(
            &op.op_id,
            "applied",
            serde_json::json!({ "kind": "shell", "known": effects.known, "files": effects.files }),
        )?;
        let files: Vec<String> = effects.files.iter().map(|c| c.file.clone()).collect();
        self.invalidate_facts(&files)?;
        Ok(effects)
    }

    pub(crate) fn load_effects(&self, op_id: &str) -> Result<ShellEffects> {
        persist::read_json(&self.paths.checkpoint(op_id).join("effects.json"))
    }

    /// Crash recovery at startup (0004 §6). Never replays a shell command.
    ///
    /// | recorded | actual hashes | result |
    /// |---|---|---|
    /// | no `current_op`, unreferenced checkpoint dirs | — | dirs deleted ([`Recovery::orphans_removed`]) |
    /// | `prepared`/`applied` | all == `before_hash` | [`RecoveryOutcome::NotApplied`] (op `reverted`) |
    /// | `prepared`/`applied` | all == expected `after_hash` | [`RecoveryOutcome::Applied`] (re-run checks) |
    /// | `prepared`/`applied` | some match neither | [`RecoveryOutcome::Conflict`] (nothing touched) |
    /// | shell `prepared` | — | [`RecoveryOutcome::ShellUncertain`] with the snapshot diff |
    pub fn recover(&mut self) -> Result<Recovery> {
        let outcome = match self.state.current_op.clone() {
            None => RecoveryOutcome::Clean,
            Some(op) => self.recover_op(op)?,
        };
        let orphans_removed = self.remove_orphan_checkpoints()?;
        if outcome != RecoveryOutcome::Clean || !orphans_removed.is_empty() {
            let (name, detail) = match &outcome {
                RecoveryOutcome::Clean => ("clean", serde_json::Value::Null),
                RecoveryOutcome::NotApplied { op_id } => ("not_applied", op_id.clone().into()),
                RecoveryOutcome::Applied { op_id } => ("applied", op_id.clone().into()),
                RecoveryOutcome::Conflict { op_id, files } => (
                    "conflict",
                    serde_json::json!({ "op_id": op_id, "files": files }),
                ),
                RecoveryOutcome::ShellUncertain { op_id, effects } => (
                    "shell_uncertain",
                    serde_json::json!({ "op_id": op_id, "files": effects.files, "known": effects.known }),
                ),
            };
            self.log(
                EventKind::Op,
                serde_json::json!({ "recovery": name, "detail": detail, "orphans_removed": orphans_removed }),
            )?;
        }
        Ok(Recovery {
            orphans_removed,
            outcome,
        })
    }

    fn recover_op(&mut self, op: CurrentOp) -> Result<RecoveryOutcome> {
        let op_id = op.op_id.clone();
        match (op.kind, op.state) {
            (_, OpState::Reverted) => {
                self.discard_op(&op_id)?;
                return Ok(RecoveryOutcome::NotApplied { op_id });
            }
            (_, OpState::Committed) => {
                // `commit` never persists this state with `current_op` set; accept it.
                self.set_op_state(OpState::Applied)?;
                self.commit()?;
                return Ok(RecoveryOutcome::Clean);
            }
            (OpKind::Shell, OpState::Prepared) => {
                let effects = self.finish_shell_op()?;
                return Ok(RecoveryOutcome::ShellUncertain { op_id, effects });
            }
            (OpKind::Shell, _) => return Ok(RecoveryOutcome::Applied { op_id }),
            _ => {}
        }
        let mut at_before = true;
        let mut at_after = true;
        let mut conflicts = Vec::new();
        for target in &op.targets {
            let actual = util::hash_file(&util::join_rel(self.workspace.root(), &target.file))?;
            let before = actual == target.before_hash;
            let after = actual == target.after_hash;
            at_before &= before;
            at_after &= after;
            if !before && !after {
                conflicts.push(ConflictFile {
                    file: target.file.clone(),
                    expected: target.after_hash.clone(),
                    actual,
                });
            }
        }
        if at_before {
            // Directories created before the crash in step 4 go too.
            if let Ok(meta) = self.load_meta(&op_id) {
                self.remove_empty_dirs(&meta.created_dirs);
            }
            self.discard_op(&op_id)?;
            Ok(RecoveryOutcome::NotApplied { op_id })
        } else if at_after {
            if op.state != OpState::Applied {
                self.set_op_state(OpState::Applied)?;
                self.log_op(&op_id, "applied", serde_json::json!({ "recovered": true }))?;
            }
            Ok(RecoveryOutcome::Applied { op_id })
        } else {
            Ok(RecoveryOutcome::Conflict {
                op_id,
                files: conflicts,
            })
        }
    }

    /// Deletes checkpoint directories referenced neither by `current_op` nor by `changes`.
    fn remove_orphan_checkpoints(&mut self) -> Result<Vec<String>> {
        let mut removed = Vec::new();
        let Ok(entries) = std::fs::read_dir(self.paths.checkpoints()) else {
            return Ok(removed);
        };
        for entry in entries.flatten() {
            let Some(name) = entry.file_name().to_str().map(str::to_owned) else {
                continue;
            };
            let referenced = self
                .state
                .current_op
                .as_ref()
                .is_some_and(|op| op.op_id == name)
                || self.state.changes.iter().any(|c| c.op_id == name);
            if !referenced {
                let path = entry.path();
                std::fs::remove_dir_all(&path)
                    .map_err(|err| persist::io_context("remove", &path, err))?;
                removed.push(name);
            }
        }
        removed.sort();
        Ok(removed)
    }
}

/// `after_hash` (and file name in reports) of a shell command whose effects are unknown.
pub const UNKNOWN: &str = "unknown";

pub(crate) fn rel_string(rel: &Path) -> String {
    rel.components()
        .map(|part| part.as_os_str().to_string_lossy().into_owned())
        .collect::<Vec<_>>()
        .join("/")
}

/// Writes `rel`'s `HEAD` content back (atomically), or removes it when `HEAD` has none.
pub(crate) fn restore_from_head(root: &Path, info: &util::GitInfo, rel: &str) -> Result<()> {
    let path = util::join_rel(root, rel);
    match util::git_show_head(root, info, rel)? {
        Some(bytes) => {
            persist::create_dirs(&path)?;
            persist::replace_file(&path, &bytes)
        }
        None => match std::fs::remove_file(&path) {
            Err(err) if err.kind() != std::io::ErrorKind::NotFound => {
                Err(persist::io_context("remove", &path, err))
            }
            _ => Ok(()),
        },
    }
}
