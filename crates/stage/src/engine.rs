//! The MVP stage machine (0003 §1): clarify (optional) → locate → execute ⇄ step
//! verification → overall verification → summary; any limit → stopped (changes kept).

use std::collections::{BTreeSet, HashMap, HashSet};
use std::time::Instant;

use cl_budget::{
    Budget, CallSignals, Estimator, FixedPrefix, ObservationInput, OverflowAction, StepContext,
    build_task_card, decide, render_plain,
};
use cl_infra::{Workspace, paths};
use cl_model::{
    ActionReply, ActionSet, CLARIFY_ACTIONS, CallOptions, CancellationToken, EXECUTE_ACTIONS,
    LOCATE_ACTIONS, Message, ModelError, ValidatedAction,
};
use cl_safety::permission::{Action as PermAction, Decision, Permissions};
use cl_state::{
    ActionData, CheckData, DataDir, EventKind, FactKind, Goal, GoalSize, LockAttempt, ModelCallData,
    NewFact, ObservationData, Outcome, Project, RecoveryOutcome, Session, Stage, StepStatus,
    TaskEndData, WorkspaceLock, lock,
};
use cl_tools::{
    ChangeOptions, EditArgs, ReadArgs, ReadLedger, SearchArgs, ShellBlocked, ToolContext,
    ToolLimits, ToolResult, VerifyKind, WriteArgs, content_hash, plan_edit, plan_shell,
    plan_write, shell::denied_by_user,
};
use serde_json::{Value, json};

use crate::config::{ClarifyPolicy, Limits, StageConfig, SummaryCall, needs_clarify};
use crate::loops::{LoopDetector, Repeat};
use crate::model::Model;
use crate::prompts;
use crate::report;
use crate::ui::{Confirm, Say, Ui};

/// Locate: actions without a new fact (after some content was read) before the note
/// reminder appears in the instruction (0003 §6, initial value).
const NOTE_REMINDER_AFTER: u32 = 3;
const NOTE_REMINDER: &str = "You have read code but recorded no fact for several actions. In your next action, attach notes for the key locations you just read (file, start and end lines, one sentence each); no separate note action is needed. If you already know enough, reply with done.";
const FORCED_WRAP_UP: &str = "Locating must end now. Reply with done: list the candidate files and give notes for the key locations you have read (file, start and end lines, one sentence each). Without a valid note the task stops.";

/// Why the task stopped (0003 §4, §5, §6). `code()` is logged as `stop_reason`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StopReason {
    /// Execute reached its action limit.
    ActionLimit,
    /// Locate reached its action limit without a single fact.
    LocateNoFacts,
    /// The step failed K_fix checks.
    KFix,
    /// Overall verification failed after its repair rounds.
    VerifyAllRounds,
    /// The task's model call limit.
    CallLimit,
    /// The same action a 4th time in one step.
    Loop,
    /// N actions without a new fact, a successful change or a new check result.
    NoProgress,
    /// P0 does not fit into T (0002 §4).
    TaskTooLarge,
    /// Two invalid task definitions in a row.
    ClarifyInvalid,
    /// Two truncated replies in a row.
    ResponseTruncated,
    /// The context overflowed again after the one retry.
    Overflow,
    /// A configured check command could not run.
    CheckUnrunnable,
}

impl StopReason {
    pub fn code(self) -> &'static str {
        match self {
            Self::ActionLimit => "action_limit",
            Self::LocateNoFacts => "locate_no_facts",
            Self::KFix => "k_fix",
            Self::VerifyAllRounds => "verify_all_rounds",
            Self::CallLimit => "call_limit",
            Self::Loop => "loop",
            Self::NoProgress => "no_progress",
            Self::TaskTooLarge => "task_too_large",
            Self::ClarifyInvalid => "clarify_invalid",
            Self::ResponseTruncated => "response_truncated",
            Self::Overflow => "overflow",
            Self::CheckUnrunnable => "check_unrunnable",
        }
    }

    pub fn describe(self) -> &'static str {
        match self {
            Self::ActionLimit => "the step reached its action limit",
            Self::LocateNoFacts => "locating reached its action limit without recording a fact",
            Self::KFix => "the step's checks failed K_fix times",
            Self::VerifyAllRounds => "overall verification still failed after 2 repair rounds",
            Self::CallLimit => "the task reached its model call limit",
            Self::Loop => "the same action was repeated a 4th time",
            Self::NoProgress => "no new fact, change or check result for too many actions",
            Self::TaskTooLarge => {
                "the mandatory context does not fit the budget; split the task into smaller ones"
            }
            Self::ClarifyInvalid => "the task definition was invalid twice in a row",
            Self::ResponseTruncated => "the model's reply was cut off twice in a row",
            Self::Overflow => "the context overflowed again after a retry",
            Self::CheckUnrunnable => "a configured check command could not run",
        }
    }
}

/// Why `run` did not reach an outcome.
#[derive(Debug)]
pub enum StageError {
    /// Ctrl-C: the current call was cancelled; the state stays resumable.
    Interrupted,
    Fatal(String),
}

impl std::fmt::Display for StageError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Interrupted => f.write_str("interrupted"),
            Self::Fatal(msg) => f.write_str(msg),
        }
    }
}

impl std::error::Error for StageError {}

impl From<cl_infra::Error> for StageError {
    fn from(err: cl_infra::Error) -> Self {
        match err {
            cl_infra::Error::Cancelled => Self::Interrupted,
            other => Self::Fatal(other.to_string()),
        }
    }
}

pub type StageResult<T> = Result<T, StageError>;

enum Flow {
    Next(Stage),
    Stop(StopReason, String),
}

enum Reply {
    Action(Box<ActionReply>),
    Invalid {
        feedback: String,
        code: &'static str,
        raw: Value,
    },
    Stop(StopReason, String),
}

enum Verdict {
    Passed,
    NoCheck,
    Failed,
    Stop(StopReason, String),
}

/// Counters that survive a resume (derived from the event log, 0003 §1 "计数器保留").
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Counts {
    pub locate: u32,
    pub execute: u32,
    pub verify_all_failures: u32,
}

impl Counts {
    fn from_session(session: &Session) -> Self {
        let mut counts = Self::default();
        for event in session.events().read_all().unwrap_or_default() {
            match event.kind {
                EventKind::Action if event.stage == "locate" => counts.locate += 1,
                EventKind::Action if event.stage == "execute" => counts.execute += 1,
                EventKind::Check
                    if event.data["scope"] == "overall" && event.data["passed"] == false =>
                {
                    counts.verify_all_failures += 1
                }
                _ => {}
            }
        }
        counts
    }
}

/// One task run by the stage machine.
pub struct Agent<M: Model, U: Ui> {
    session: Session,
    _lock: WorkspaceLock,
    ws: Workspace,
    model: M,
    ui: U,
    cfg: StageConfig,
    cancel: CancellationToken,
    budget: Budget,
    estimator: Estimator,
    permissions: Permissions,
    ledger: ReadLedger,
    limits: Limits,
    counts: Counts,
    loops: LoopDetector,
    /// Bumped by every workspace mutation (search repeat freshness).
    epoch: u64,
    /// Bumped by every new fact, applied change and check result (no-progress rule).
    progress: u64,
    since_progress: u32,
    /// Lines for the next instruction (segment 6).
    feedback: Vec<String>,
    /// Feedback carried into the next execute context (segment 5).
    carry: Vec<String>,
    demand_change: bool,
    mask_reminded: Vec<u32>,
    obs_descs: Vec<(u32, String)>,
    /// Errors of the last failed check, injected as target regions on re-entry.
    last_errors: Vec<cl_tools::ExtractedError>,
    /// Normalized errors of the previous failed step check (K_fix convergence, 0003 §3.5).
    last_failure: Option<BTreeSet<String>>,
    truncations: u32,
    /// After a missing-parameter rejection: the action whose required parameters the
    /// next call's schema enforces.
    repair: Option<String>,
    /// File and line range of the latest successful `read` (note location fallback).
    last_read: Option<(String, u64, u64)>,
    /// The latest read range per file key (note start inference, 0003 §3.2).
    file_reads: HashMap<String, (u64, u64)>,
    /// Facts recorded by the current action: (file, start, end, text, id), for the
    /// `note` / `notes` duplicate check (0003 §3.2).
    action_facts: Vec<(String, u32, u32, String, String)>,
    /// Stage-local progress tracking (0003 §6, D4).
    track: StageTrack,
    /// The next call may only be `done` with notes (locate forced wrap-up).
    force_done: bool,
}

/// What this stage has seen, for "first read" / "new search result" progress and the
/// locate note reminder (0003 §6).
#[derive(Clone, Debug, Default)]
struct StageTrack {
    /// Lines returned by `read`, per file key, under the file hash they were read with.
    lines: HashMap<String, (String, BTreeSet<usize>)>,
    /// Files returned by `search` or `read`.
    files: HashSet<String>,
    /// Some `read` returned content.
    read_any: bool,
    /// Consecutive actions without a new fact.
    since_fact: u32,
    /// The latest `read`: file key, last line shown, and how many reads of that file in a
    /// row each started just below the previous one (0003 §6 sequential reads).
    chain: Option<(String, usize, u32)>,
}

/// A read is "just below" the previous one when it starts within this many lines after
/// the previous end (0003 §6).
const SEQUENTIAL_GAP: usize = 10;
/// The sequential read that gets the file outline first.
const SEQUENTIAL_READS: u32 = 3;

impl StageTrack {
    /// Records the lines a `read` returned; true when at least half were new in this stage
    /// (under the same file hash).
    fn read(&mut self, file: &str, hash: &str, shown: &[usize]) -> bool {
        let key = cl_tools::ledger::file_key(file);
        self.files.insert(key.clone());
        if shown.is_empty() {
            return false;
        }
        self.read_any = true;
        let entry = self.lines.entry(key).or_default();
        if entry.0 != hash {
            *entry = (hash.to_owned(), BTreeSet::new());
        }
        let new = shown.iter().filter(|n| entry.1.insert(**n)).count();
        new * 2 >= shown.len()
    }

    /// Records the files a `search` hit; true when one of them is new in this stage.
    fn search(&mut self, files: &[String]) -> bool {
        let mut fresh = false;
        for file in files {
            fresh |= self.files.insert(cl_tools::ledger::file_key(file));
        }
        fresh
    }

    /// Whether `rel` has lines this stage has not read (under its current hash) beyond
    /// the `count` lines from `start` about to be read.
    fn unread_beyond(&self, ws: &Workspace, rel: &str, start: usize, count: usize) -> bool {
        let Some(bytes) = ws.resolve(rel).ok().and_then(|r| std::fs::read(r.abs()).ok()) else {
            return false;
        };
        let hash = content_hash(&bytes);
        let total = String::from_utf8_lossy(&bytes).lines().count();
        let seen = self
            .lines
            .get(&cl_tools::ledger::file_key(rel))
            .filter(|(h, _)| *h == hash)
            .map(|(_, lines)| lines);
        let upcoming = start..start.saturating_add(count);
        (1..=total).any(|n| !upcoming.contains(&n) && seen.is_none_or(|s| !s.contains(&n)))
    }
}

/// Line numbers shown by a `read` observation (`<n>: <text>` lines).
fn shown_lines(observation: &str) -> Vec<usize> {
    observation
        .lines()
        .skip(1)
        .filter_map(|line| line.split_once(": ").and_then(|(n, _)| n.parse().ok()))
        .collect()
}

/// Paths listed by a `search` observation: group headers `path (n)` or, with
/// `files_only`, bare paths; kept only when they name an existing workspace file.
fn search_files(ws: &Workspace, observation: &str) -> Vec<String> {
    observation
        .lines()
        .filter(|line| !line.starts_with(char::is_whitespace))
        .filter_map(|line| {
            let path = match line.rsplit_once(" (") {
                Some((path, count))
                    if count.ends_with(')')
                        && count[..count.len() - 1].chars().all(|c| c.is_ascii_digit()) =>
                {
                    path
                }
                _ => line,
            };
            let resolved = ws.resolve(path.trim()).ok()?;
            resolved.abs().is_file().then(|| resolved.rel().to_owned())
        })
        .collect()
}

