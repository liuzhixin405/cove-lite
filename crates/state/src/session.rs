//! A session: one task's state, event log and checkpoints (0004 §1, §7), plus the session
//! commands as library functions (listing, resuming, dropping; undo is in
//! [`crate::undo`]).

use cl_infra::{Error, Result, Workspace, paths, persist};
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::{
    events::{EventKind, EventLog, Redactor, default_redactor},
    facts::FactCheck,
    lock::{self, LockAttempt, WorkspaceLock},
    ops::Recovery,
    records::{EventData, ObservationData},
    schema::{Outcome, Stage, StepStatus, TaskState},
    snapshot,
    store::{DataDir, SessionPaths},
    util,
};

/// An open session. All state changes go through [`Session::update`] (read-modify-write
/// of `state.json` under its lock, written atomically).
#[derive(Debug)]
pub struct Session {
    pub(crate) data: DataDir,
    pub(crate) paths: SessionPaths,
    pub(crate) workspace: Workspace,
    pub(crate) state: TaskState,
    pub(crate) events: EventLog,
}

impl Session {
    /// Starts a new task session for `workspace` and records the task baseline
    /// (0008 §4). Events are redacted with [`default_redactor`].
    pub fn create(data: &DataDir, workspace: &Workspace, request: &str) -> Result<Self> {
        Self::create_with(data, workspace, request, default_redactor())
    }

    /// [`create`](Self::create) with a caller-supplied redaction hook.
    pub fn create_with(
        data: &DataDir,
        workspace: &Workspace,
        request: &str,
        redact: Redactor,
    ) -> Result<Self> {
        let paths = data.create_session_dir()?;
        let mut state = TaskState::new(&paths::key(workspace.root()), request);
        state.baseline = snapshot::baseline(workspace.root())?;
        persist::atomic_json(&paths.state(), &state)?;
        let events = EventLog::open(paths.events(), paths.outputs(), redact)?;
        let mut session = Self {
            data: data.clone(),
            paths,
            workspace: workspace.clone(),
            state,
            events,
        };
        let baseline = session
            .state
            .baseline
            .as_ref()
            .map(|b| serde_json::json!({ "head": b.head, "dirty": b.dirty.len() }));
        session.log(
            EventKind::StateChange,
            serde_json::json!({ "created": session.paths.id, "request": request, "baseline": baseline }),
        )?;
        Ok(session)
    }

    /// Opens an existing session; its workspace is the one recorded in `state.json`.
    /// Does not lock or recover (see [`resume`]).
    pub fn open(data: &DataDir, id: &str) -> Result<Self> {
        Self::open_with(data, id, default_redactor())
    }

    /// [`open`](Self::open) with a caller-supplied redaction hook.
    pub fn open_with(data: &DataDir, id: &str, redact: Redactor) -> Result<Self> {
        let paths = data.session(id);
        let state: TaskState = persist::read_json(&paths.state())
            .map_err(|err| Error::Session(format!("session {id}: {err}")))?;
        let workspace = Workspace::open(&state.workspace)?;
        let events = EventLog::open(paths.events(), paths.outputs(), redact)?;
        Ok(Self {
            data: data.clone(),
            paths,
            workspace,
            state,
            events,
        })
    }

    pub fn id(&self) -> &str {
        &self.paths.id
    }

    /// The task state as last written.
    pub fn state(&self) -> &TaskState {
        &self.state
    }

    pub fn workspace(&self) -> &Workspace {
        &self.workspace
    }

    pub fn paths(&self) -> &SessionPaths {
        &self.paths
    }

    pub fn data_dir(&self) -> &DataDir {
        &self.data
    }