fn to_model_messages(messages: &[cl_budget::Message]) -> Vec<Message> {
    messages
        .iter()
        .map(|m| match m.role {
            cl_budget::Role::System => Message::system(m.content.clone()),
            cl_budget::Role::User => Message::user(m.content.clone()),
            cl_budget::Role::Assistant => Message::assistant(m.content.clone()),
        })
        .collect()
}

/// The action as it goes back into segment 5: the normalized object without `reason`
/// (0003 §2: the reason is only logged).
fn action_text(action: &ValidatedAction) -> String {
    let mut value = action.to_value();
    if let Some(map) = value.as_object_mut() {
        map.remove("reason");
    }
    value.to_string()
}

fn clip(text: &str, max: usize) -> String {
    cl_infra::text::clip_chars(&cl_infra::text::one_line(text), max)
}

/// A one-line description, also used in mask lines.
pub fn describe_action(action: &ValidatedAction) -> String {
    let s = |name: &str| action.str(name).unwrap_or("").to_owned();
    let n = |name: &str| action.params.get(name).and_then(Value::as_u64);
    match action.action.as_str() {
        "read" => {
            let start = n("start").unwrap_or(1);
            match n("lines") {
                Some(lines) => format!("read {}:{}-{}", s("path"), start, start + lines.max(1) - 1),
                None => format!("read {}:{start}-", s("path")),
            }
        }
        "search" => {
            let mut d = format!("search {:?}", clip(&s("pattern"), 60));
            if let Some(p) = action.str("path") {
                d.push_str(&format!(" in {p}"));
            }
            if let Some(g) = action.str("glob") {
                d.push_str(&format!(" glob {g}"));
            }
            d
        }
        "edit" | "write" => {
            let mut d = format!("{} {}", action.action, s("path"));
            if let Some(v) = action.str("verify") {
                d.push_str(&format!(" verify={v}"));
            }
            if action.params.get("finish").and_then(Value::as_bool) == Some(true) {
                d.push_str(" finish");
            }
            d
        }
        "shell" => format!("shell {}", clip(&s("command"), 80)),
        "note" => format!("note {}", clip(&s("text"), 60)),
        "done" => format!(
            "done {}",
            action
                .params
                .get("files")
                .map(Value::to_string)
                .unwrap_or_default()
        ),
        "step_done" => match action.str("check") {
            Some(c) => format!("step_done check={c}"),
            None => "step_done".to_owned(),
        },
        "define" => format!("define {}", clip(&s("goal"), 80)),
        other => other.to_owned(),
    }
}

enum Planned {
    Edit(Box<cl_tools::EditPlan>),
    Write(Box<cl_tools::WritePlan>),
}

impl<M: Model, U: Ui> Agent<M, U> {
    /// Starts a new task: creates the session (with its baseline), takes the workspace
    /// lock and stores the project's check commands.
    #[allow(clippy::too_many_arguments)]
    pub fn start(
        data: &DataDir,
        workspace: &Workspace,
        request: &str,
        project: Project,
        model: M,
        mut ui: U,
        cfg: StageConfig,
        cancel: CancellationToken,
    ) -> StageResult<Self> {
        let mut session = Session::create(data, workspace, request)?;
        let key = paths::key(workspace.root());
        let lock = match lock::acquire(data, &key, session.id())? {
            LockAttempt::Acquired(lock) => lock,
            LockAttempt::Busy(holder) => {
                let id = session.id().to_owned();
                drop(session);
                let _ = cl_state::drop_session(data, &id);
                return Err(StageError::Fatal(format!(
                    "workspace is in use by session {} (pid {})",
                    holder.session, holder.pid
                )));
            }
            LockAttempt::Stale(stale) => {
                let previous = stale.holder.session.clone();
                let (lock, recovery) = stale.recover_and_take_over(data)?;
                if let Some(recovery) = recovery
                    && recovery.outcome != RecoveryOutcome::Clean
                {
                    ui.say(
                        Say::Warn,
                        &format!(
                            "took over a stale lock of session {previous}; its recovery: {:?}",
                            recovery.outcome
                        ),
                    );
                }
                lock
            }
        };
        session.update(|state| state.project = project)?;
        let counts = Counts::default();
        let budget = Budget::new(cfg.window, &cfg.budget_params);
        let limits = Limits::for_tier(budget.tier);
        Ok(Self::assemble(
            session, lock, model, ui, cfg, cancel, counts, limits,
        ))
    }

    /// `resume [id]` (0004 §7): locks, recovers, re-checks facts and continues from the
    /// current stage; a stopped task continues from execute with its counters kept (the
    /// limit that stopped it is extended by one allotment). `note` is the user's added
    /// information: a `user` fact and the next instruction.
    #[allow(clippy::too_many_arguments)]
    pub fn resume(
        data: &DataDir,
        workspace: &Workspace,
        id: Option<&str>,
        note: Option<&str>,
        project: Option<Project>,
        model: M,
        mut ui: U,
        cfg: StageConfig,
        cancel: CancellationToken,
    ) -> StageResult<Self> {
        let id = match id {
            Some(id) => id.to_owned(),
            None => cl_state::list_sessions(data, &paths::key(workspace.root()))?
                .into_iter()
                .next()
                .map(|s| s.id)
                .ok_or_else(|| StageError::Fatal("no session for this workspace".into()))?,
        };
        let was_stopped = Session::open(data, &id)?.state().stage == Stage::Stopped;
        let resumed = cl_state::resume(data, workspace, Some(&id))?;
        let mut session = resumed.session;
        if let Some((holder, recovery)) = &resumed.previous_holder {
            ui.say(
                Say::Warn,
                &format!(
                    "recovered session {holder} that held a stale lock: {:?}",
                    recovery.outcome
                ),
            );
        }
        let mut feedback = Vec::new();
        match resumed.recovery.outcome {
            RecoveryOutcome::Clean => {}
            RecoveryOutcome::NotApplied { op_id } => {
                ui.say(Say::Info, &format!("recovery: {op_id} had not taken effect; discarded"));
                feedback.push(format!(
                    "The change {op_id} was interrupted before it took effect and was discarded."
                ));
            }
            RecoveryOutcome::Applied { op_id } => {
                session.commit()?;
                ui.say(Say::Info, &format!("recovery: {op_id} had been applied; kept"));
                feedback.push(format!(
                    "The change {op_id} was applied before an interruption; its check did not run. Verify it."
                ));
            }
            RecoveryOutcome::Conflict { op_id, files } => {
                let list = files
                    .iter()
                    .map(|f| f.file.as_str())
                    .collect::<Vec<_>>()
                    .join(", ");
                if !cfg.interactive {
                    return Err(StageError::Fatal(format!(
                        "recovery conflict on {op_id}: {list} changed outside the task; \
                         resolve it interactively or with `undo`"
                    )));
                }
                match ui.confirm(&format!(
                    "{list} changed outside the task while {op_id} was in flight. Keep the \
                     workspace as it is (y) or restore the checkpoint (n)?"
                )) {
                    Confirm::No => {
                        session.revert()?;
                    }
                    _ => session.resolve_conflict_keep()?,
                }
            }
            RecoveryOutcome::ShellUncertain { op_id, effects } => {
                let files: Vec<String> = effects.files.iter().map(|c| c.file.clone()).collect();
                let keep = !cfg.interactive
                    || ui.confirm(&format!(
                        "A shell command ({op_id}) was interrupted; it changed: {}. Keep (y) or undo these files (n)?",
                        files.join(", ")
                    )) != Confirm::No;
                if keep {
                    session.commit()?;
                } else {
                    session.revert()?;
                }
                feedback.push(format!(
                    "A shell command was interrupted; files it changed: {}.",
                    if files.is_empty() { "none".to_owned() } else { files.join(", ") }
                ));
            }
        }
        if !resumed.external_changes.is_empty() {
            ui.say(
                Say::Warn,
                &format!(
                    "changed outside the task (the workspace wins): {}",
                    resumed.external_changes.join(", ")
                ),
            );
            session.invalidate_facts(&resumed.external_changes)?;
        }
        if let Some(project) = project {
            session.update(|state| state.project = project)?;
        }
        if let Some(note) = note.map(str::trim).filter(|n| !n.is_empty()) {
            let text = cl_infra::text::clip_chars(note, cl_state::FACT_MAX_CHARS);
            let id = session
                .add_fact(NewFact {
                    kind: FactKind::User,
                    text: text.clone(),
                    loc: None,
                    snippet: None,
                    symbol: None,
                })
                .map_err(|e| StageError::Fatal(e.to_string()))?;
            session.log(EventKind::User, json!({ "note": text, "fact": id }))?;
            feedback.push(format!("The user added ({id}): {text}"));
        }
        let counts = Counts::from_session(&session);
        let budget = Budget::new(cfg.window, &cfg.budget_params);
        let mut limits = Limits::for_tier(budget.tier);
        if was_stopped {
            let base = limits;
            let extend = |count: u32, limit: &mut u32, step: u32| {
                if count >= *limit {
                    *limit = count + step;
                }
            };
            extend(counts.locate, &mut limits.locate_actions, base.locate_actions);
            extend(counts.execute, &mut limits.execute_actions, base.execute_actions);
            extend(
                counts.verify_all_failures,
                &mut limits.verify_all_rounds,
                base.verify_all_rounds,
            );
            let attempts = session.state().current_step().map_or(0, |s| s.attempts);
            extend(attempts, &mut limits.k_fix, base.k_fix);
            let calls = session.state().counters.model_calls as u32;
            extend(calls, &mut limits.total_calls, base.total_calls);
        }
        let mut agent = Self::assemble(session, resumed.lock, model, ui, cfg, cancel, counts, limits);
        agent.carry = feedback;
        let state = agent.session.state();
        agent.ui.say(
            Say::Stage,
            &format!(
                "resumed session {} at stage {} (actions: locate {}, execute {}; model calls {})",
                agent.session.id(),
                state.stage.as_str(),
                counts.locate,
                counts.execute,
                state.counters.model_calls
            ),
        );
        Ok(agent)
    }

    #[allow(clippy::too_many_arguments)]
    fn assemble(
        session: Session,
        lock: WorkspaceLock,
        model: M,
        ui: U,
        cfg: StageConfig,
        cancel: CancellationToken,
        counts: Counts,
        limits: Limits,
    ) -> Self {
        let budget = Budget::new(cfg.window, &cfg.budget_params);
        let project = &session.state().project;
        let checks: Vec<Vec<String>> = [&project.check_build, &project.check_test]
            .into_iter()
            .flatten()
            .filter(|argv| !argv.is_empty())
            .cloned()
            .collect();
        let permissions = Permissions::new(cfg.mode, cfg.interactive).with_checks(checks);
        let ws = session.workspace().clone();
        Self {
            session,
            _lock: lock,
            ws,
            model,
            ui,
            cfg,
            cancel,
            budget,
            estimator: Estimator::new(),
            permissions,
            ledger: ReadLedger::new(),
            limits,
            counts,
            loops: LoopDetector::default(),
            epoch: 0,
            progress: 0,
            since_progress: 0,
            feedback: Vec::new(),
            carry: Vec::new(),
            demand_change: false,
            mask_reminded: Vec::new(),
            obs_descs: Vec::new(),
            last_errors: Vec::new(),
            last_failure: None,
            truncations: 0,
            repair: None,
            last_read: None,
            file_reads: HashMap::new(),
            action_facts: Vec::new(),
            track: StageTrack::default(),
            force_done: false,
        }
    }

    pub fn session(&self) -> &Session {
        &self.session
    }

    pub fn ui(&self) -> &U {
        &self.ui
    }

    pub fn ui_mut(&mut self) -> &mut U {
        &mut self.ui
    }

    pub fn model(&self) -> &M {
        &self.model
    }

    pub fn limits(&self) -> Limits {
        self.limits
    }

    pub fn budget(&self) -> &Budget {
        &self.budget
    }

    /// Runs the stage machine until the task is done or stopped.
    pub async fn run(&mut self) -> StageResult<Outcome> {
        loop {
            let stage = self.session.state().stage;
            let flow = match stage {
                Stage::Done | Stage::Stopped => {
                    return Ok(self.session.state().outcome.unwrap_or(Outcome::Stopped));
                }
                Stage::Clarify => self.clarify().await?,
                Stage::Locate => self.locate().await?,
                Stage::Plan | Stage::Execute | Stage::VerifyStep => self.execute().await?,
                Stage::VerifyAll => self.verify_all().await?,
                Stage::Summarize => {
                    self.summarize().await?;
                    continue;
                }
            };
            match flow {
                Flow::Next(next) => self.transition(next)?,
                Flow::Stop(reason, detail) => self.stop(reason, &detail)?,
            }
        }
    }

    fn transition(&mut self, next: Stage) -> StageResult<()> {
        if self.session.state().stage != next {
            self.session.set_stage(next)?;
        }
        self.ui.say(Say::Stage, &format!("== {}", next.as_str()));
        Ok(())
    }

    fn set_step_status(&mut self, status: StepStatus) -> StageResult<()> {
        self.session.update(|state| {
            let step = state.step;
            if let Some(item) = state.plan.iter_mut().find(|p| p.id == step) {
                item.status = status;
            }
        })?;
        Ok(())
    }

    fn tool_limits(&self) -> ToolLimits {
        ToolLimits::from_budget(&self.budget)
    }

    fn set_window(&mut self, window: usize) {
        self.cfg.window = window;
        self.budget = Budget::new(window, &self.cfg.budget_params);
    }

    // ---------------------------------------------------------------- context

    fn new_context(&mut self, actions: &ActionSet, prompt: &str) -> StageResult<StepContext> {
        self.session.check_facts()?;
        let input = self.session.task_card_input();
        let est = self.estimator;
        let card = build_task_card(&input, self.budget.task_card_cap(), &|s| est.estimate(s));
        let fixed = FixedPrefix {
            common: prompts::common(&self.session.state().project),
            stage_prompt: prompt.to_owned(),
            schema: prompts::schema_text(actions),
        };
        self.loops.reset();
        self.since_progress = 0;
        self.track = StageTrack::default();
        self.force_done = false;
        self.mask_reminded.clear();
        self.obs_descs.clear();
        self.demand_change = false;
        Ok(StepContext::new(fixed, card.text))
    }

    fn repo_map(&self) -> Option<(String, String)> {
        let mut map = cl_tools::RepoMap::new();
        map.refresh(self.ws.root());
        if map.is_empty() {
            return None;
        }
        let est = self.estimator;
        let cost = |s: &str| est.estimate(s);
        let full = map.render(self.budget.repo_map_budget(), &cost);
        let short = map.render(self.budget.repo_map_budget() / 3, &cost);
        (!full.trim().is_empty()).then(|| {
            (
                format!("Repository map (main definitions per file):\n{full}"),
                format!("Repository map (shortened):\n{short}"),
            )
        })
    }

    /// Instruction (segment 6): pending feedback, loop/mask reminders, actions left.
    /// Masks the batch announced on the previous call (facts are persisted by then).
    fn prepare_instruction(&mut self, ctx: &mut StepContext, left: u32) {
        let (keep, batch) = (self.budget.params.mask_keep, self.budget.params.mask_batch);
        let candidates = ctx.mask_candidates(keep, batch);
        if !candidates.is_empty() && candidates == self.mask_reminded {
            let _ = ctx.mask_batch(keep, batch, true);
            self.mask_reminded.clear();
        }
        let mut lines = std::mem::take(&mut self.feedback);
        let candidates = ctx.mask_candidates(keep, batch);
        if !candidates.is_empty() && candidates != self.mask_reminded {
            lines.push(format!(
                "The results of actions {} will be hidden after this turn; put what you still need into notes now.",
                candidates
                    .iter()
                    .map(|n| format!("#{n}"))
                    .collect::<Vec<_>>()
                    .join(", ")
            ));
            self.mask_reminded = candidates;
        }
        if std::mem::take(&mut self.demand_change) {
            lines.push(
                "You repeated the same action three times. Choose a different action, or finish with done / step_done."
                    .to_owned(),
            );
        }
        lines.push(format!("Give the next action ({left} left in this stage)."));
        ctx.set_instruction(lines.join("\n"));
    }

    // ---------------------------------------------------------------- model calls

    async fn ask(
        &mut self,
        ctx: &mut StepContext,
        actions: &ActionSet,
        thinking: Option<bool>,
    ) -> StageResult<Reply> {
        if self.session.state().counters.model_calls >= u64::from(self.limits.total_calls) {
            return Ok(Reply::Stop(
                StopReason::CallLimit,
                format!("{} model calls", self.limits.total_calls),
            ));
        }
        let mut budget = self.budget;
        let mut retried = false;
        let mut shrunk = false;
        loop {
            let est = self.estimator;
            let assembly = match ctx.assemble(&budget, &|s| est.estimate(s)) {
                Ok(assembly) => assembly,
                Err(too_large) => {
                    return Ok(Reply::Stop(StopReason::TaskTooLarge, too_large.to_string()));
                }
            };
            let messages = to_model_messages(&assembly.messages);
            let exact = self.model.count(&messages, thinking, &self.cancel).await;
            if self.cancel.is_cancelled() {
                return Err(StageError::Interrupted);
            }
            if let Some(count) = exact {
                self.estimator
                    .observe(count, 0, &render_plain(&assembly.messages));
                if count > budget.target && !shrunk {
                    shrunk = true;
                    budget = budget.scaled_target(budget.target as f64 / count as f64 * 0.95);
                    continue;
                }
            }
            let local = exact.unwrap_or(assembly.estimated_tokens);
            let mut opts = CallOptions::new(budget.reply_reserve as u32, self.cfg.output_mode);
            opts.temperature = self.cfg.temperature;
            opts.thinking = thinking;
            opts.id_slot = self.cfg.id_slot;
            opts.estimated_input_tokens = Some(local);
            opts.estimated_exact = exact.is_some();
            if let Some(seed) = self.cfg.seed {
                opts.extra.insert("seed".into(), json!(seed));
            }
            opts.schema_mode = Some(self.cfg.schema_mode);
            opts.require_action = self.repair.take();
            if self.force_done {
                opts.require_action = Some("done".into());
                opts.require_notes = true;
            }
            self.ui.say(
                Say::Info,
                &format!(
                    "  ... calling the model ({} input tokens{})",
                    local,
                    if exact.is_some() { "" } else { ", estimated" }
                ),
            );
            let started = Instant::now();
            let result = self
                .model
                .call(&messages, actions, &opts, &self.cancel)
                .await;
            self.record_call(actions, &result, &opts, &budget, started, retried)?;
            let error = match result {
                Ok(reply) => {
                    let signals = CallSignals {
                        http_status: Some(200),
                        reported_prompt_tokens: reply
                            .usage
                            .reported_input_tokens
                            .map(|n| n as usize),
                        local_count: local,
                        local_exact: exact.is_some(),
                        finish_reason: reply.finish_reason.clone(),
                        is_retry: retried,
                        ..CallSignals::default()
                    };
                    match decide(&signals, &budget) {
                        OverflowAction::SilentTruncation { new_window } => {
                            self.ui.say(
                                Say::Warn,
                                &format!(
                                    "the server truncated the input; its window looks like ~{new_window} tokens"
                                ),
                            );
                            self.set_window(new_window);
                            budget = self.budget;
                            retried = true;
                            continue;
                        }
                        OverflowAction::Fail { reason } => {
                            return Ok(Reply::Stop(StopReason::Overflow, reason));
                        }
                        OverflowAction::WarnOnly { reported, local } => {
                            self.session.log(
                                EventKind::StateChange,
                                json!({ "warning": "count_mismatch", "reported": reported, "local": local }),
                            )?;
                        }
                        _ => {}
                    }
                    self.truncations = 0;
                    return Ok(Reply::Action(Box::new(reply)));
                }
                Err(error) => error,
            };
            match error {
                ModelError::Cancelled => return Err(StageError::Interrupted),
                ModelError::Overflow { status, window, body } => {
                    let signals = CallSignals {
                        http_status: Some(status),
                        error_text: body,
                        known_overflow_pattern: true,
                        parsed_window: window,
                        is_retry: retried,
                        ..CallSignals::default()
                    };
                    match decide(&signals, &budget) {
                        OverflowAction::Overflow { new_window } => {
                            self.ui.say(
                                Say::Warn,
                                &format!("context overflow; the server window is {new_window}"),
                            );
                            self.set_window(new_window);
                            budget = self.budget;
                        }
                        OverflowAction::SuspectedOverflow { retry_target } => {
                            budget = budget
                                .scaled_target(retry_target as f64 / budget.target.max(1) as f64);
                        }
                        OverflowAction::Fail { reason } => {
                            return Ok(Reply::Stop(StopReason::Overflow, reason));
                        }
                        _ => {}
                    }
                    retried = true;
                }
                ModelError::SuspectedOverflow { status, body } => {
                    let signals = CallSignals {
                        http_status: Some(status),
                        error_text: body,
                        is_retry: retried,
                        ..CallSignals::default()
                    };
                    match decide(&signals, &budget) {
                        OverflowAction::SuspectedOverflow { retry_target } => {
                            budget = budget
                                .scaled_target(retry_target as f64 / budget.target.max(1) as f64);
                            retried = true;
                        }
                        OverflowAction::Fail { reason } => {
                            return Ok(Reply::Stop(StopReason::Overflow, reason));
                        }
                        _ => retried = true,
                    }
                }
                ModelError::ResponseTruncated { raw, .. } => {
                    self.truncations += 1;
                    let signals = CallSignals {
                        http_status: Some(200),
                        finish_reason: Some("length".into()),
                        consecutive_length_truncations: self.truncations,
                        ..CallSignals::default()
                    };
                    if let OverflowAction::Fail { reason } = decide(&signals, &budget) {
                        return Ok(Reply::Stop(StopReason::ResponseTruncated, reason));
                    }
                    return Ok(Reply::Invalid {
                        feedback: "Your last reply was cut off (too long). Give a smaller action: \
                                   split a large edit into smaller ones, or write a skeleton first."
                            .into(),
                        code: "response_truncated",
                        raw: Value::String(cl_infra::text::clip_chars(&raw, 300)),
                    });
                }
                ModelError::Unparseable { reason, raw, .. } => {
                    self.truncations = 0;
                    return Ok(Reply::Invalid {
                        feedback: format!(
                            "Your last reply was not a JSON action ({reason}). Reply with exactly one JSON object."
                        ),
                        code: "parse_error",
                        raw: Value::String(cl_infra::text::clip_chars(&raw, 300)),
                    });
                }
                ModelError::InvalidAction { action, errors, .. } => {
                    self.truncations = 0;
                    let detail = errors
                        .iter()
                        .map(|e| e.message.as_str())
                        .collect::<Vec<_>>()
                        .join("; ");
                    // The flat schema lets the model skip a required parameter (probe §6:
                    // only oneOf forces them); constrain the retry to this action with
                    // its required parameters.
                    if errors.iter().any(|e| e.code == "missing_param" || e.code == "empty_param")
                        && let Some(name) = action.get("action").and_then(Value::as_str)
                    {
                        self.repair = Some(name.to_owned());
                    }
                    return Ok(Reply::Invalid {
                        feedback: format!(
                            "Your last action was rejected and not run: {detail}. Fix it and reply again."
                        ),
                        code: "invalid_action",
                        raw: action,
                    });
                }
                other => {
                    return Err(StageError::Fatal(format!("model call failed: {other}")));
                }
            }
        }
    }