    /// Read-modify-write of `state.json` under its lock: re-reads the file, applies
    /// `change`, stamps `updated` and writes it atomically. Nothing is written when
    /// `change` fails.
    pub fn try_update<R>(&mut self, change: impl FnOnce(&mut TaskState) -> Result<R>) -> Result<R> {
        let path = self.paths.state();
        let (state, result) = persist::with_lock(&path, || -> Result<(TaskState, R)> {
            let mut state: TaskState = persist::read_json(&path)?;
            let result = change(&mut state)?;
            state.updated = util::now_utc();
            persist::atomic_json(&path, &state)?;
            Ok((state, result))
        })?;
        self.state = state;
        Ok(result)
    }

    /// [`try_update`](Self::try_update) for changes that cannot fail.
    pub fn update<R>(&mut self, change: impl FnOnce(&mut TaskState) -> R) -> Result<R> {
        self.try_update(|state| Ok(change(state)))
    }

    /// Appends an event tagged with the current stage and step; returns its `seq`.
    pub fn log(&mut self, kind: EventKind, data: Value) -> Result<u64> {
        self.events
            .append(self.state.stage.as_str(), self.state.step, kind, data)
    }

    /// Appends a typed event payload (`crate::records`).
    pub fn record<T: EventData>(&mut self, data: &T) -> Result<u64> {
        self.log(T::KIND, serde_json::to_value(data)?)
    }

    /// Logs an observation; the redacted original goes to `outputs/<seq>.txt`.
    pub fn log_observation(&mut self, data: ObservationData, original: &str) -> Result<u64> {
        self.events.observation(
            self.state.stage.as_str(),
            self.state.step,
            data,
            original,
        )
    }

    pub fn events(&self) -> &EventLog {
        &self.events
    }

    /// Moves to `stage` and logs the change.
    pub fn set_stage(&mut self, stage: Stage) -> Result<()> {
        let from = self.state.stage;
        self.update(|state| state.stage = stage)?;
        self.log(
            EventKind::StateChange,
            serde_json::json!({ "from": from.as_str(), "to": stage.as_str() }),
        )?;
        Ok(())
    }

    /// Ends the task: sets the stage (`done` or `stopped`) and the outcome.
    pub fn finish(&mut self, stage: Stage, outcome: Outcome) -> Result<()> {
        self.update(|state| state.outcome = Some(outcome))?;
        self.set_stage(stage)
    }
}

/// One row of the `sessions` listing (0004 §7).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SessionSummary {
    pub id: String,
    /// UTC; show it in local time.
    pub created: String,
    pub updated: String,
    /// The request's first 40 columns, on one line.
    pub request: String,
    pub stage: Stage,
    /// `<passed steps>/<steps>`.
    pub progress: String,
    pub outcome: Option<Outcome>,
}

/// Sessions of the workspace with comparison key `workspace_key`, newest first.
pub fn list_sessions(data: &DataDir, workspace_key: &str) -> Result<Vec<SessionSummary>> {
    let mut list = Vec::new();
    for id in data.session_ids()?.into_iter().rev() {
        let Ok(state) = persist::read_json::<TaskState>(&data.session(&id).state()) else {
            continue;
        };
        if state.workspace != workspace_key {
            continue;
        }
        let passed = state
            .plan
            .iter()
            .filter(|item| item.status == StepStatus::Passed)
            .count();
        list.push(SessionSummary {
            id,
            created: state.created,
            updated: state.updated,
            request: cl_infra::text::clip_width(&cl_infra::text::one_line(&state.request), 40),
            stage: state.stage,
            progress: format!("{passed}/{}", state.plan.len()),
            outcome: state.outcome,
        });
    }
    Ok(list)
}

/// A resumed session, locked and recovered.
#[derive(Debug)]
pub struct Resumed {
    pub session: Session,
    pub lock: WorkspaceLock,
    /// Recovery of the session that held a stale lock, when it was another session.
    pub previous_holder: Option<(String, Recovery)>,
    /// Crash recovery of this session (0004 §6); act on its outcome before continuing.
    pub recovery: Recovery,
    pub facts: FactCheck,
    /// Files this task changed that were changed again outside the session; the
    /// workspace wins and facts about them are stale.
    pub external_changes: Vec<String>,
}