    fn record_call(
        &mut self,
        actions: &ActionSet,
        result: &Result<ActionReply, ModelError>,
        opts: &CallOptions,
        budget: &Budget,
        started: Instant,
        retried: bool,
    ) -> StageResult<()> {
        let usage = match result {
            Ok(reply) => Some(&reply.usage),
            Err(err) => err.usage(),
        };
        let error = result.as_ref().err().map(|err| match err {
            ModelError::Overflow { .. } => "overflow",
            ModelError::SuspectedOverflow { .. } => "suspected_overflow",
            ModelError::ResponseTruncated { .. } => "response_truncated",
            ModelError::Unparseable { .. } => "unparseable",
            ModelError::InvalidAction { .. } => "invalid_action",
            ModelError::Network(_) => "network",
            ModelError::Timeout(_) => "timeout",
            ModelError::Protocol(_) => "protocol",
            ModelError::Cancelled => "cancelled",
            ModelError::Http { .. } => "http",
        });
        let timings = usage.and_then(|u| u.timings.clone()).unwrap_or_default();
        let data = ModelCallData {
            actions: actions.name.to_owned(),
            schema: (self.cfg.output_mode == cl_model::OutputMode::Schema)
                .then(|| opts.schema_mode.unwrap_or_default().as_str().to_owned()),
            require_action: opts.require_action.clone(),
            input_tokens_est: opts.estimated_input_tokens.map(|n| n as u64),
            estimated_exact: opts.estimated_exact,
            input_tokens: usage.and_then(|u| u.reported_input_tokens),
            output_tokens: usage.and_then(|u| u.output_tokens),
            cache_n: timings.cache_n,
            prompt_n: timings.prompt_n,
            cached_tokens: usage.and_then(|u| u.cached_tokens),
            prompt_per_second: timings.prompt_per_second,
            predicted_per_second: timings.predicted_per_second,
            finish_reason: usage.and_then(|u| u.finish_reason.clone()),
            duration_ms: usage.map_or(started.elapsed().as_millis() as u64, |u| u.duration_ms),
            first_token_ms: usage.and_then(|u| u.first_token_ms),
            reasoning_chars: usage.map(|u| u.reasoning.chars as u64),
            attempts: usage.map(|u| u.attempts),
            thinking: opts.thinking,
            max_tokens: opts.max_tokens,
            window: budget.window as u64,
            target: budget.target as u64,
            retry: retried,
            error: error.map(str::to_owned),
        };
        let input = usage
            .and_then(|u| u.reported_input_tokens)
            .or(opts.estimated_input_tokens.map(|n| n as u64))
            .unwrap_or(0);
        let output = usage.and_then(|u| u.output_tokens).unwrap_or(0);
        if !matches!(result, Err(ModelError::Cancelled)) || usage.is_some() {
            self.session.update(|state| {
                state.counters.model_calls += 1;
                state.counters.input_tokens += input;
                state.counters.output_tokens += output;
            })?;
        }
        self.session.record(&data)?;
        if let Some(u) = usage {
            self.ui.say(
                Say::Info,
                &format!(
                    "  ... model: {} in ({} cached), {} out, {:.1}s",
                    u.reported_input_tokens.unwrap_or(0),
                    timings.cache_n.unwrap_or(0),
                    u.output_tokens.unwrap_or(0),
                    u.duration_ms as f64 / 1000.0
                ),
            );
        }
        Ok(())
    }

    fn log_invalid(&mut self, no: u32, code: &str, raw: &Value, feedback: &str) -> StageResult<()> {
        self.session.record(&ActionData {
            action_no: no,
            valid: false,
            error_code: Some(code.to_owned()),
            raw: Some(raw.clone()),
            feedback: Some(feedback.to_owned()),
            ..ActionData::default()
        })?;
        self.ui.say(Say::Warn, &format!("  #{no} invalid reply: {}", clip(feedback, 160)));
        Ok(())
    }

    fn log_action(&mut self, no: u32, action: &ValidatedAction) -> StageResult<()> {
        self.session.record(&ActionData {
            action_no: no,
            valid: true,
            action: Some(action.to_value()),
            ignored_fields: action.ignored_fields.clone(),
            notes_dropped: action.note_errors.len(),
            ..ActionData::default()
        })?;
        let stage = self.session.state().stage.as_str();
        self.ui.say(
            Say::Action,
            &format!("[{stage} #{no}] {}", describe_action(action)),
        );
        Ok(())
    }

    // ---------------------------------------------------------------- observations

    fn observe(
        &mut self,
        ctx: &mut StepContext,
        no: u32,
        desc: &str,
        tool: &str,
        result: &ToolResult,
        extra: Value,
    ) -> StageResult<()> {
        let mut data = ObservationData {
            tool: tool.to_owned(),
            action_no: Some(no),
            desc: desc.to_owned(),
            executed: result.executed,
            mutated: result.workspace_mutated,
            truncated: result.truncated,
            error_code: result.error_code.map(|c| c.as_str().to_owned()),
            ..ObservationData::default()
        };
        if let Value::Object(mut extra) = extra {
            data.match_kind = extra
                .remove("match")
                .and_then(|v| v.as_str().map(str::to_owned));
            data.file = extra
                .remove("file")
                .and_then(|v| v.as_str().map(str::to_owned));
            data.extra = extra;
        }
        let seq = self.session.log_observation(data, &result.observation)?;
        ctx.push_observation(ObservationInput {
            action_no: no,
            desc: desc.to_owned(),
            text: result.observation.clone(),
            short: None,
            output_ref: Some(format!("outputs/{seq}.txt")),
        });
        self.obs_descs.push((no, desc.to_owned()));
        let first = result.observation.lines().next().unwrap_or("");
        let line = match result.error_code {
            Some(code) => format!("    -> {code}: {}", clip(result.error_detail.as_deref().unwrap_or(first), 140)),
            None => format!("    -> {}", clip(first, 140)),
        };
        self.ui.say(Say::Result, &line);
        if let (Some(code), "edit" | "write" | "shell") = (result.error_code, tool) {
            let detail = result.error_detail.clone().unwrap_or_default();
            self.session.update(|state| {
                state.push_failure("L0", &format!("{desc}: {code}"), &detail)
            })?;
        }
        Ok(())
    }

    /// Records `notes` before the main action runs (0003 §2): each invalid note is
    /// dropped alone, with feedback.
    fn apply_notes(&mut self, ctx: &mut StepContext, action: &ValidatedAction) -> StageResult<()> {
        for error in &action.note_errors {
            self.feedback
                .push(format!("A note was dropped: {}.", error.message));
        }
        for note in &action.notes {
            let recorded = self.record_note(
                &note.text,
                note.file.as_deref(),
                note.start,
                note.end,
            )?;
            match recorded {
                Ok((id, loc, false)) => {
                    ctx.push_note(format!("Fact {id} recorded ({loc}): {}", note.text));
                    let file = loc.split(':').next().unwrap_or("").to_owned();
                    let related: Vec<u32> = self
                        .obs_descs
                        .iter()
                        .filter(|(_, d)| !file.is_empty() && d.contains(&file))
                        .map(|(n, _)| *n)
                        .collect();
                    for n in related {
                        ctx.record_facts(n, std::slice::from_ref(&id));
                    }
                }
                Ok((_, _, true)) => {}
                Err(msg) => self.feedback.push(format!("A note was dropped: {msg}")),
            }
        }
        Ok(())
    }

    /// A `code` fact for `file:start-end`: `(id, loc, duplicate)`, where a duplicate of a
    /// fact the same action already recorded is not added again (0003 §3.2); `Err` is the
    /// model-facing reason.
    fn record_note(
        &mut self,
        text: &str,
        file: Option<&str>,
        start: Option<u64>,
        end: Option<u64>,
    ) -> StageResult<Result<(String, String, bool), String>> {
        let inferred;
        let (file, start, end) = match file.map(str::trim).filter(|f| !f.is_empty()) {
            Some(file) if start.is_none() => {
                let read = self.file_reads.get(&cl_tools::ledger::file_key(file)).copied();
                let (s, e) = infer_start(text, file, end, read);
                (Some(file), Some(s), Some(e))
            }
            Some(file) => (Some(file), start, end),
            None => {
                inferred = infer_loc(text, self.last_read.as_ref());
                match &inferred {
                    Some((f, s, e)) => (Some(f.as_str()), start.or(Some(*s)), end.or(Some(*e))),
                    None => (None, start, end),
                }
            }
        };
        let Some(file) = file else {
            return Ok(Err(
                "a note needs file, start and end pointing at the code it is about".into(),
            ));
        };
        let Ok(resolved) = self.ws.resolve(file) else {
            return Ok(Err(format!("{file} is not inside the workspace")));
        };
        let Ok(bytes) = std::fs::read(resolved.abs()) else {
            return Ok(Err(format!("{file} is not an existing file")));
        };
        let content = String::from_utf8_lossy(&bytes);
        let lines: Vec<&str> = content.split_inclusive('\n').collect();
        let total = lines.len().max(1);
        let start = start.unwrap_or(1).max(1) as usize;
        if start > total {
            return Ok(Err(format!("{file} has only {total} lines")));
        }
        let end = (end.map_or(start, |e| e as usize)).max(start).min(total);
        let snippet = (end - start < 8 && !lines.is_empty()).then(|| {
            lines[start - 1..end]
                .concat()
                .trim_end_matches(['\r', '\n'])
                .to_owned()
        });
        let rel = resolved.rel().to_owned();
        let loc = format!("{rel}:{start}-{end}");
        let (s32, e32) = (start as u32, end as u32);
        if let Some(prev) = self
            .action_facts
            .iter()
            .find(|f| same_note((&f.0, f.1, f.2, &f.3), (&rel, s32, e32, text)))
        {
            return Ok(Ok((prev.4.clone(), loc, true)));
        }
        let fact = NewFact {
            kind: FactKind::Code,
            text: text.trim().to_owned(),
            loc: Some(cl_state::Loc {
                file: rel.clone(),
                start: s32,
                end: e32,
            }),
            snippet: snippet.filter(|s| !s.trim().is_empty()),
            symbol: None,
        };
        match self.session.add_fact(fact) {
            Ok(id) => {
                self.progress += 1;
                self.action_facts
                    .push((rel, s32, e32, text.to_owned(), id.clone()));
                Ok(Ok((id, loc, false)))
            }
            Err(cl_state::FactError::State(err)) => Err(err.into()),
            Err(err) => Ok(Err(err.to_string())),
        }
    }

    fn fresh_code_facts(&self) -> Vec<cl_state::Fact> {
        self.session
            .state()
            .facts
            .iter()
            .filter(|f| f.kind == FactKind::Code && !f.stale)
            .cloned()
            .collect()
    }

    // ---------------------------------------------------------------- stages

    async fn clarify(&mut self) -> StageResult<Flow> {
        let state = self.session.state();
        let request = state.request.clone();
        let wanted = match self.cfg.clarify {
            ClarifyPolicy::Always => true,
            ClarifyPolicy::Never => false,
            ClarifyPolicy::Auto => needs_clarify(&request),
        };
        if !wanted || state.goal.is_some() {
            if state.goal.is_none() {
                self.session.update(|state| {
                    state.goal = Some(Goal {
                        text: request.clone(),
                        acceptance: Vec::new(),
                        size: GoalSize::Normal,
                    })
                })?;
            }
            self.ui.say(Say::Stage, "== clarify: skipped (the request is specific)");
            return Ok(Flow::Next(Stage::Locate));
        }
        self.ui.say(Say::Stage, "== clarify");
        let mut ctx = self.new_context(&CLARIFY_ACTIONS, prompts::CLARIFY)?;
        if let Some((map, short)) = self.repo_map() {
            ctx.push_context(map, vec![short]);
        }
        let mut failures = 0;
        let mut asked = false;
        let mut no = 0;
        loop {
            let mut lines = std::mem::take(&mut self.feedback);
            lines.push("Define the task.".into());
            ctx.set_instruction(lines.join("\n"));
            let thinking = self.cfg.thinking_clarify;
            let reply = self.ask(&mut ctx, &CLARIFY_ACTIONS, thinking).await?;
            no += 1;
            let reply = match reply {
                Reply::Stop(reason, detail) => return Ok(Flow::Stop(reason, detail)),
                Reply::Invalid { feedback, code, raw } => {
                    self.log_invalid(no, code, &raw, &feedback)?;
                    failures += 1;
                    if failures >= 2 {
                        return Ok(Flow::Stop(StopReason::ClarifyInvalid, feedback));
                    }
                    self.feedback.push(feedback);
                    continue;
                }
                Reply::Action(reply) => reply,
            };
            let action = reply.action;
            self.log_action(no, &action)?;
            let strings = |name: &str| -> Vec<String> {
                action
                    .params
                    .get(name)
                    .and_then(Value::as_array)
                    .map(|a| {
                        a.iter()
                            .filter_map(Value::as_str)
                            .map(|s| s.trim().to_owned())
                            .filter(|s| !s.is_empty())
                            .collect()
                    })
                    .unwrap_or_default()
            };
            let goal = action.str("goal").unwrap_or("").trim().to_owned();
            let acceptance = strings("acceptance");
            let hints = strings("files_hint");
            let questions = strings("questions");
            let trivial = action.str("size") == Some("trivial");
            let mut problems = Vec::new();
            if goal.is_empty() {
                problems.push("goal must not be empty".to_owned());
            }
            let mut files = Vec::new();
            for hint in &hints {
                match hint.strip_prefix("new:") {
                    Some(new) => files.push(new.trim().to_owned()),
                    None => match self.ws.resolve(hint) {
                        Ok(r) if r.abs().is_file() => files.push(r.rel().to_owned()),
                        _ => problems.push(format!(
                            "files_hint `{hint}` does not exist (prefix new files with \"new:\")"
                        )),
                    },
                }
            }
            if trivial && files.len() > 1 {
                problems.push("a trivial task has at most 1 file in files_hint".into());
            }
            if !problems.is_empty() {
                failures += 1;
                let feedback = format!("The definition was rejected: {}.", problems.join("; "));
                if failures >= 2 {
                    return Ok(Flow::Stop(StopReason::ClarifyInvalid, feedback));
                }
                ctx.push_action(action_text(&action));
                self.feedback.push(feedback);
                continue;
            }
            failures = 0;
            if !questions.is_empty() && !asked {
                asked = true;
                if self.cfg.interactive {
                    let mut answers = Vec::new();
                    for q in &questions {
                        let answer = self.ui.answer(q);
                        let text = match &answer {
                            Some(a) => format!("Q: {q} A: {a}"),
                            None => format!("Assumed without an answer: {q}"),
                        };
                        let kind = if answer.is_some() {
                            FactKind::User
                        } else {
                            FactKind::Assumption
                        };
                        self.add_plain_fact(kind, &text)?;
                        answers.push(text);
                    }
                    ctx.push_action(action_text(&action));
                    self.feedback.push(format!(
                        "The user answered:\n{}\nDefine the task again with these answers.",
                        answers.join("\n")
                    ));
                    continue;
                }
                for q in &questions {
                    self.add_plain_fact(FactKind::Assumption, &format!("Assumed (not asked): {q}"))?;
                }
            }
            let size = if trivial {
                GoalSize::Trivial
            } else {
                GoalSize::Normal
            };
            self.session.update(|state| {
                state.goal = Some(Goal {
                    text: goal.clone(),
                    acceptance: acceptance.clone(),
                    size,
                });
                if let Some(item) = state.plan.first_mut() {
                    item.files = files.clone();
                }
            })?;
            self.ui.say(Say::Result, &format!("    -> goal: {}", clip(&goal, 140)));
            return Ok(Flow::Next(Stage::Locate));
        }
    }

    fn add_plain_fact(&mut self, kind: FactKind, text: &str) -> StageResult<String> {
        let text = cl_infra::text::clip_chars(text, cl_state::FACT_MAX_CHARS);
        self.session
            .add_fact(NewFact {
                kind,
                text,
                loc: None,
                snippet: None,
                symbol: None,
            })
            .map_err(|e| StageError::Fatal(e.to_string()))
    }

    async fn locate(&mut self) -> StageResult<Flow> {
        let mut ctx = self.new_context(&LOCATE_ACTIONS, prompts::LOCATE)?;
        if let Some((map, short)) = self.repo_map() {
            ctx.push_context(map, vec![short]);
        }
        let hints = self
            .session
            .state()
            .plan
            .first()
            .map(|p| p.files.clone())
            .unwrap_or_default();
        if !hints.is_empty() {
            ctx.push_context(
                format!("Files named by the task definition: {}", hints.join(", ")),
                Vec::new(),
            );
        }
        self.action_loop(&mut ctx, Stage::Locate).await
    }

    /// Moves the facts into the implicit step (0003 "MVP 与【演进】的边界").
    fn enter_execute(&mut self, files: Option<Vec<String>>) -> StageResult<()> {
        let facts = self.fresh_code_facts();
        self.session.update(|state| {
            let goal = state
                .goal
                .as_ref()
                .map_or(state.request.clone(), |g| g.text.clone());
            let build = state.project.check_build.as_ref().is_some_and(|a| !a.is_empty());
            let test = state.project.check_test.as_ref().is_some_and(|a| !a.is_empty());
            if let Some(item) = state.plan.first_mut() {
                item.intent = cl_infra::text::clip_chars(&goal, 200);
                if let Some(files) = files {
                    item.files = files;
                } else if item.files.is_empty() {
                    let mut seen = Vec::new();
                    for f in &facts {
                        if let Some(loc) = &f.loc
                            && !seen.contains(&loc.file)
                        {
                            seen.push(loc.file.clone());
                        }
                    }
                    item.files = seen;
                }
                item.facts = facts.iter().map(|f| f.id.clone()).collect();
                item.check = if build {
                    Some("build".into())
                } else if test {
                    Some("test:".into())
                } else {
                    None
                };
                item.status = StepStatus::Pending;
            }
        })?;
        Ok(())
    }

    async fn execute(&mut self) -> StageResult<Flow> {
        if self.session.state().stage != Stage::Execute {
            self.session.set_stage(Stage::Execute)?;
        }
        self.set_step_status(StepStatus::Running)?;
        let mut ctx = self.new_context(&EXECUTE_ACTIONS, prompts::EXECUTE)?;
        self.ledger.reset();
        self.inject_targets(&mut ctx)?;
        for feedback in std::mem::take(&mut self.carry) {
            ctx.push_feedback(feedback);
        }
        self.action_loop(&mut ctx, Stage::Execute).await
    }

    /// Target regions (0003 §3.4): each fact's `file:line` ±20 lines, plus the locations
    /// of the last failed check, injected as read (P3).
    fn inject_targets(&mut self, ctx: &mut StepContext) -> StageResult<()> {
        let mut wanted: Vec<(String, usize, usize)> = Vec::new();
        for fact in self.fresh_code_facts() {
            if let Some(loc) = &fact.loc {
                wanted.push((loc.file.clone(), loc.start as usize, loc.end as usize));
            }
        }
        for error in &self.last_errors {
            if let (Some(file), Some(line)) = (&error.file, error.line)
                && let Ok(resolved) = self.ws.resolve(file)
                && resolved.abs().is_file()
            {
                wanted.push((resolved.rel().to_owned(), line, line));
            }
        }
        let mut files: Vec<String> = Vec::new();
        for (file, _, _) in &wanted {
            if !files.contains(file) {
                files.push(file.clone());
            }
        }
        let est = self.estimator;
        let mut left = self.budget.observation_share() / 3;
        for file in files {
            let Ok(resolved) = self.ws.resolve(&file) else { continue };
            let Ok(bytes) = std::fs::read(resolved.abs()) else { continue };
            let hash = content_hash(&bytes);
            let content = String::from_utf8_lossy(&bytes);
            let lines: Vec<&str> = content.lines().collect();
            if lines.is_empty() {
                continue;
            }
            let mut ranges: Vec<(usize, usize)> = wanted
                .iter()
                .filter(|(f, _, _)| *f == file)
                .map(|(_, s, e)| {
                    let start = s.saturating_sub(20).max(1);
                    let end = (e + 20).min(lines.len());
                    (start, end.max(start).min(start + 119))
                })
                .collect();
            ranges.sort_unstable();
            let mut merged: Vec<(usize, usize)> = Vec::new();
            for (s, e) in ranges {
                match merged.last_mut() {
                    Some(last) if s <= last.1 + 1 => last.1 = last.1.max(e),
                    _ => merged.push((s, e)),
                }
            }
            for (start, end) in merged {
                if start > lines.len() {
                    continue;
                }
                let end = end.min(lines.len());
                let mut text = format!(
                    "Target region {file}:{start}-{end} (line numbers are not part of the file):\n"
                );
                for (i, line) in lines[start - 1..end].iter().enumerate() {
                    text.push_str(&format!(
                        "{}: {}\n",
                        start + i,
                        cl_infra::text::clip_counted(line.trim_end_matches('\r'), 300)
                    ));
                }
                let cost = est.estimate(&text);
                if cost > left {
                    continue;
                }
                left -= cost;
                ctx.push_context(
                    text.trim_end().to_owned(),
                    vec![format!("[Target region {file}:{start}-{end} omitted for space; read it.]")],
                );
                self.ledger.record_injected(&file, start, end, &hash);
                self.track
                    .read(&file, &hash, &(start..=end).collect::<Vec<_>>());
            }
        }
        Ok(())
    }

    async fn action_loop(&mut self, ctx: &mut StepContext, stage: Stage) -> StageResult<Flow> {
        let locate = stage == Stage::Locate;
        let (actions, thinking) = if locate {
            (&LOCATE_ACTIONS, self.cfg.thinking_locate)
        } else {
            (&EXECUTE_ACTIONS, self.cfg.thinking_execute)
        };
        loop {
            let (used, limit) = if locate {
                (self.counts.locate, self.limits.locate_actions)
            } else {
                (self.counts.execute, self.limits.execute_actions)
            };
            if used >= limit {
                if locate {
                    if self.fresh_code_facts().is_empty() {
                        return Ok(Flow::Stop(
                            StopReason::LocateNoFacts,
                            format!("{limit} locate actions"),
                        ));
                    }
                    self.ui.say(
                        Say::Warn,
                        "locate reached its action limit; continuing with the recorded facts",
                    );
                    self.enter_execute(None)?;
                    return Ok(Flow::Next(Stage::Execute));
                }
                return Ok(Flow::Stop(
                    StopReason::ActionLimit,
                    format!("{limit} execute actions"),
                ));
            }
            let window = self.limits.no_progress(locate);
            let no_facts = locate && self.fresh_code_facts().is_empty();
            let left = limit - used;
            self.force_done = no_facts && (left <= 2 || self.since_progress + 1 >= window);
            let remind = locate
                && !self.force_done
                && self.track.read_any
                && self.track.since_fact >= NOTE_REMINDER_AFTER;
            if self.force_done {
                self.feedback.push(FORCED_WRAP_UP.to_owned());
            } else if remind {
                self.feedback.push(NOTE_REMINDER.to_owned());
            }
            if self.force_done || remind {
                self.session.log(
                    EventKind::StateChange,
                    json!({
                        "nudge": if self.force_done { "forced_wrap_up" } else { "note_reminder" },
                        "action_no": used + 1,
                        "left": left,
                        "since_progress": self.since_progress,
                        "since_fact": self.track.since_fact,
                    }),
                )?;
            }
            self.prepare_instruction(ctx, left);
            let reply = self.ask(ctx, actions, thinking).await;
            let forced = std::mem::take(&mut self.force_done);
            let reply = reply?;
            let no = used + 1;
            if locate {
                self.counts.locate += 1;
            } else {
                self.counts.execute += 1;
            }
            let progress_before = self.progress;
            let facts_before = self.session.state().facts.len();
            let reply = match reply {
                Reply::Stop(reason, detail) => return Ok(Flow::Stop(reason, detail)),
                Reply::Invalid { feedback, code, raw } => {
                    self.log_invalid(no, code, &raw, &feedback)?;
                    // The rejected reply goes into segment 5 as its own assistant message
                    // (never merged), so the model sees what it sent and the next prompt
                    // differs; the error itself is the instruction (segment 6).
                    if raw.is_object() {
                        ctx.push_action(raw.to_string());
                    }
                    self.feedback.push(feedback);
                    None
                }
                Reply::Action(reply) => Some(reply.action),
            };
            if let Some(action) = reply
                && let Some(flow) = self.dispatch(ctx, &action, no).await?
            {
                return Ok(flow);
            }
            if self.session.state().facts.len() > facts_before {
                self.track.since_fact = 0;
            } else {
                self.track.since_fact += 1;
            }
            if forced {
                return Ok(Flow::Stop(
                    StopReason::LocateNoFacts,
                    "forced wrap-up: done without a valid fact".into(),
                ));
            }
            if self.progress != progress_before {
                self.since_progress = 0;
            } else {
                self.since_progress += 1;
                if self.since_progress >= window {
                    return Ok(Flow::Stop(
                        StopReason::NoProgress,
                        format!("{window} actions in a row"),
                    ));
                }
            }
        }
    }