/// `resume [id]` (0004 §7): the given session, or the newest one of `workspace`. Takes
/// the workspace lock (a stale lock is recovered and taken over first), runs crash
/// recovery, checks for external changes and stale facts. A `stopped` session continues
/// from `execute` with its counters kept.
pub fn resume(data: &DataDir, workspace: &Workspace, id: Option<&str>) -> Result<Resumed> {
    let key = paths::key(workspace.root());
    let id = match id {
        Some(id) => id.to_owned(),
        None => list_sessions(data, &key)?
            .into_iter()
            .next()
            .map(|summary| summary.id)
            .ok_or_else(|| Error::Session("no session for this workspace".into()))?,
    };
    let (lock, previous_holder) = match lock::acquire(data, &key, &id)? {
        LockAttempt::Acquired(lock) => (lock, None),
        LockAttempt::Busy(holder) => {
            return Err(Error::Session(format!(
                "workspace is locked by session {} (pid {})",
                holder.session, holder.pid
            )));
        }
        LockAttempt::Stale(stale) => {
            let holder = stale.holder.session.clone();
            let (lock, recovery) = stale.recover_and_take_over(data)?;
            (lock, recovery.filter(|_| holder != id).map(|r| (holder, r)))
        }
    };
    let mut session = Session::open(data, &id)?;
    if paths::key(session.workspace.root()) != key {
        return Err(Error::Session(format!(
            "session {id} belongs to another workspace"
        )));
    }
    let recovery = session.recover()?;
    let external_changes = session.external_changes()?;
    let facts = session.check_facts()?;
    if session.state.stage == Stage::Stopped {
        session.update(|state| state.outcome = None)?;
        session.set_stage(Stage::Execute)?;
    }
    session.log(
        EventKind::StateChange,
        serde_json::json!({ "resumed": true, "external_changes": external_changes }),
    )?;
    Ok(Resumed {
        session,
        lock,
        previous_holder,
        recovery,
        facts,
        external_changes,
    })
}

impl Session {
    /// Files in `changes` whose current hash is not what this task left.
    pub fn external_changes(&self) -> Result<Vec<String>> {
        let mut files: Vec<&str> = self
            .state
            .changes
            .iter()
            .map(|c| c.file.as_str())
            .filter(|f| !f.is_empty())
            .collect();
        files.sort();
        files.dedup();
        let mut changed = Vec::new();
        for file in files {
            let expected = self.state.task_hash(file).unwrap_or_default();
            if util::hash_file(&util::join_rel(self.workspace.root(), file))? != expected {
                changed.push(file.to_owned());
            }
        }
        Ok(changed)
    }
}

/// What `drop` should warn about.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DropInfo {
    /// Changes not undone: after dropping they can no longer be undone.
    pub has_undoable_changes: bool,
    /// A live process holds the workspace lock for this session; it cannot be dropped.
    pub in_use: bool,
}

/// Inspects session `id` before `drop`.
pub fn drop_info(data: &DataDir, id: &str) -> Result<DropInfo> {
    let state: TaskState = persist::read_json(&data.session(id).state())?;
    let in_use = lock::holder(data, &state.workspace)?.is_some_and(|h| h.session == id);
    Ok(DropInfo {
        has_undoable_changes: state.has_changes(),
        in_use,
    })
}

/// `drop <id>`: deletes the session directory (the caller confirms first, see
/// [`drop_info`]). Refused while the session holds a live workspace lock.
pub fn drop_session(data: &DataDir, id: &str) -> Result<()> {
    if drop_info(data, id)?.in_use {
        return Err(Error::Session(format!("session {id} is in use")));
    }
    let dir = data.session(id).dir;
    std::fs::remove_dir_all(&dir).map_err(|err| persist::io_context("remove", &dir, err))
}