    async fn dispatch(
        &mut self,
        ctx: &mut StepContext,
        action: &ValidatedAction,
        no: u32,
    ) -> StageResult<Option<Flow>> {
        self.log_action(no, action)?;
        ctx.push_action(action_text(action));
        self.action_facts.clear();
        self.apply_notes(ctx, action)?;
        let name = action.action.as_str();
        let read_only = matches!(name, "read" | "search");
        let token = match name {
            "read" => action
                .str("path")
                .and_then(|p| self.ws.resolve(p).ok())
                .and_then(|r| std::fs::read(r.abs()).ok())
                .map(|b| content_hash(&b)),
            "search" => Some(self.epoch.to_string()),
            _ => None,
        };
        let desc = describe_action(action);
        match self.loops.observe(action, read_only, token) {
            Repeat::Stop => return Ok(Some(Flow::Stop(StopReason::Loop, desc))),
            Repeat::Cached(previous) => {
                let result = ToolResult::ok(format!(
                    "[Repeated action: not run again; same result as before]\n{previous}"
                ));
                self.observe(ctx, no, &desc, name, &result, json!({ "repeated": true }))?;
                return Ok(None);
            }
            Repeat::Demand(previous) => {
                self.demand_change = true;
                if let Some(previous) = previous {
                    let result = ToolResult::ok(format!(
                        "[Repeated action: not run again; same result as before]\n{previous}"
                    ));
                    self.observe(ctx, no, &desc, name, &result, json!({ "repeated": true }))?;
                    return Ok(None);
                }
            }
            Repeat::Fresh => {}
        }
        match name {
            "search" => {
                let obs = self.act_search(ctx, action, no, &desc).await?;
                self.loops.remember(action, &obs);
            }
            "read" => {
                let obs = self.act_read(ctx, action, no, &desc)?;
                self.loops.remember(action, &obs);
            }
            "note" => {
                let recorded = self.record_note(
                    action.str("text").unwrap_or(""),
                    action.str("file"),
                    action.params.get("start").and_then(Value::as_u64),
                    action.params.get("end").and_then(Value::as_u64),
                )?;
                let result = match recorded {
                    Ok((id, loc, false)) => ToolResult::ok(format!("Fact {id} recorded ({loc}).")),
                    Ok((id, loc, true)) => ToolResult::ok(format!(
                        "Same as fact {id} from this action's notes ({loc}); not recorded twice."
                    )),
                    Err(msg) => ToolResult::rejected(
                        cl_tools::ErrorCode::InvalidArgs,
                        msg,
                        "give file, start and end of the code the fact is about",
                    ),
                };
                self.observe(ctx, no, &desc, "note", &result, Value::Null)?;
            }
            "done" => {
                if self.fresh_code_facts().is_empty() {
                    let result = ToolResult::rejected(
                        cl_tools::ErrorCode::InvalidArgs,
                        "done needs at least one recorded fact",
                        "attach notes {text, file, start, end} about the code to change",
                    );
                    self.observe(ctx, no, &desc, "done", &result, Value::Null)?;
                    return Ok(None);
                }
                let files: Vec<String> = action
                    .params
                    .get("files")
                    .and_then(Value::as_array)
                    .map(|a| {
                        a.iter()
                            .filter_map(Value::as_str)
                            .map(|s| s.trim().trim_start_matches("./").to_owned())
                            .filter(|s| !s.is_empty())
                            .collect()
                    })
                    .unwrap_or_default();
                self.enter_execute((!files.is_empty()).then_some(files))?;
                return Ok(Some(Flow::Next(Stage::Execute)));
            }
            "edit" | "write" => return self.act_change(ctx, action, no, &desc).await,
            "shell" => self.act_shell(ctx, action, no, &desc).await?,
            "step_done" => {
                let requested = match action.str("check").map(VerifyKind::parse) {
                    Some(Ok(kind)) => Some(kind),
                    Some(Err(detail)) => {
                        let result = ToolResult::rejected(
                            cl_tools::ErrorCode::InvalidArgs,
                            detail,
                            "use \"build\" or \"test:<filter>\"",
                        );
                        self.observe(ctx, no, &desc, "step_done", &result, Value::Null)?;
                        return Ok(None);
                    }
                    None => None,
                };
                return Ok(match self.step_check(ctx, requested).await? {
                    Verdict::Passed | Verdict::NoCheck => {
                        self.set_step_status(StepStatus::Passed)?;
                        Some(Flow::Next(Stage::VerifyAll))
                    }
                    Verdict::Failed => None,
                    Verdict::Stop(reason, detail) => Some(Flow::Stop(reason, detail)),
                });
            }
            other => {
                return Err(StageError::Fatal(format!("unhandled action {other}")));
            }
        }
        Ok(None)
    }

    async fn act_search(
        &mut self,
        ctx: &mut StepContext,
        action: &ValidatedAction,
        no: u32,
        desc: &str,
    ) -> StageResult<String> {
        let args = SearchArgs {
            pattern: action.str("pattern").unwrap_or("").to_owned(),
            path: action.str("path").map(str::to_owned),
            glob: action.str("glob").map(str::to_owned),
            files_only: action.params.get("files_only").and_then(Value::as_bool) == Some(true),
        };
        let est = self.estimator;
        let cost = move |s: &str| est.estimate(s);
        let tctx = ToolContext {
            workspace: &self.ws,
            limits: self.tool_limits(),
            cost: &cost,
        };
        let result = cl_tools::search(&tctx, &args, &self.cancel).await;
        if result.error_code == Some(cl_tools::ErrorCode::Cancelled) || self.cancel.is_cancelled() {
            return Err(StageError::Interrupted);
        }
        if !result.is_error() {
            let files = search_files(&self.ws, &result.observation);
            if self.track.search(&files) {
                self.progress += 1;
            }
        }
        self.observe(ctx, no, desc, "search", &result, Value::Null)?;
        Ok(result.observation)
    }

    fn act_read(
        &mut self,
        ctx: &mut StepContext,
        action: &ValidatedAction,
        no: u32,
        desc: &str,
    ) -> StageResult<String> {
        let path = action.str("path").unwrap_or("").to_owned();
        let rel = self
            .ws
            .resolve(&path)
            .map(|r| r.rel().to_owned())
            .unwrap_or_else(|_| path.clone());
        if let Some(result) = self.permit(&PermAction::Read { path: &rel }) {
            self.observe(ctx, no, desc, "read", &result, Value::Null)?;
            return Ok(result.observation);
        }
        let args = ReadArgs {
            path,
            start: action
                .params
                .get("start")
                .and_then(Value::as_u64)
                .map(|n| n as usize),
            lines: action
                .params
                .get("lines")
                .and_then(Value::as_u64)
                .map(|n| n as usize),
        };
        let est = self.estimator;
        let cost = move |s: &str| est.estimate(s);
        let tctx = ToolContext {
            workspace: &self.ws,
            limits: self.tool_limits(),
            cost: &cost,
        };
        let key = cl_tools::ledger::file_key(&rel);
        let start = args.start.unwrap_or(1).max(1);
        let count = args.lines.unwrap_or(self.budget.params.read_lines).max(1);
        let run = match &self.track.chain {
            Some((file, end, n)) if *file == key && start > *end && start <= end + SEQUENTIAL_GAP => {
                n + 1
            }
            _ => 1,
        };
        let outlined = if run >= SEQUENTIAL_READS && self.track.unread_beyond(&self.ws, &rel, start, count) {
            cl_tools::read_with_outline(&tctx, &mut self.ledger, &args)
        } else {
            None
        };
        let with_outline = outlined.as_ref().is_some_and(|r| !r.is_error());
        let result = match outlined {
            Some(result) => result,
            None => cl_tools::read(&tctx, &mut self.ledger, &args),
        };
        if !result.is_error()
            && let Ok(resolved) = self.ws.resolve(&args.path)
        {
            if let Some(end) = shown_lines(&result.observation).into_iter().max() {
                self.track.chain = Some((key, end, if with_outline { 0 } else { run }));
            }
            if with_outline {
                self.session.log(
                    EventKind::StateChange,
                    json!({ "nudge": "outline", "action_no": no, "file": resolved.rel(), "sequential_reads": run }),
                )?;
            }
            let start = args.start.unwrap_or(1).max(1) as u64;
            let lines = args.lines.unwrap_or(self.budget.params.read_lines).max(1) as u64;
            self.last_read = Some((resolved.rel().to_owned(), start, start + lines - 1));
            self.file_reads.insert(
                cl_tools::ledger::file_key(resolved.rel()),
                (start, start + lines - 1),
            );
            let hash = std::fs::read(resolved.abs())
                .map(|b| content_hash(&b))
                .unwrap_or_default();
            if self
                .track
                .read(resolved.rel(), &hash, &shown_lines(&result.observation))
            {
                self.progress += 1;
            }
        }
        self.observe(ctx, no, desc, "read", &result, Value::Null)?;
        Ok(result.observation)
    }

    /// The permission table for file actions; `Some` is the refusal to show the model.
    fn permit(&mut self, action: &PermAction<'_>) -> Option<ToolResult> {
        match self.permissions.decide(action) {
            Decision::Allow => None,
            Decision::Deny { reason } => Some(denied(reason)),
            Decision::Ask { reason, class, .. } => {
                match self.ui.confirm(&format!("Allow: {reason}? [y]es / [n]o / [a]lways")) {
                    Confirm::Yes => None,
                    Confirm::Always => {
                        self.permissions.allow_for_session(class);
                        None
                    }
                    Confirm::No => Some(denied(format!("[已拒绝：用户不允许 {reason}]"))),
                }
            }
        }
    }

    async fn act_shell(
        &mut self,
        ctx: &mut StepContext,
        action: &ValidatedAction,
        no: u32,
        desc: &str,
    ) -> StageResult<()> {
        let command = action.str("command").unwrap_or("").to_owned();
        let timeout = action.params.get("timeout").and_then(Value::as_u64);
        let plan = match plan_shell(&command, timeout, &self.permissions) {
            Ok(plan) => plan,
            Err(ShellBlocked::Rejected(result)) => {
                self.observe(ctx, no, desc, "shell", &result, json!({ "denied": true }))?;
                return Ok(());
            }
            Err(ShellBlocked::AskNeeded {
                plan,
                reason,
                class,
                risk,
            }) => {
                let risk = if risk.is_empty() {
                    String::new()
                } else {
                    format!("; risk: {}", risk.join(", "))
                };
                match self.ui.confirm(&format!(
                    "Run `{command}`? ({reason}{risk}) [y]es / [n]o / [a]lways"
                )) {
                    Confirm::No => {
                        let result = denied_by_user(&command);
                        self.observe(ctx, no, desc, "shell", &result, json!({ "denied": true }))?;
                        return Ok(());
                    }
                    Confirm::Always => {
                        self.permissions.allow_for_session(class);
                        plan
                    }
                    Confirm::Yes => plan,
                }
            }
        };
        if !plan.read_only {
            self.session.prepare_shell_op(&command)?;
        }
        let est = self.estimator;
        let cost = move |s: &str| est.estimate(s);
        let tctx = ToolContext {
            workspace: &self.ws,
            limits: self.tool_limits(),
            cost: &cost,
        };
        let run = plan.run(&tctx, &self.cancel).await;
        let mut extra = json!({ "exit_code": run.exit_code, "read_only": run.read_only, "timed_out": run.timed_out });
        if !plan.read_only {
            let effects = self.session.finish_shell_op()?;
            let files: Vec<String> = effects.files.iter().map(|c| c.file.clone()).collect();
            self.ledger.invalidate(&files);
            self.session.commit()?;
            if !files.is_empty() || !effects.known {
                self.epoch += 1;
                self.progress += 1;
            }
            extra["changed_files"] = json!(files);
            extra["effects_known"] = json!(effects.known);
        }
        if run.cancelled {
            return Err(StageError::Interrupted);
        }
        self.observe(ctx, no, desc, "shell", &run.result, extra)?;
        Ok(())
    }

    async fn act_change(
        &mut self,
        ctx: &mut StepContext,
        action: &ValidatedAction,
        no: u32,
        desc: &str,
    ) -> StageResult<Option<Flow>> {
        let tool = action.action.clone();
        let options = match ChangeOptions::parse(
            action.str("verify"),
            action.params.get("finish").and_then(Value::as_bool),
        ) {
            Ok(options) => options,
            Err(result) => {
                self.observe(ctx, no, desc, &tool, &result, Value::Null)?;
                return Ok(None);
            }
        };
        let path = action.str("path").unwrap_or("").to_owned();
        let planned = {
            let est = self.estimator;
            let cost = move |s: &str| est.estimate(s);
            let tctx = ToolContext {
                workspace: &self.ws,
                limits: self.tool_limits(),
                cost: &cost,
            };
            if tool == "edit" {
                let args = EditArgs {
                    path,
                    search: action.str("search").unwrap_or("").to_owned(),
                    replace: action
                        .params
                        .get("replace")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_owned(),
                    all: action.params.get("all").and_then(Value::as_bool) == Some(true),
                    options: options.clone(),
                };
                plan_edit(&tctx, &self.ledger, &args).map(|p| Planned::Edit(Box::new(p)))
            } else {
                let args = WriteArgs {
                    path,
                    content: action
                        .params
                        .get("content")
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_owned(),
                    options: options.clone(),
                };
                plan_write(&tctx, &args).map(|p| Planned::Write(Box::new(p)))
            }
        };
        let planned = match planned {
            Ok(planned) => planned,
            Err(result) => {
                self.observe(ctx, no, desc, &tool, &result, Value::Null)?;
                return Ok(None);
            }
        };
        let (rel, ignored) = match &planned {
            Planned::Edit(p) => (p.rel.clone(), p.gitignored),
            Planned::Write(p) => (p.rel.clone(), p.gitignored),
        };
        if let Some(result) = self.permit(&PermAction::Write {
            path: &rel,
            ignored,
        }) {
            self.observe(ctx, no, desc, &tool, &result, Value::Null)?;
            return Ok(None);
        }
        // 0004 §6 write order: checkpoint + prepared, atomic replace + applied, (check), commit.
        let (kind, path, bytes) = match &planned {
            Planned::Edit(p) => (cl_state::OpKind::Edit, p.path.clone(), p.new_bytes.clone()),
            Planned::Write(p) => (cl_state::OpKind::Write, p.path.clone(), p.new_bytes.clone()),
        };
        let op = self.session.prepare_file_op(kind, &path, bytes)?;
        self.session.apply(op)?;
        let (result, extra) = match &planned {
            Planned::Edit(p) => {
                cl_tools::edit::on_applied(&mut self.ledger, p, &p.after_hash);
                let matched = match p.match_kind {
                    cl_tools::MatchKind::Exact => "exact",
                    cl_tools::MatchKind::WhitespaceInsensitive { .. } => "whitespace",
                };
                let mut extra = json!({ "match": matched, "file": p.rel });
                if p.unescaped {
                    extra["unescaped"] = json!(true);
                }
                (p.applied_result(), extra)
            }
            Planned::Write(p) => {
                cl_tools::write::on_applied(&mut self.ledger, p, &p.after_hash);
                (p.applied_result(), json!({ "file": p.rel, "created": true }))
            }
        };
        self.epoch += 1;
        self.progress += 1;
        self.observe(ctx, no, desc, &tool, &result, extra)?;
        let Some(kind) = options.verify else {
            self.session.commit()?;
            return Ok(None);
        };
        let verdict = self.step_check(ctx, Some(kind)).await?;
        self.session.commit()?;
        Ok(match verdict {
            Verdict::Passed if options.finish => {
                self.set_step_status(StepStatus::Passed)?;
                Some(Flow::Next(Stage::VerifyAll))
            }
            Verdict::Passed => {
                ctx.push_feedback(
                    "Continue with the next change, or call step_done when everything is done.",
                );
                None
            }
            Verdict::NoCheck if options.finish => {
                self.set_step_status(StepStatus::Passed)?;
                Some(Flow::Next(Stage::VerifyAll))
            }
            Verdict::NoCheck => None,
            Verdict::Failed => None,
            Verdict::Stop(reason, detail) => Some(Flow::Stop(reason, detail)),
        })
    }

    // ---------------------------------------------------------------- verification

    /// Step verification (0003 §3.5): runs the requested or default check, appends the
    /// result to segment 5; a failure counts toward K_fix.
    async fn step_check(
        &mut self,
        ctx: &mut StepContext,
        requested: Option<VerifyKind>,
    ) -> StageResult<Verdict> {
        let project = self.session.state().project.clone();
        let build = project.check_build.clone().unwrap_or_default();
        let test = project.check_test.clone().unwrap_or_default();
        let default = self
            .session
            .state()
            .current_step()
            .and_then(|s| s.check.clone())
            .and_then(|c| VerifyKind::parse(&c).ok());
        let kind = requested.or(default).unwrap_or(VerifyKind::Build);
        let (argv, filtered, label) = match &kind {
            VerifyKind::Build if !build.is_empty() => (build.clone(), false, "build".to_owned()),
            VerifyKind::Test(filter) if !test.is_empty() => {
                let argv = kind.argv(&build, &test);
                let appended = argv.len() > test.len();
                (argv, appended, format!("test:{filter}"))
            }
            _ if !build.is_empty() => (build.clone(), false, "build".to_owned()),
            _ if !test.is_empty() => (test.clone(), false, "test:".to_owned()),
            _ => {
                ctx.push_feedback("No check command is configured for this project; nothing was run.");
                return Ok(Verdict::NoCheck);
            }
        };
        self.session.set_stage(Stage::VerifyStep)?;
        let outcome = self.run_check(&argv, filtered, "step", &label).await;
        self.session.set_stage(Stage::Execute)?;
        let outcome = match outcome? {
            Ok(outcome) => outcome,
            Err(message) => return Ok(Verdict::Stop(StopReason::CheckUnrunnable, message)),
        };
        if outcome.passed {
            self.last_errors.clear();
            ctx.push_feedback(outcome.feedback.clone());
            return Ok(Verdict::Passed);
        }
        let signatures = error_signatures(&outcome.errors);
        let converging = converging(self.last_failure.as_ref(), &signatures);
        self.last_failure = Some(signatures);
        let attempts = self.session.update(|state| {
            let step = state.step;
            let attempts = state
                .plan
                .iter_mut()
                .find(|p| p.id == step)
                .map(|item| {
                    if !converging {
                        item.attempts += 1;
                    }
                    item.attempts
                })
                .unwrap_or(0);
            let errors = outcome
                .errors
                .iter()
                .map(|e| e.render())
                .collect::<Vec<_>>()
                .join("\n");
            state.push_failure(
                "L0",
                &format!("step check `{}` failed", argv.join(" ")),
                if errors.is_empty() { &outcome.feedback } else { &errors },
            );
            attempts
        })?;
        self.last_errors = outcome.errors.clone();
        if converging {
            self.session.log(
                EventKind::StateChange,
                json!({ "k_fix": "not_counted", "reason": "converging", "attempts": attempts }),
            )?;
            ctx.push_feedback(format!(
                "{}\n(the previous errors are all fixed and these are new: not counted; failed checks counted in this step: {attempts} of {})",
                outcome.feedback, self.limits.k_fix
            ));
            return Ok(Verdict::Failed);
        }
        ctx.push_feedback(format!(
            "{}\n(failed checks in this step: {attempts} of {})",
            outcome.feedback, self.limits.k_fix
        ));
        if attempts >= self.limits.k_fix {
            return Ok(Verdict::Stop(
                StopReason::KFix,
                format!("{attempts} failed checks"),
            ));
        }
        Ok(Verdict::Failed)
    }

    /// Runs one project check command (never asked: the user configured it, 0008 §2).
    /// `Err(message)` when it could not run.
    async fn run_check(
        &mut self,
        argv: &[String],
        filter_appended: bool,
        scope: &str,
        label: &str,
    ) -> StageResult<Result<cl_tools::CheckOutcome, String>> {
        if let Decision::Deny { reason } = self.permissions.decide(&PermAction::Check {
            argv,
            filter_appended,
        }) {
            return Ok(Err(reason));
        }
        let command = argv.join(" ");
        self.ui.say(Say::Check, &format!("  check [{scope}] {command} ..."));
        let est = self.estimator;
        let cost = move |s: &str| est.estimate(s);
        let tctx = ToolContext {
            workspace: &self.ws,
            limits: self.tool_limits(),
            cost: &cost,
        };
        let outcome = cl_tools::run_check(&tctx, argv, self.cfg.check_timeout, &self.cancel).await;
        let outcome = match outcome {
            Ok(outcome) => outcome,
            Err(result) if result.error_code == Some(cl_tools::ErrorCode::Cancelled) => {
                return Err(StageError::Interrupted);
            }
            Err(result) => {
                self.session.record(&CheckData {
                    scope: scope.to_owned(),
                    kind: label.to_owned(),
                    command: command.clone(),
                    argv: argv.to_vec(),
                    error: Some(result.observation.clone()),
                    ..CheckData::default()
                })?;
                return Ok(Err(result.observation));
            }
        };
        self.progress += 1;
        let first: Vec<String> = outcome.errors.iter().take(3).map(|e| e.render()).collect();
        self.session.record(&CheckData {
            scope: scope.to_owned(),
            kind: label.to_owned(),
            command: command.clone(),
            argv: argv.to_vec(),
            passed: outcome.passed,
            exit_code: outcome.exit_code,
            timed_out: outcome.timed_out,
            duration_ms: Some(outcome.duration.as_millis() as u64),
            errors: outcome.errors.len(),
            first_errors: first,
            error: None,
        })?;
        self.ui.say(
            Say::Check,
            &format!(
                "  check [{scope}] {command}: {} ({:.1}s{})",
                if outcome.passed { "PASSED" } else { "FAILED" },
                outcome.duration.as_secs_f64(),
                if outcome.errors.is_empty() {
                    String::new()
                } else {
                    format!(", {} errors", outcome.errors.len())
                }
            ),
        );
        Ok(Ok(outcome))
    }

    /// Overall verification (0003 §3.6): all configured checks; a failure goes back to
    /// execute with the errors, at most `verify_all_rounds` times.
    async fn verify_all(&mut self) -> StageResult<Flow> {
        let project = self.session.state().project.clone();
        let checks: Vec<(Vec<String>, &str)> = [
            (project.check_build.clone(), "build"),
            (project.check_test.clone(), "test"),
        ]
        .into_iter()
        .filter_map(|(argv, label)| argv.filter(|a| !a.is_empty()).map(|a| (a, label)))
        .collect();
        if checks.is_empty() {
            self.session
                .update(|state| state.outcome = Some(Outcome::Unverified))?;
            return Ok(Flow::Next(Stage::Summarize));
        }
        for (argv, label) in &checks {
            let outcome = match self.run_check(argv, false, "overall", label).await? {
                Ok(outcome) => outcome,
                Err(message) => return Ok(Flow::Stop(StopReason::CheckUnrunnable, message)),
            };
            if outcome.passed {
                continue;
            }
            self.counts.verify_all_failures += 1;
            let round = self.counts.verify_all_failures;
            self.session.update(|state| {
                state.push_failure(
                    "L0",
                    &format!("overall check `{}` failed", argv.join(" ")),
                    &outcome
                        .errors
                        .iter()
                        .map(|e| e.render())
                        .collect::<Vec<_>>()
                        .join("\n"),
                )
            })?;
            if round > self.limits.verify_all_rounds {
                return Ok(Flow::Stop(
                    StopReason::VerifyAllRounds,
                    format!("{} failed overall verifications", round),
                ));
            }
            self.last_errors = outcome.errors.clone();
            self.carry.push(format!(
                "Overall verification failed (repair round {round} of {}). Fix these errors, then call step_done:\n{}",
                self.limits.verify_all_rounds, outcome.feedback
            ));
            self.set_step_status(StepStatus::Running)?;
            return Ok(Flow::Next(Stage::Execute));
        }
        // 0003 "完成的最小条件": passing checks on an untouched workspace are no proof.
        let outcome = if self.session.state().changes.is_empty() {
            self.ui.say(
                Say::Warn,
                "checks passed but no change was applied; the outcome is unverified",
            );
            Outcome::Unverified
        } else {
            Outcome::Passed
        };
        self.session.update(|state| state.outcome = Some(outcome))?;
        self.set_step_status(StepStatus::Passed)?;
        Ok(Flow::Next(Stage::Summarize))
    }

    // ---------------------------------------------------------------- endings

    fn summary_enabled(&self) -> bool {
        match self.cfg.summary_call {
            SummaryCall::On => true,
            SummaryCall::Off => false,
            SummaryCall::Auto => self.budget.target >= 24_000,
        }
    }

    async fn summarize(&mut self) -> StageResult<()> {
        let outcome = self.session.state().outcome.unwrap_or(Outcome::Unverified);
        let mut text = report::checklist(&self.session, Some(outcome));
        let mut model_text = None;
        if self.summary_enabled() {
            let mut ctx = self.new_context(&prompts::SUMMARY_ACTIONS, prompts::SUMMARIZE)?;
            ctx.push_context(text.clone(), Vec::new());
            ctx.set_instruction("Write the summary.");
            match self.ask(&mut ctx, &prompts::SUMMARY_ACTIONS, Some(false)).await {
                Ok(Reply::Action(reply)) => {
                    model_text = reply.action.str("text").map(str::to_owned);
                }
                Ok(_) => {}
                Err(StageError::Interrupted) => return Err(StageError::Interrupted),
                Err(StageError::Fatal(err)) => {
                    self.ui.say(Say::Warn, &format!("summary call failed: {err}"));
                }
            }
        }
        if let Some(extra) = &model_text {
            text.push_str("\n\n");
            text.push_str(extra.trim());
        }
        self.ui.say(Say::Report, &text);
        let outcome_name = match outcome {
            Outcome::Passed => "passed",
            Outcome::Unverified => "unverified",
            Outcome::Stopped => "stopped",
        };
        self.session.record(&TaskEndData {
            outcome: Some(outcome_name.to_owned()),
            summary: model_text,
            ..TaskEndData::default()
        })?;
        self.session.finish(Stage::Done, outcome)?;
        Ok(())
    }

    /// Stop and report (0003 §8); changes and checkpoints are kept.
    fn stop(&mut self, reason: StopReason, detail: &str) -> StageResult<()> {
        let stage = self.session.state().stage;
        self.set_step_status(StepStatus::Failed)?;
        self.session.update(|state| {
            state.push_failure("L0", &format!("stopped: {}", reason.code()), detail)
        })?;
        let report = report::stop_report(&self.session, stage, reason.describe(), detail);
        self.ui.say(Say::Report, &report);
        self.ui.say(
            Say::Report,
            &report::checklist(&self.session, Some(Outcome::Stopped)),
        );
        self.session.record(&TaskEndData {
            outcome: Some("stopped".to_owned()),
            stop_reason: Some(reason.code().to_owned()),
            detail: Some(detail.to_owned()),
            stopped_in: Some(stage.as_str().to_owned()),
            summary: None,
        })?;
        self.session.finish(Stage::Stopped, Outcome::Stopped)?;
        Ok(())
    }
}

/// The normalized error set of a failed check (0003 §3.5): file + the message's first
/// line (which carries the error code), whitespace collapsed; line numbers left out as
/// they move with every edit.
pub fn error_signatures(errors: &[cl_tools::ExtractedError]) -> BTreeSet<String> {
    errors
        .iter()
        .map(|e| {
            let first = e.message.lines().next().unwrap_or("");
            format!(
                "{}|{}",
                e.file.as_deref().map(cl_tools::ledger::file_key).unwrap_or_default(),
                first.split_whitespace().collect::<Vec<_>>().join(" ")
            )
        })
        .collect()
}

/// Whether a failed check shows the model fixing errors one after another (0003 §3.5):
/// its errors differ from the previous failure's and none of those is left. Such a
/// failure does not count toward K_fix; unknown (empty) sets always count.
pub fn converging(previous: Option<&BTreeSet<String>>, current: &BTreeSet<String>) -> bool {
    match previous {
        Some(previous) if !previous.is_empty() && !current.is_empty() => {
            previous.is_disjoint(current)
        }
        _ => false,
    }
}

/// File and lines a note's text names: "src/lib.rs:6-7", "(file: src/lib.rs, start: 6,
/// end: 7)", "lines 6-7".
fn text_loc(text: &str) -> (Option<String>, Option<u64>, Option<u64>) {
    use std::sync::LazyLock;
    static PATH_LOC: LazyLock<regex::Regex> = LazyLock::new(|| {
        regex::Regex::new(r"([\w./\\-]+\.[A-Za-z][A-Za-z0-9]*):(\d+)(?:\s*-\s*(\d+))?").unwrap()
    });
    static FILE_KV: LazyLock<regex::Regex> = LazyLock::new(|| {
        regex::Regex::new(r#"(?i)(?:file|path)\s*[:=]\s*["'`]?([\w./\\-]+\.[A-Za-z][A-Za-z0-9]*)"#)
            .unwrap()
    });
    static PATH: LazyLock<regex::Regex> = LazyLock::new(|| {
        regex::Regex::new(r"([\w-]+(?:[/\\][\w.-]+)*\.(?:rs|py|go|ts|tsx|js|jsx|java|cs|c|h|cc|cpp|hpp|toml|json|ya?ml|md|txt))\b")
            .unwrap()
    });
    static START_KV: LazyLock<regex::Regex> =
        LazyLock::new(|| regex::Regex::new(r"(?i)\bstart\s*[:=]\s*(\d+)").unwrap());
    static END_KV: LazyLock<regex::Regex> =
        LazyLock::new(|| regex::Regex::new(r"(?i)\bend\s*[:=]\s*(\d+)").unwrap());
    static LINES: LazyLock<regex::Regex> = LazyLock::new(|| {
        regex::Regex::new(r"(?i)\blines?\s+(\d+)(?:\s*(?:-|–|to)\s*(\d+))?").unwrap()
    });
    let num = |m: Option<regex::Match<'_>>| m.and_then(|m| m.as_str().parse::<u64>().ok());
    if let Some(c) = PATH_LOC.captures(text)
        && let Some(start) = num(c.get(2))
    {
        return (Some(c[1].to_owned()), Some(start), Some(num(c.get(3)).unwrap_or(start)));
    }
    let named = FILE_KV
        .captures(text)
        .map(|c| c[1].to_owned())
        .or_else(|| PATH.captures(text).map(|c| c[1].to_owned()));
    let (mut start, mut end) = (
        START_KV.captures(text).and_then(|c| num(c.get(1))),
        END_KV.captures(text).and_then(|c| num(c.get(1))),
    );
    if start.is_none()
        && let Some(c) = LINES.captures(text)
    {
        start = num(c.get(1));
        end = num(c.get(2)).or(start);
    }
    (named, start, end)
}

/// The location of a note that came without `file`/`start`/`end` (small models often
/// write it into the text: "src/lib.rs:6-7", "(file: src/lib.rs, start: 6, end: 7)",
/// "lines 6-7"); else the region read last.
pub fn infer_loc(text: &str, last_read: Option<&(String, u64, u64)>) -> Option<(String, u64, u64)> {
    let (named, start, end) = text_loc(text);
    let file = named.or_else(|| last_read.map(|r| r.0.clone()))?;
    match (start, last_read) {
        (Some(s), _) => Some((file, s, end.unwrap_or(s))),
        (None, Some(read)) if read.0 == file => Some((file, read.1, read.2)),
        (None, _) => Some((file, 1, 1)),
    }
}

/// Lines of a note that names `file` but no `start` (0003 §3.2), in this order: line
/// numbers in the text (unless the text puts them on another file), else the latest
/// read of that file (when it contains `end`), else `end` alone. Never line 1 by
/// default: that would turn `end` into a range from the top of the file.
pub fn infer_start(
    text: &str,
    file: &str,
    end: Option<u64>,
    file_read: Option<(u64, u64)>,
) -> (u64, u64) {
    let key = cl_tools::ledger::file_key(file);
    let (named, s, e) = text_loc(text);
    if let Some(s) = s
        && named.is_none_or(|f| cl_tools::ledger::file_key(&f) == key)
        && end.is_none_or(|end| s <= end)
    {
        return (s, end.or(e).unwrap_or(s).max(s));
    }
    if let Some((s, e)) = file_read
        && end.is_none_or(|end| (s..=e).contains(&end))
    {
        return (s, end.unwrap_or(e));
    }
    let end = end.unwrap_or(1);
    (end, end)
}

/// Whether two notes say the same thing about the same code (0003 §3.2): same file,
/// overlapping lines, and one text equals or contains the other (case and spacing
/// ignored).
pub fn same_note(a: (&str, u32, u32, &str), b: (&str, u32, u32, &str)) -> bool {
    let norm = |t: &str| t.split_whitespace().collect::<Vec<_>>().join(" ").to_lowercase();
    let (ta, tb) = (norm(a.3), norm(b.3));
    cl_tools::ledger::file_key(a.0) == cl_tools::ledger::file_key(b.0)
        && a.1 <= b.2
        && b.1 <= a.2
        && !ta.is_empty()
        && !tb.is_empty()
        && (ta.contains(&tb) || tb.contains(&ta))
}

fn denied(reason: String) -> ToolResult {
    let mut result = ToolResult::rejected(cl_tools::ErrorCode::PermissionDenied, reason.clone(), "");
    result.observation = reason;
    result
}
