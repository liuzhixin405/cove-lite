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
/// Workspace files as bytes, by path.
type FileSnapshot = Vec<(String, Vec<u8>)>;
const EXECUTE_REPLY_TOKENS: usize = 1536;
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
    /// Execute actions of the current step; action numbers count on from it.
    pub execute: u32,
    /// `execute` when the step's actions were last given a fresh allowance (a repair round
    /// of the task-named interfaces, a dropped test): the step's limit counts from there.
    pub execute_base: u32,
    /// Actions added to the step's limit because it was still making progress when the
    /// limit was reached; dropped with every fresh allowance.
    pub execute_extra: u32,
    pub verify_all_failures: u32,
}

impl Counts {
    /// Execute actions against the step's limit.
    pub fn used(&self) -> u32 {
        self.execute - self.execute_base
    }

    fn from_session(session: &Session) -> Self {
        let mut counts = Self::default();
        let step = session.state().step;
        for event in session.events().read_all().unwrap_or_default() {
            match event.kind {
                EventKind::Action if event.stage == "locate" => counts.locate += 1,
                EventKind::Action if event.stage == "execute" && event.step == step => counts.execute += 1,
                EventKind::Check
                    if event.data["scope"] == "overall" && event.data["passed"] == false =>
                {
                    counts.verify_all_failures += 1
                }
                // Markers of a repair round of the task-named interfaces and of a dropped
                // test: the first counts as a failed overall verification, both give the
                // step's actions a fresh allowance.
                EventKind::StateChange => {
                    let round = event.data.get("declared_round_failed").is_some();
                    if round {
                        counts.verify_all_failures += 1;
                    }
                    if event.step == step && (round || event.data.get("assertion_dropped").is_some()) {
                        counts.execute_base = counts.execute;
                    }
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
    /// Where a test-first stub may go, from the last RED probe that failed to compile.
    stub_hint: Option<String>,
    /// Step, workspace generation, primary RED compile diagnostic, documentation already shown.
    red_diagnostic: Option<(u32, u64, String, bool)>,
    /// rustc's single-line fixes from the last failed check, applied before the next call.
    suggestions: Vec<cl_tools::Suggestion>,
    /// The step whose acceptance test was last seen passing on the code before any
    /// implementation; a second step_done then accepts it without a RED.
    green_seen: Option<u32>,
    /// Failing behavior checks of the current step's acceptance test after its revisions
    /// ran out: the second one drops the test (it is wrong, or beyond the model).
    exhausted_failures: u32,
    /// Implementation edits refused in a row because the step's test has not failed yet.
    lock_rejections: u32,
    /// The step that added a baseline stub: its API did not exist, so a test passing on
    /// the stub checks nothing and is never accepted as "already present".
    stub_step: Option<u32>,
    /// A `done` without any usable behavior was refused once; the next one falls back
    /// to an implicit step instead of stopping in locate.
    plan_rejected: bool,
    /// The files of the last two read or change actions: what a reply that leaves out
    /// `path` most likely means, if they agree.
    recent_paths: Vec<String>,
    /// (step, files as they were when its RED was observed): the code before the
    /// implementation, against which a revised acceptance test must still fail.
    red_snapshot: Option<(u32, FileSnapshot)>,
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

/// Actions that change a file through `act_change`.
fn is_change(action: &str) -> bool {
    matches!(action, "edit" | "write" | "replace_lines" | "insert_lines")
}

/// Test-only revisions of a step's acceptance test allowed after its RED.
const MAX_TEST_REVISIONS: u32 = 2;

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
        "edit" | "write" | "replace_lines" | "insert_lines" => {
            let mut d = format!("{} {}", action.action, s("path"));
            match action.action.as_str() {
                "replace_lines" => d.push_str(&format!(
                    ":{}-{}",
                    n("start").unwrap_or(0),
                    n("end").unwrap_or(0)
                )),
                "insert_lines" => d.push_str(&format!(" after {}", n("after").unwrap_or(0))),
                _ => {}
            }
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
        let declared = crate::declared::from_request(request, workspace.root());
        if !declared.is_empty() {
            session.update(|state| state.declared = declared)?;
        }
        let analogs = crate::analog::from_request(request, workspace.root());
        if !analogs.is_empty() {
            session.update(|state| state.analogs = analogs)?;
        }
        let counts = Counts::default();
        let budget = Budget::new(cfg.window, &cfg.budget_params);
        let mut limits = Limits::for_tier(budget.tier);
        if let Some(n) = cfg.execute_actions {
            limits.execute_actions = n;
        }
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
        if let Some(n) = cfg.execute_actions {
            limits.execute_actions = n;
        }
        if was_stopped {
            let base = limits;
            let extend = |count: u32, limit: &mut u32, step: u32| {
                if count >= *limit {
                    *limit = count + step;
                }
            };
            extend(counts.locate, &mut limits.locate_actions, base.locate_actions);
            extend(counts.used(), &mut limits.execute_actions, base.execute_actions);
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
                counts.used(),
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
            stub_hint: None,
            red_diagnostic: None,
            suggestions: Vec::new(),
            green_seen: None,
            exhausted_failures: 0,
            lock_rejections: 0,
            stub_step: None,
            plan_rejected: false,
            recent_paths: Vec::new(),
            red_snapshot: None,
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
            let max_tokens = if actions.name == EXECUTE_ACTIONS.name && thinking == Some(false) {
                budget.reply_reserve.min(EXECUTE_REPLY_TOKENS)
            } else {
                budget.reply_reserve
            };
            let mut opts = CallOptions::new(max_tokens as u32, self.cfg.output_mode);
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
                        feedback: "Your last reply was cut off; no action was run. Return one \
                                   smaller action: change one site at a time with insert_lines \
                                   or replace_lines and the line numbers shown, without copying \
                                   existing code."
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
                ModelError::InvalidAction { action, errors, usage } => {
                    self.truncations = 0;
                    if let Some((valid, fixed, path)) = self.assumed_path(actions, &action, &errors) {
                        self.session.log(
                            EventKind::StateChange,
                            json!({ "path_assumed": path, "action": valid.action }),
                        )?;
                        self.feedback.push(format!(
                            "`path` was missing in your {} action; it was applied to {path}, the file of your previous action. Give `path` when you mean another file.",
                            valid.action
                        ));
                        return Ok(Reply::Action(Box::new(ActionReply {
                            text: fixed.to_string(),
                            raw: fixed,
                            action: valid,
                            usage: *usage,
                            finish_reason: None,
                            timings: None,
                            reasoning: Default::default(),
                        })));
                    }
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

    /// A reply that lacks only `path` (the flat schema cannot force it): the file of the
    /// previous read or change is what the model meant, and a retry call would cost a whole
    /// action. A read or a search-and-replace edit uses the last file (a wrong guess shows
    /// the wrong text or fails to match). A line edit needs the last two actions to agree:
    /// its numbers were shown for every file read, so a guess between files could write
    /// the wrong one.
    fn assumed_path(
        &self,
        actions: &ActionSet,
        raw: &Value,
        errors: &[cl_model::ValidationError],
    ) -> Option<(ValidatedAction, Value, String)> {
        let name = raw.get("action")?.as_str()?.trim();
        if !matches!(name, "read" | "edit" | "insert_lines" | "replace_lines")
            || errors.is_empty()
            || errors.iter().any(|e| !(e.code == "missing_param" && e.field == "path"))
        {
            return None;
        }
        // A read that also leaves out where to read would show the top of the file: not
        // what "around line 722" meant, and a wasted action.
        if name == "read" && raw.get("start").is_none_or(Value::is_null) {
            return None;
        }
        let path = match name {
            "insert_lines" | "replace_lines" => match self.recent_paths.as_slice() {
                [only] => only.clone(),
                [a, b] if a == b => b.clone(),
                _ => return None,
            },
            _ => self.recent_paths.last()?.clone(),
        };
        // A guess that cannot hold the line numbers is certainly not what the model meant
        // (it would fail with "line N does not exist" and the same reply again).
        if matches!(name, "insert_lines" | "replace_lines")
            && let Some(last) = raw.get(if name == "insert_lines" { "after" } else { "end" }).and_then(Value::as_u64)
        {
            let lines = std::fs::read_to_string(self.ws.resolve(&path).ok()?.abs()).ok()?.lines().count();
            if last > lines as u64 {
                return None;
            }
        }
        let mut fixed = raw.clone();
        fixed.as_object_mut()?.insert("path".into(), json!(path));
        let valid = actions.validate(&fixed).ok()?;
        Some((valid, fixed, path))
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
        if let (Some(code), "edit" | "write" | "replace_lines" | "insert_lines" | "shell") = (result.error_code, tool) {
            let detail = result.error_detail.clone().unwrap_or_default();
            self.session.update(|state| {
                state.push_failure("L0", &format!("{desc}: {code}"), &detail)
            })?;
        }
        Ok(())
    }

    /// Records attached facts; edit/write callers wait until the change is committed.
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
        if self.behavior_checks_enabled() {
            ctx.push_context(
                format!("In done, give ordered behaviors as [\"test_name | observable result\", ...]. \
                Use one for a single behavior, 2-3 for a change spanning core logic and integration. \
                Test the core contract before connecting the entry point. Describe the stimulus and observable result, \
                not an implementation method or field. Use a bare descriptive test function name (e.g. retries_stop_at_limit), \
                not a qualified method or module path. Reuse or add this test under the configured cargo test command: {:?}.",
                self.session.state().project.check_test), Vec::new());
        }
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

    fn behavior_checks_enabled(&self) -> bool {
        self.session.state().project.check_test.as_deref().is_some_and(cl_tools::is_cargo_test)
    }

    fn enter_execute(&mut self, files: Option<Vec<String>>, behaviors: Vec<(String, String)>) -> StageResult<()> {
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
                if !behaviors.is_empty() {
                    let template = item.clone();
                    state.plan = behaviors.into_iter().enumerate().map(|(i, (name, intent))| {
                        let mut step = template.clone();
                        step.id = i as u32 + 1;
                        step.intent = intent;
                        step.check = Some(format!("test:{name}"));
                        step.implicit = false;
                        step
                    }).collect();
                }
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
        if let Some(step) = self.session.state().current_step().filter(|s| !s.implicit) {
            ctx.push_context(format!(
                "Only implement behavior {}: {}. Add or reuse a test with an assertion proving this behavior: {}. \
                Do not work on later steps. finish or step_done runs the configured checks for this milestone.",
                step.id, step.intent, step.check.as_deref().unwrap_or_default()), Vec::new());
            if step.assertion.as_ref().and_then(|a| a.red.as_ref()).is_none() {
                ctx.push_context(
                    "TEST FIRST. Your first change must only add or revise the named #[test] function in an existing module or new test file. Put setup/imports inside it. Use assert_eq! or assert! without a custom message, checking observable results on the old implementation. Include both calls for one-shot/reset behavior. The configured tests run automatically. Only after the named assertion fails may you implement the behavior. If a method is missing, after writing the test you may add just its signature in an existing impl with body { Ok(Default::default()) }, { Default::default() }, { None } or { false } to run the test.".to_owned(),
                    Vec::new(),
                );
            }
        }
        self.ledger.reset();
        self.inject_targets(&mut ctx)?;
        if self
            .session
            .state()
            .current_step()
            .is_some_and(|s| !s.implicit && s.assertion.as_ref().and_then(|a| a.red.as_ref()).is_none())
            && let Some((file, first, last)) = self.test_module()
        {
            self.inject_regions(&mut ctx, vec![(file.clone(), last.saturating_sub(8).max(first), last)], "", self.budget.observation_share() / 12, "Test module end")?;
            ctx.push_context(
                format!("Put the new test inside the existing test module {file}:{first}-{last}: insert_lines after line {} (the line before the module's closing `}}`).", last - 1),
                Vec::new(),
            );
        }
        for feedback in std::mem::take(&mut self.carry) {
            ctx.push_feedback(feedback);
        }
        self.action_loop(&mut ctx, Stage::Execute).await
    }

    /// Target regions (0003 §3.4): each fact's `file:line` ±20 lines, plus the locations
    /// of the last failed check, injected as read (P3), plus the definitions of the types
    /// they mention.
    fn inject_targets(&mut self, ctx: &mut StepContext) -> StageResult<()> {
        let mut wanted: Vec<(String, usize, usize)> = Vec::new();
        for fact in self.fresh_code_facts() {
            if let Some(loc) = &fact.loc {
                wanted.push((loc.file.clone(), loc.start as usize, loc.end as usize));
            }
        }
        wanted.extend(self.error_sites());
        let errors = self.error_text();
        let budget = self.budget.observation_share() / 3;
        self.inject_regions(ctx, wanted, &errors, budget, "Target region")
    }

    /// After a failed check inside a step: the error sites and the definitions of the
    /// types the errors name (e.g. the struct a missing field belongs to).
    fn inject_error_context(&mut self, ctx: &mut StepContext) -> StageResult<()> {
        let sites = self.error_sites();
        let errors = self.error_text();
        let budget = self.budget.observation_share() / 6;
        self.inject_regions(ctx, sites, &errors, budget, "Error region")
    }

    /// The first `mod tests { … }` in the current step's files: (file, first, last line).
    fn test_module(&self) -> Option<(String, usize, usize)> {
        let files = self.session.state().current_step().map(|s| s.files.clone()).unwrap_or_default();
        files.into_iter().find_map(|file| {
            let resolved = self.ws.resolve(&file).ok()?;
            if !resolved.rel().ends_with(".rs") {
                return None;
            }
            let text = std::fs::read_to_string(resolved.abs()).ok()?.replace('\r', "");
            let (first, last) = crate::defs::test_module(&text)?;
            Some((resolved.rel().to_owned(), first, last))
        })
    }

    /// Whether the revised test `name` (in `revised`, the new bytes of `rel`) still fails
    /// its assertion on the files as they were when this step's RED was observed. The
    /// snapshot is written temporarily and the current files are always restored.
    async fn revised_still_red(&mut self, rel: &str, revised: &[u8], name: &str) -> StageResult<Result<(), String>> {
        let step = self.session.state().step;
        let Some((snap_step, snapshot)) = self.red_snapshot.clone() else {
            return Ok(Err("There is no record of the code before the implementation (resumed session).".into()));
        };
        if snap_step != step {
            return Ok(Err("There is no record of the code before the implementation for this step.".into()));
        }
        let Some(base) = snapshot.iter().find(|(f, _)| f == rel).map(|(_, b)| b.clone()) else {
            return Ok(Err(format!("{rel} was not part of this step when its RED was observed.")));
        };
        let Some(candidate) = crate::test_first::with_test_from(&base, revised, name) else {
            return Ok(Err(format!("`{name}` could not be put into the code from before the implementation.")));
        };
        let argv = self.session.state().project.check_test.clone().unwrap_or_default();
        // Read everything before writing anything, so a failure cannot leave a
        // half-swapped tree; restore every file even if one restore fails.
        let mut swap: Vec<(std::path::PathBuf, Vec<u8>, Vec<u8>)> = Vec::new();
        for (file, bytes) in &snapshot {
            let path = self.ws.resolve(file).map_err(|e| StageError::Fatal(e.to_string()))?.abs().to_path_buf();
            let Ok(now) = std::fs::read(&path) else {
                return Ok(Err(format!("{file} cannot be read now, so the revision cannot be checked.")));
            };
            let probe = if file == rel { candidate.as_bytes().to_vec() } else { bytes.clone() };
            swap.push((path, now, probe));
        }
        let mut write_error = None;
        for (path, _, probe) in &swap {
            if let Err(e) = std::fs::write(path, probe) {
                write_error = Some(format!("cannot write {}: {e}", path.display()));
                break;
            }
        }
        let outcome = match write_error {
            None => Some(self.run_check(&argv, false, "red", name).await),
            Some(_) => None,
        };
        let mut restore_errors = Vec::new();
        for (path, now, _) in &swap {
            if let Err(e) = std::fs::write(path, now) {
                restore_errors.push(format!("{}: {e}", path.display()));
            }
        }
        if !restore_errors.is_empty() {
            return Err(StageError::Fatal(format!("cannot restore files after the revision probe: {}", restore_errors.join("; "))));
        }
        let Some(outcome) = outcome else {
            return Ok(Err(write_error.unwrap_or_default()));
        };
        Ok(match outcome? {
            Ok(outcome) if outcome.assertion_failures.iter().filter(|n| n.rsplit("::").next() == Some(name)).count() == 1 => Ok(()),
            Ok(_) => Err(format!("The revised `{name}` does not fail its assertion on the code from before your implementation, so it no longer tells the old behavior from the new one.")),
            Err(message) => Err(message),
        })
    }

    /// Applies rustc's single-line suggestions from the last failed check (E0308 char
    /// literals, a missing `mut` …) to files changed in this step, when the line still
    /// reads as rustc printed it and the file still parses. Written like any change.
    fn apply_suggestions(&mut self, ctx: &mut StepContext) -> StageResult<()> {
        let suggestions = std::mem::take(&mut self.suggestions);
        let state = self.session.state();
        let changed: Vec<String> = state
            .changes
            .iter()
            .filter(|c| c.step == state.step)
            .map(|c| cl_tools::ledger::file_key(&c.file))
            .collect();
        let mut files: Vec<String> = Vec::new();
        for s in &suggestions {
            if !files.contains(&s.file) {
                files.push(s.file.clone());
            }
        }
        for file in files {
            let Ok(resolved) = self.ws.resolve(&file) else { continue };
            if !changed.contains(&cl_tools::ledger::file_key(resolved.rel())) {
                continue;
            }
            let Ok(before) = std::fs::read(resolved.abs()) else { continue };
            let text = String::from_utf8_lossy(&before).into_owned();
            let mut lines: Vec<String> = text.split_inclusive('\n').map(str::to_owned).collect();
            let mut applied: Vec<usize> = Vec::new();
            for s in suggestions.iter().filter(|s| s.file == file) {
                let Some(line) = lines.get_mut(s.line - 1) else { continue };
                let body = line.trim_end_matches(['\r', '\n']);
                if body != s.old || applied.contains(&s.line) {
                    continue;
                }
                let ending = line[body.len()..].to_owned();
                *line = format!("{}{ending}", s.new);
                applied.push(s.line);
            }
            if applied.is_empty() {
                continue;
            }
            let after = lines.concat().into_bytes();
            if resolved.rel().ends_with(".rs") && crate::test_first::syntax_regression(&before, &after).is_some() {
                continue;
            }
            let rel = resolved.rel().to_owned();
            let op = self.session.prepare_file_op(cl_state::OpKind::Edit, &resolved, after.clone())?;
            self.session.apply(op)?;
            self.session.commit()?;
            let hash = content_hash(&after);
            let total = lines.len();
            let changes: Vec<cl_tools::LineChange> = applied
                .iter()
                .map(|&l| cl_tools::LineChange { old_first: l, old_last: l, new_first: l, new_last: l })
                .collect();
            self.ledger.on_edit(&rel, &changes, &hash, total);
            let mut shown = String::new();
            for &l in &applied {
                let (first, last) = (l.saturating_sub(2).max(1), (l + 2).min(total));
                self.ledger.mark_numbered(&rel, first, last);
                for n in first..=last {
                    shown.push_str(&format!("{n}: {}\n", lines[n - 1].trim_end_matches(['\r', '\n'])));
                }
            }
            self.epoch += 1;
            self.progress += 1;
            self.session.log(EventKind::StateChange, json!({ "compiler_suggestions_applied": rel, "lines": applied }))?;
            ctx.push_feedback(format!(
                "Applied the compiler's suggested fix in {rel} at line(s) {} (nothing else changed):\n{}",
                applied.iter().map(usize::to_string).collect::<Vec<_>>().join(", "),
                shown.trim_end()
            ));
        }
        Ok(())
    }

    /// The step's execute action limit: a step that covers several files has more places
    /// to find and change, and each change of a file costs a read of its new numbers, so it
    /// gets 5 more actions per additional file (at most 6 files more).
    fn execute_limit(&self) -> u32 {
        let extra = self
            .session
            .state()
            .current_step()
            .map_or(0, |s| s.files.len().saturating_sub(1).min(6)) as u32;
        self.limits.execute_actions + 5 * extra + self.counts.execute_extra
    }

    /// Whether a step at its action limit may go on: it made progress (a new fact, an
    /// applied change, a check result) within the last half no-progress window, so it is
    /// still moving rather than circling. The no-progress rule, the loop detector, K_fix
    /// and the task's call limit still stop a step that is not.
    fn step_still_progressing(&self) -> bool {
        let recent = (self.limits.no_progress(false) / 2).max(1);
        self.since_progress < recent
    }

    /// Whether the current step is a behavior whose test has not failed yet and is not
    /// waiting for the model's confirmation (a passing test, or one passing against a stub),
    /// with no file operation in flight: the only state in which its test can be dropped.
    fn red_phase_open(&self) -> bool {
        let state = self.session.state();
        let Some(step) = state.current_step().filter(|s| !s.implicit) else {
            return false;
        };
        state.current_op.is_none()
            && step.assertion.as_ref().is_none_or(|a| a.red.is_none())
            // A test that passes already, or against a stub, is waiting for the model's
            // second step_done (or a stronger assertion): not a test that cannot work.
            && self.green_seen != Some(step.id)
            && self.stub_step != Some(step.id)
    }

    /// Test-first is a means, not the task. A behavior whose test has not failed for the
    /// right reason within a share of the step's actions (2/5; half of that once a test was
    /// dropped before) goes on as a plain change checked by the build (see
    /// [`Self::drop_acceptance_test`]).
    fn drop_unreachable_test(&mut self, ctx: &mut StepContext) -> StageResult<()> {
        let state = self.session.state();
        let earlier = state.plan.iter().filter(|p| p.assertion.as_ref().is_some_and(|a| a.dropped.is_some())).count();
        let share = (self.limits.execute_actions * 2 / 5).max(4);
        let allowance = if earlier > 0 { (share / 2).max(3) } else { share };
        if !self.red_phase_open() || self.counts.used() < allowance {
            return Ok(());
        }
        let used = self.counts.used();
        self.drop_acceptance_test(
            ctx,
            "never_red",
            &format!("could not be made to fail within {used} actions"),
        )
    }

    /// Removes the current step's acceptance test and lets the step go on as a plain change
    /// checked by the build: the test cannot be trusted either way (it never failed, or it
    /// kept failing after the implementation was finished), and left in the file it would
    /// break every later check. The model keeps its context and gets the step's actions
    /// counted afresh; the summary names the test and why.
    fn drop_acceptance_test(&mut self, ctx: &mut StepContext, reason: &str, what: &str) -> StageResult<()> {
        let state = self.session.state();
        let Some(step) = state.current_step().filter(|s| !s.implicit) else {
            return Ok(());
        };
        let (step_id, intent) = (step.id, step.intent.clone());
        let name = step.check.as_deref().and_then(|c| c.strip_prefix("test:")).unwrap_or("").to_owned();
        let file = step.assertion.as_ref().map(|a| a.file.clone()).filter(|f| !f.is_empty());
        let mut removed = None;
        if let Some(file) = file
            && let Ok(resolved) = self.ws.resolve(&file)
            && let Ok(bytes) = std::fs::read(resolved.abs())
            && let Some((new, from, last)) = crate::test_first::remove_test(&bytes, &name)
        {
            let hash = content_hash(&new);
            let total = String::from_utf8_lossy(&new).lines().count();
            let op = self.session.prepare_file_op(cl_state::OpKind::Edit, &resolved, new)?;
            self.session.apply(op)?;
            self.session.commit()?;
            // The lines below the removed test moved up; the ones above keep their numbers.
            if !self.ledger.regions(resolved.rel()).is_empty() {
                self.ledger.on_edit(
                    resolved.rel(),
                    &[cl_tools::ledger::Change { old_first: from, old_last: last, new_first: from, new_last: from - 1 }],
                    &hash,
                    total,
                );
            }
            self.epoch += 1;
            removed = Some(file);
        }
        let used = self.counts.used();
        self.session.update(|state| {
            let build = state.project.check_build.as_ref().is_some_and(|a| !a.is_empty());
            let test = state.project.check_test.as_ref().is_some_and(|a| !a.is_empty());
            if let Some(item) = state.plan.iter_mut().find(|p| p.id == step_id) {
                item.implicit = true;
                item.attempts = 0;
                item.check = if build { Some("build".into()) } else if test { Some("test:".into()) } else { None };
                let evidence = item.assertion.get_or_insert_with(|| cl_state::AssertionEvidence {
                    file: String::new(),
                    fingerprint: String::new(),
                    red: None,
                    revisions: 0,
                    no_red: false,
                    dropped: None,
                });
                evidence.dropped = Some(cl_state::DroppedTest { name: name.clone(), reason: reason.to_owned() });
            }
        })?;
        self.session.log(
            EventKind::StateChange,
            json!({ "assertion_dropped": name, "reason": reason, "actions": used, "removed_from": removed }),
        )?;
        ctx.push_feedback(format!(
            "The acceptance test `{name}` {what}, so test-first no longer applies to this behavior (ignore the earlier TEST FIRST rule){}. Implement or finish only behavior {step_id} now: {intent}. The build check verifies this step, and the user will be told that it has no acceptance test.",
            removed.map(|f| format!("; the test was removed from {f}")).unwrap_or_default()
        ));
        self.ui.say(Say::Warn, &format!("acceptance test {name} dropped ({reason})"));
        self.stub_hint = None;
        self.red_diagnostic = None;
        self.red_snapshot = None;
        self.green_seen = None;
        self.stub_step = None;
        self.exhausted_failures = 0;
        self.lock_rejections = 0;
        self.last_errors.clear();
        self.last_failure = None;
        self.suggestions.clear();
        self.counts.execute_base = self.counts.execute;
        self.counts.execute_extra = 0;
        Ok(())
    }

    fn error_sites(&self) -> Vec<(String, usize, usize)> {
        self.last_errors
            .iter()
            .filter_map(|error| {
                let (file, line) = (error.file.as_ref()?, error.line?);
                let resolved = self.ws.resolve(file).ok()?;
                resolved
                    .abs()
                    .is_file()
                    .then(|| (resolved.rel().to_owned(), line, line))
            })
            .collect()
    }

    fn error_text(&self) -> String {
        self.last_errors
            .iter()
            .map(|e| e.message.as_str())
            .collect::<Vec<_>>()
            .join("\n")
    }

    /// Injects `wanted` (each ±20 lines) and the definitions of the types named in those
    /// lines or in `mentions`, found in the same files or the current step's files.
    /// Definitions go first; a region over the remaining `budget` is cut, not dropped.
    fn inject_regions(
        &mut self,
        ctx: &mut StepContext,
        wanted: Vec<(String, usize, usize)>,
        mentions: &str,
        budget: usize,
        label: &str,
    ) -> StageResult<()> {
        let mut files: Vec<String> = Vec::new();
        for (file, _, _) in &wanted {
            if !files.contains(file) {
                files.push(file.clone());
            }
        }
        let mut def_files = files.clone();
        for file in self.session.state().current_step().map(|s| s.files.clone()).unwrap_or_default() {
            if let Ok(resolved) = self.ws.resolve(&file)
                && resolved.abs().is_file()
                && !def_files.contains(&resolved.rel().to_owned())
            {
                def_files.push(resolved.rel().to_owned());
            }
        }
        let mut contents: HashMap<String, (String, String)> = HashMap::new();
        for file in &def_files {
            if let Ok(resolved) = self.ws.resolve(file)
                && let Ok(bytes) = std::fs::read(resolved.abs())
            {
                let text = String::from_utf8_lossy(&bytes).replace('\r', "");
                contents.insert(file.clone(), (content_hash(&bytes), text));
            }
        }
        // (file, start, end, is_definition)
        let mut regions: Vec<(String, usize, usize, bool)> = Vec::new();
        let mut seen_text = mentions.to_owned();
        for (file, s, e) in &wanted {
            let Some((_, text)) = contents.get(file) else { continue };
            let lines: Vec<&str> = text.lines().collect();
            if lines.is_empty() {
                continue;
            }
            let start = s.saturating_sub(20).max(1);
            let end = (e + 20).min(lines.len()).max(start).min(start + 119);
            if start <= lines.len() {
                let a = (*s).clamp(1, lines.len());
                let b = (*e).clamp(a, lines.len());
                seen_text.push('\n');
                seen_text.push_str(&lines[a - 1..b].join("\n"));
                regions.push((file.clone(), start, end, false));
            }
        }
        let names = crate::defs::type_names(&seen_text);
        let mut defs = 0;
        for file in &def_files {
            let Some((_, text)) = contents.get(file) else { continue };
            for (_, start, end) in crate::defs::find_definitions(text, &names) {
                let covered = regions.iter().any(|(f, s, e, _)| f == file && *s <= start && end <= *e);
                if !covered && defs < 6 {
                    regions.push((file.clone(), start, end, true));
                    defs += 1;
                }
            }
        }
        // Merge per file, keeping whether a merged range holds a definition; those first.
        let mut blocks: Vec<(String, usize, usize, bool)> = Vec::new();
        for file in &def_files {
            let Some((_, text)) = contents.get(file) else { continue };
            let total = text.lines().count();
            let mut ranges: Vec<(usize, usize, bool)> = regions
                .iter()
                .filter(|(f, _, _, _)| f == file)
                .map(|(_, s, e, def)| (*s, (*e).min(total), *def))
                .filter(|(s, e, _)| s <= e)
                .collect();
            ranges.sort_unstable();
            let mut merged: Vec<(usize, usize, bool)> = Vec::new();
            for (s, e, def) in ranges {
                match merged.last_mut() {
                    Some(last) if s <= last.1 + 1 => {
                        last.1 = last.1.max(e);
                        last.2 |= def;
                    }
                    _ => merged.push((s, e, def)),
                }
            }
            blocks.extend(merged.into_iter().map(|(s, e, def)| (file.clone(), s, e, def)));
        }
        blocks.sort_by_key(|(_, _, _, def)| !*def);
        let est = self.estimator;
        let mut left = budget;
        for (file, start, end, _) in blocks {
            let Some((hash, text)) = contents.get(&file) else { continue };
            let lines: Vec<&str> = text.lines().collect();
            {
                let head = |end: usize| {
                    format!("{label} {file}:{start}-{end} (line numbers are not part of the file):\n")
                };
                let mut body = String::new();
                let mut shown = start - 1;
                for (i, line) in lines[start - 1..end].iter().enumerate() {
                    let row = format!(
                        "{}: {}\n",
                        start + i,
                        cl_infra::text::clip_counted(line, 300)
                    );
                    if est.estimate(&head(start + i)) + est.estimate(&body) + est.estimate(&row) > left {
                        break;
                    }
                    body.push_str(&row);
                    shown = start + i;
                }
                if shown < start {
                    continue;
                }
                let text = format!("{}{body}", head(shown));
                left = left.saturating_sub(est.estimate(&text));
                ctx.push_context(
                    text.trim_end().to_owned(),
                    vec![format!("[{label} {file}:{start}-{shown} omitted for space; read it.]")],
                );
                self.ledger.record_injected(&file, start, shown, hash);
                self.track
                    .read(&file, hash, &(start..=shown).collect::<Vec<_>>());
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
            if !locate && !self.suggestions.is_empty() && self.session.state().current_op.is_none() {
                self.apply_suggestions(ctx)?;
            }
            if !locate {
                self.drop_unreachable_test(ctx)?;
            }
            let (used, limit) = if locate {
                (self.counts.locate, self.limits.locate_actions)
            } else {
                (self.counts.used(), self.execute_limit())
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
                    if self.behavior_checks_enabled() {
                        self.session.log(EventKind::StateChange, json!({ "behavior_plan": "skipped", "reason": "locate action limit" }))?;
                    }
                    self.enter_execute(None, Vec::new())?;
                    return Ok(Flow::Next(Stage::Execute));
                }
                if self.step_still_progressing() {
                    let more = self.limits.execute_actions;
                    self.counts.execute_extra += more;
                    self.ui.say(
                        Say::Warn,
                        &format!("execute reached {limit} actions but is still making progress; allowing {more} more"),
                    );
                    self.session.log(
                        EventKind::StateChange,
                        json!({ "action_limit_extended": more, "used": used, "since_progress": self.since_progress }),
                    )?;
                    continue;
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
            let no = if locate { self.counts.locate } else { self.counts.execute } + 1;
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
        let name = action.action.as_str();
        if !is_change(name) {
            self.apply_notes(ctx, action)?;
        }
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
        if matches!(name, "read" | "edit" | "write" | "insert_lines" | "replace_lines")
            && let Some(path) = action.str("path")
        {
            self.recent_paths.push(path.to_owned());
            if self.recent_paths.len() > 2 {
                self.recent_paths.remove(0);
            }
        }
        match self.loops.observe(action, read_only, token) {
            Repeat::Stop => {
                // A behavior step whose test never failed and in which the model now repeats
                // itself: drop the test and let it start afresh instead of stopping the task.
                if self.red_phase_open() {
                    self.drop_acceptance_test(
                        ctx,
                        "never_red",
                        &format!("was never made to fail, and `{desc}` was repeated four times"),
                    )?;
                    self.loops.reset();
                    let result = ToolResult::ok(
                        "[Repeated action: not run; test-first was dropped for this behavior, so choose your next action afresh]",
                    );
                    self.observe(ctx, no, &desc, name, &result, json!({ "repeated": true }))?;
                    return Ok(None);
                }
                return Ok(Some(Flow::Stop(StopReason::Loop, desc)));
            }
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
                let mut behaviors = Vec::new();
                if self.behavior_checks_enabled() {
                    let entries: Vec<String> = action.params.get("behaviors").and_then(Value::as_array)
                        .map(|a| a.iter().filter_map(Value::as_str).map(str::to_owned).collect())
                        .unwrap_or_default();
                    match crate::defs::normalize_behaviors(&entries) {
                        Some(mut list) => {
                            let sources: Vec<String> = files.iter()
                                .filter_map(|f| self.ws.resolve(f).ok())
                                .filter_map(|r| std::fs::read_to_string(r.abs()).ok())
                                .collect();
                            crate::defs::avoid_fn_collisions(&mut list, &sources);
                            let given: Vec<&str> = entries.iter().map(|e| e.split('|').next().unwrap_or("").trim()).collect();
                            if list.iter().zip(&given).any(|((name, _), g)| name != g) {
                                let names: Vec<String> = list.iter().map(|(n, i)| format!("`{n}` ({i})")).collect();
                                self.carry.push(format!(
                                    "Behavior test names were normalized to bare test function names: {}. Use exactly these names for the #[test] functions.",
                                    names.join("; ")
                                ));
                            }
                            behaviors = list;
                        }
                        None if !self.plan_rejected => {
                            self.plan_rejected = true;
                            let result = ToolResult::rejected(cl_tools::ErrorCode::InvalidArgs,
                                "Missing or invalid behavior plan", "Give 1-3 distinct `test_name | stimulus and observable result` strings in done.behaviors, in dependency order. Use a bare test function name, not a module or method path.");
                            self.observe(ctx, no, &desc, "done", &result, Value::Null)?;
                            return Ok(None);
                        }
                        None => {
                            self.session.log(EventKind::StateChange, json!({ "behavior_plan": "skipped" }))?;
                        }
                    }
                }
                self.enter_execute((!files.is_empty()).then_some(files), behaviors)?;
                return Ok(Some(Flow::Next(Stage::Execute)));
            }
            "edit" | "write" | "replace_lines" | "insert_lines" => {
                let epoch = self.epoch;
                let flow = self.act_change(ctx, action, no, &desc).await?;
                if flow.is_none() && epoch == self.epoch
                    && self.red_diagnostic.as_ref().is_some_and(|(step, at, _, shown)| {
                        *step == self.session.state().step && *at == epoch && !shown
                    })
                {
                    return self.probe_assertion(ctx).await;
                }
                return Ok(flow);
            }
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
                return Ok(match self.check_for_completion(ctx, requested).await? {
                    Verdict::Passed | Verdict::NoCheck => {
                        Some(self.advance_step()?)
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
            if self.session.state().current_step().is_some_and(|s| !s.implicit) {
                let result = denied("Behavior steps require tracked edit/write actions; a shell mutation cannot verify that the acceptance test is unchanged.".to_owned());
                self.observe(ctx, no, desc, "shell", &result, Value::Null)?;
                return Ok(());
            }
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
            let content = || {
                action
                    .params
                    .get("content")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_owned()
            };
            let line = |name: &str| {
                action.params.get(name).and_then(Value::as_u64).unwrap_or(0) as usize
            };
            if tool == "replace_lines" || tool == "insert_lines" {
                let target = if tool == "replace_lines" {
                    cl_tools::LineTarget::Replace {
                        start: line("start"),
                        end: line("end"),
                    }
                } else {
                    cl_tools::LineTarget::InsertAfter {
                        after: line("after"),
                    }
                };
                let args = cl_tools::LineEditArgs {
                    path,
                    target,
                    text: content(),
                    options: options.clone(),
                };
                cl_tools::plan_lines(&tctx, &self.ledger, &args)
                    .map(|p| Planned::Edit(Box::new(p)))
            } else if tool == "edit" {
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
                    content: content(),
                    options: options.clone(),
                };
                plan_write(&tctx, &args).map(|p| Planned::Write(Box::new(p)))
            }
        };
        let planned = match planned {
            Ok(planned) => planned,
            Err(mut result) => {
                // A line edit on lines whose numbers were not shown: show them now (with
                // numbers valid for the current content) so the same change can be resubmitted.
                if matches!(tool.as_str(), "replace_lines" | "insert_lines")
                    && result.error_code == Some(cl_tools::ErrorCode::NotRead)
                {
                    let n = |name: &str| action.params.get(name).and_then(Value::as_u64).unwrap_or(0) as usize;
                    let (first, last) = if tool == "replace_lines" {
                        (n("start"), n("end").max(n("start")))
                    } else {
                        (n("after"), n("after") + 1)
                    };
                    let start = first.saturating_sub(2).max(1);
                    let lines = (last + 2).saturating_sub(start) + 1;
                    let est = self.estimator;
                    let cost = move |s: &str| est.estimate(s);
                    let tctx = ToolContext {
                        workspace: &self.ws,
                        limits: self.tool_limits(),
                        cost: &cost,
                    };
                    let shown = cl_tools::read(
                        &tctx,
                        &mut self.ledger,
                        &ReadArgs {
                            path: action.str("path").unwrap_or("").to_owned(),
                            start: Some(start),
                            lines: Some(lines.min(150)),
                        },
                    );
                    if !shown.is_error() {
                        result.observation.push_str(&format!(
                            "\nThose lines as they are now (these numbers are valid; check them and resubmit):\n{}",
                            shown.observation
                        ));
                    }
                }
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
        let (kind, path, mut bytes) = match &planned {
            Planned::Edit(p) => (cl_state::OpKind::Edit, p.path.clone(), p.new_bytes.clone()),
            Planned::Write(p) => (cl_state::OpKind::Write, p.path.clone(), p.new_bytes.clone()),
        };
        let mut planned = planned;
        let mut adjusted = None;
        // A balanced replacement whose range also took the closing lines of an enclosing
        // block: keep those lines when that makes the file parse again.
        if tool == "replace_lines"
            && rel.ends_with(".rs")
            && let Ok(before) = std::fs::read(path.abs())
            && crate::test_first::syntax_regression(&before, &bytes).is_some()
        {
            let n = |name: &str| action.params.get(name).and_then(Value::as_u64).unwrap_or(0) as usize;
            let (start, end) = (n("start"), n("end"));
            let text = String::from_utf8_lossy(&before).replace('\r', "");
            let content = action.str("content").unwrap_or("").to_owned();
            // Candidates, in order: lines copied unchanged but with an escaping layer lost,
            // restored from the file; the range grown over lines the new text repeats;
            // that range without trailing lines that only close an enclosing block; and,
            // only when nothing repeats, the original range without such lines.
            let lines: Vec<&str> = text.lines().collect();
            let old_range = if start >= 1 && start <= end && end <= lines.len() { lines[start - 1..end].join("\n") } else { String::new() };
            let mut candidates: Vec<(usize, usize, String, &str)> = Vec::new();
            if let Some(restored) = crate::defs::restore_escapes(&old_range, &content) {
                candidates.push((start, end, restored, "lines you copied from the file had lost a `\\` escape and were restored as in the file"));
            }
            match crate::defs::align_range(&text, start, end, &content) {
                Some((s, e)) => {
                    candidates.push((s, e, content.clone(), "your text repeated the lines around the range"));
                    if let Some(e2) = crate::defs::trailing_outer_closers(&text, s, e) {
                        candidates.push((s, e2, content.clone(), "your text repeated the lines around the range, and the range took the closing lines of an enclosing block"));
                    }
                }
                None => {
                    if let Some(e2) = crate::defs::trailing_outer_closers(&text, start, end) {
                        candidates.push((start, e2, content.clone(), "the range took the closing lines of an enclosing block"));
                    }
                }
            }
            let est = self.estimator;
            let cost = move |s: &str| est.estimate(s);
            let tctx = ToolContext {
                workspace: &self.ws,
                limits: self.tool_limits(),
                cost: &cost,
            };
            for (s, e, text, why) in candidates {
                let args = cl_tools::LineEditArgs {
                    path: rel.clone(),
                    target: cl_tools::LineTarget::Replace { start: s, end: e },
                    text,
                    options: options.clone(),
                };
                // Lines added by alignment are repeated verbatim in the new text: they
                // stay as they are, so they need not have been shown.
                let mut ledger = self.ledger.clone();
                if s < start {
                    ledger.mark_numbered(&rel, s, start - 1);
                }
                if e > end {
                    ledger.mark_numbered(&rel, end + 1, e);
                }
                if let Ok(plan) = cl_tools::plan_lines(&tctx, &ledger, &args)
                    && crate::test_first::syntax_regression(&before, &plan.new_bytes).is_none()
                {
                    bytes = plan.new_bytes.clone();
                    planned = Planned::Edit(Box::new(plan));
                    adjusted = Some(if (s, e) == (start, end) {
                        format!("Your change was applied with a correction: {why}. Check the result below.")
                    } else {
                        format!("Range adjusted from {start}-{end} to {s}-{e}: {why}. Check the result below.")
                    });
                    break;
                }
            }
        }
        if let Planned::Edit(p) = &planned
            && p.rel.ends_with(".rs")
            && let Ok(before) = std::fs::read(p.path.abs())
            && let Some(error) = crate::test_first::syntax_regression(&before, &bytes)
        {
            let changes: Vec<_> = p
                .changes
                .iter()
                .map(|c| (c.old_first, c.old_last, c.new_first, c.new_last))
                .collect();
            let hint = crate::defs::delimiter_hint(
                &String::from_utf8_lossy(&before).replace('\r', ""),
                &String::from_utf8_lossy(&bytes).replace('\r', ""),
                &changes,
            );
            let result = ToolResult::rejected(
                cl_tools::ErrorCode::InvalidArgs,
                format!(
                    "This change would break the Rust syntax of {rel}; nothing was written.\n{}{error}",
                    hint.map(|h| format!("{h}\nParser: ")).unwrap_or_default()
                ),
                "Fix the delimiters or position of your new text against the surrounding lines, then resubmit the whole change.",
            );
            self.observe(ctx, no, desc, &tool, &result, Value::Null)?;
            return Ok(None);
        }
        let mut pending = None;
        let mut revision = None;
        let mut stub_step = None;
        if let Some(step) = self.session.state().current_step().filter(|s| !s.implicit) {
            let name = step.check.as_deref().and_then(|c| c.strip_prefix("test:"))
                .ok_or_else(|| StageError::Fatal("behavior has no acceptance test".into()))?;
            // (is the current step's own test, its revisions so far)
            let mut locked: Option<(bool, u32)> = None;
            for item in &self.session.state().plan {
                if let Some(a) = &item.assertion && a.dropped.is_none() && a.red.is_some() && a.file == rel
                    && !crate::test_first::unchanged(&bytes, item.check.as_deref().unwrap_or("").trim_start_matches("test:"), &a.fingerprint)
                {
                    locked = Some((item.id == step.id, a.revisions));
                    break;
                }
            }
            let name = name.to_owned();
            if let Some((own, revisions)) = locked {
                // The current step's own test may be revised alone (it can be wrong), if
                // the revision still fails on the code from before the implementation.
                let test_only = match (&planned, own && revisions < MAX_TEST_REVISIONS) {
                    (Planned::Edit(_), true) => std::fs::read(path.abs()).ok()
                        .and_then(|before| crate::test_first::test_only(&before, &bytes, &name).ok()),
                    _ => None,
                };
                let why = match test_only {
                    Some(fingerprint) => match self.revised_still_red(&rel, &bytes, &name).await? {
                        Ok(()) => {
                            revision = Some(fingerprint);
                            None
                        }
                        Err(why) => Some(why),
                    },
                    None if own && revisions >= MAX_TEST_REVISIONS => Some(format!("`{name}` was already revised {revisions} times.")),
                    None => Some("Edit the implementation only.".to_owned()),
                };
                if let Some(why) = why {
                    let result = ToolResult::rejected(cl_tools::ErrorCode::InvalidArgs,
                        format!("This change alters a previously observed failing test or makes its file unparsable. {why}"),
                        format!("Edit the implementation only. If this step's own test `{name}` contradicts the task, revise only that test function in a separate change; the revision must still fail on the code from before your implementation."));
                    self.observe(ctx, no, desc, &tool, &result, Value::Null)?;
                    return Ok(None);
                }
            }
            let step = self.session.state().current_step().filter(|s| !s.implicit).expect("current behavior");
            let name = name.as_str();
            if step.assertion.as_ref().and_then(|a| a.red.as_ref()).is_none() {
                let before = match &planned {
                    Planned::Write(_) => Vec::new(),
                    Planned::Edit(_) => std::fs::read(path.abs()).map_err(|e| StageError::Fatal(format!("cannot inspect {rel}: {e}")))?,
                };
                pending = match crate::test_first::test_only(&before, &bytes, name) {
                    Ok(fingerprint) if step.assertion.as_ref().is_none_or(|a| a.file == rel) => {
                        Some(cl_state::AssertionEvidence { file: rel.clone(), fingerprint, red: None, revisions: 0, no_red: false, dropped: None })
                    }
                    Err(_) if step.assertion.is_some() && crate::test_first::baseline_stub(&before, &bytes) => {
                        stub_step = Some(step.id);
                        step.assertion.clone()
                    }
                    result => {
                        let reason = result.err().unwrap_or_else(|| "Revise the original acceptance test file.".into());
                        let place = self.test_module().map(|(file, first, last)| format!(
                            " The test module is {file}:{first}-{last}; add the test with insert_lines after line {} (read it first if those numbers are not shown).", last - 1
                        )).unwrap_or_default();
                        let place = match (&self.stub_hint, step.assertion.is_some()) {
                            (Some(stub), true) => stub.clone(),
                            _ => place,
                        };
                        let rejection = ToolResult::rejected(cl_tools::ErrorCode::InvalidArgs, format!("{reason}{place}"),
                            "Test first: edit only the named #[test] function. Implementation is locked until its assertion fails.");
                        self.observe(ctx, no, desc, &tool, &rejection, Value::Null)?;
                        // Twice in a row the model went for the implementation before any failing
                        // run: its intent is clear and the gate has only produced rejections.
                        self.lock_rejections += 1;
                        if self.lock_rejections >= 2 && self.red_phase_open() {
                            self.drop_acceptance_test(
                                ctx,
                                "never_red",
                                "was never made to fail, and you edited the implementation twice before it did",
                            )?;
                        }
                        return Ok(None);
                    }
                };
                if pending.is_some() {
                    self.lock_rejections = 0;
                }
            }
        }
        let op = self.session.prepare_file_op(kind, &path, bytes)?;
        self.session.apply(op)?;
        let (result, extra) = match &planned {
            Planned::Edit(p) => {
                cl_tools::edit::on_applied(&mut self.ledger, p, &p.after_hash);
                let matched = match p.match_kind {
                    cl_tools::MatchKind::Exact => "exact",
                    cl_tools::MatchKind::WhitespaceInsensitive { .. } => "whitespace",
                    cl_tools::MatchKind::Lines => "lines",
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
        if let Some(note) = adjusted {
            ctx.push_feedback(note);
        }
        if let Some(fingerprint) = revision {
            let (name, revisions) = self.session.update(|state| {
                let step = state.step;
                let item = state.plan.iter_mut().find(|p| p.id == step).expect("current behavior");
                let name = item.check.clone().unwrap_or_default();
                let a = item.assertion.as_mut().expect("revised assertion");
                a.fingerprint = fingerprint;
                a.revisions += 1;
                (name, a.revisions)
            })?;
            self.session.log(EventKind::StateChange, json!({ "assertion_revised": name, "revisions": revisions }))?;
            ctx.push_feedback(format!(
                "Acceptance test revised after its RED ({revisions} of {MAX_TEST_REVISIONS}); the user will be told. The revised test must pass to finish this step."
            ));
        }
        if let Some(evidence) = pending {
            if stub_step.is_some() {
                self.stub_step = stub_step;
            }
            self.session.commit()?;
            self.session.update(|state| {
                let step = state.step;
                state.plan.iter_mut().find(|p| p.id == step).expect("current behavior").assertion = Some(evidence);
            })?;
            self.apply_notes(ctx, action)?;
            return self.probe_assertion(ctx).await;
        }
        let Some(kind) = options.verify else {
            self.session.commit()?;
            self.apply_notes(ctx, action)?;
            return Ok(None);
        };
        let verdict = if options.finish {
            self.check_for_completion(ctx, Some(kind)).await?
        } else {
            self.step_check(ctx, Some(kind), false).await?
        };
        self.session.commit()?;
        self.apply_notes(ctx, action)?;
        Ok(match verdict {
            Verdict::Passed if options.finish => {
                Some(self.advance_step()?)
            }
            Verdict::Passed => {
                ctx.push_feedback(
                    "Continue with the next change, or call step_done when everything is done.",
                );
                None
            }
            Verdict::NoCheck if options.finish => {
                Some(self.advance_step()?)
            }
            Verdict::NoCheck => None,
            Verdict::Failed => None,
            Verdict::Stop(reason, detail) => Some(Flow::Stop(reason, detail)),
        })
    }

    // ---------------------------------------------------------------- verification

    async fn probe_assertion(&mut self, ctx: &mut StepContext) -> StageResult<Option<Flow>> {
        let state = self.session.state();
        let step = state.current_step().expect("current behavior");
        let evidence = step.assertion.as_ref().expect("assertion checkpoint");
        let name = step.check.as_deref().expect("behavior check").trim_start_matches("test:");
        let argv = state.project.check_test.clone().ok_or_else(|| StageError::Fatal("missing behavior test command".into()))?;
        let name = name.to_owned();
        let evidence_file = evidence.file.clone();
        let path = self.ws.resolve(&evidence.file).map_err(|e| StageError::Fatal(e.to_string()))?;
        let bytes = std::fs::read(path.abs()).map_err(|e| StageError::Fatal(format!("cannot read acceptance test: {e}")))?;
        if !crate::test_first::unchanged(&bytes, &name, &evidence.fingerprint) {
            ctx.push_feedback("The acceptance test has changed since the checkpoint. Revise it with a test-only edit before retrying.");
            return Ok(None);
        }
        let outcome = match self.run_check(&argv, false, "red", &name).await? {
            Ok(outcome) => outcome,
            Err(message) => return Ok(Some(Flow::Stop(StopReason::CheckUnrunnable, message))),
        };
        let mut failed = outcome.assertion_failures.iter().filter(|n| n.rsplit("::").next() == Some(&name));
        let mut green = outcome.passed_tests.iter().filter(|n| n.rsplit("::").next() == Some(&name));
        let green = match (green.next(), green.next()) {
            (Some(full), None) => Some(full.clone()),
            _ => None,
        };
        let step_id = self.session.state().step;
        let diagnostic = outcome.errors.iter().find_map(|error| {
            let code = error.message.strip_prefix("error[")?.split_once(']')?.0;
            (code.len() == 5 && code.starts_with('E') && code[1..].bytes().all(|b| b.is_ascii_digit()))
                .then(|| (code.to_owned(), error))
        });
        let mut recovery = String::new();
        if let Some((code, error)) = diagnostic {
            let key = error.render();
            let previous = self.red_diagnostic.as_ref().filter(|(step, _, msg, _)| *step == step_id && msg == &key);
            if previous.is_some_and(|(_, epoch, _, explained)| *explained && *epoch == self.epoch) {
                return Ok(Some(Flow::Stop(StopReason::NoProgress, format!("Same RED compile error on unchanged files after local evidence was offered: {key}"))));
            }
            let retry = previous.is_some();
            self.red_diagnostic = Some((step_id, self.epoch, key, retry));
            if retry {
                use cl_infra::process::{RunOptions, run_command};
                let mut command = tokio::process::Command::new("rustc");
                command.args(["--explain", &code]);
                let text = match run_command(command, RunOptions::new(std::time::Duration::from_secs(5)), self.cancel.clone()).await {
                    Ok(out) if out.code == Some(0) && !out.timed_out => out.stdout.chars().take(1000).collect(),
                    Ok(out) => format!("unavailable (status {:?}, timeout={}): {}", out.code, out.timed_out, out.stderr.chars().take(160).collect::<String>()),
                    Err(cl_infra::Error::Cancelled) => return Err(StageError::Interrupted),
                    Err(e) => format!("unavailable: {e}"),
                };
                self.session.log(EventKind::Escalation, json!({"red_evidence":"rustc_explain","code":code}))?;
                recovery = format!("Local rustc --explain {code} (same diagnostic):\n{text}\nRevise the failing test setup before retrying.");
            } else {
                let hints = crate::test_first::constructor_hints(&bytes, &error.message, &evidence_file);
                if !hints.is_empty() {
                    self.session.log(EventKind::Escalation, json!({"red_evidence":"workspace_constructors","file":evidence_file,"code":code}))?;
                    recovery = format!("{}\nRead the existing constructor and its callers. Revise only the setup in the existing `{name}` test, not the production type.", hints.join("\n"));
                }
            }
        } else {
            self.red_diagnostic = None;
        }
        if let Some(full) = green.filter(|_| failed.clone().next().is_none()) {
            // Not a test that shows the behavior exists: one that asserts nothing (seen when
            // a test that would not compile was turned into assert!(true) to get past the gate).
            if crate::test_first::vacuous(&bytes, &name) {
                ctx.push_feedback(format!(
                    "`{full}` passes because its assertions cannot fail (assert!(true) or a value compared with itself). Assert the observable result of the behavior, in a way that fails on the current code."
                ));
                return Ok(None);
            }
            if self.stub_step == Some(step_id) {
                ctx.push_feedback(format!(
                    "`{full}` passes against the stub that only returns a default value, so it does not check the behavior. Strengthen its assertions (expected values, the one-shot/reset sequence) until it fails on the stub; do not implement yet."
                ));
                return Ok(None);
            }
            if self.green_seen == Some(step_id) {
                // Asked twice: the behavior already exists (e.g. a tests-only task).
                self.session.update(|state| {
                    let step = state.step;
                    let a = state.plan.iter_mut().find(|p| p.id == step).and_then(|p| p.assertion.as_mut())
                        .expect("assertion checkpoint");
                    a.red = Some(full.clone());
                    a.no_red = true;
                })?;
                self.session.log(EventKind::StateChange, json!({ "assertion_green_without_red": full }))?;
                ctx.push_feedback(format!("Accepted: `{full}` passes on the current code, so this behavior is treated as already present (the user will be told). Finish the step if nothing else is needed."));
            } else {
                self.green_seen = Some(step_id);
                ctx.push_feedback(format!(
                    "`{full}` already passes on the current code, so it does not show that the behavior is missing. If the behavior already exists (for example the task only asks for tests), call step_done again to accept this step without a failing run; the user will be told. Otherwise strengthen the assertion so it fails until the behavior is implemented."
                ));
            }
            return Ok(None);
        }
        // Not passing any more: a test that passed once and then was edited into a failing or
        // non-compiling one is no longer waiting for the model's confirmation.
        self.green_seen = None;
        if let Some(full) = failed.next() && failed.next().is_none() {
            self.session.update(|state| {
                let step = state.step;
                state.plan.iter_mut().find(|p| p.id == step).and_then(|p| p.assertion.as_mut())
                    .expect("assertion checkpoint").red = Some(full.clone());
            })?;
            self.stub_hint = None;
            let state = self.session.state();
            let mut files = state.current_step().map(|s| s.files.clone()).unwrap_or_default();
            files.push(evidence_file.clone());
            let mut snapshot = FileSnapshot::new();
            for file in files {
                if let Ok(resolved) = self.ws.resolve(&file)
                    && let Ok(bytes) = std::fs::read(resolved.abs())
                    && !snapshot.iter().any(|(f, _)| f == resolved.rel())
                {
                    snapshot.push((resolved.rel().to_owned(), bytes));
                }
            }
            self.red_snapshot = Some((state.step, snapshot));
            ctx.push_feedback(format!("RED confirmed: {full} failed its assertion. Now implement the behavior without editing that test."));
        } else {
            let messages: Vec<String> = outcome.errors.iter().map(|e| e.message.clone()).collect();
            let mut places = Vec::new();
            let files = self.session.state().current_step().map(|s| s.files.clone()).unwrap_or_default();
            for (method, ty) in crate::test_first::missing_methods(&messages) {
                let found = files.iter().find_map(|file| {
                    let resolved = self.ws.resolve(file).ok()?;
                    let bytes = std::fs::read(resolved.abs()).ok()?;
                    let (_, first, last) = crate::test_first::inherent_impls(&bytes).into_iter().find(|(name, _, _)| *name == ty)?;
                    Some((resolved.rel().to_owned(), first, last))
                });
                if let Some((file, first, last)) = found {
                    places.push((method, ty, file, first, last));
                }
            }
            let mut hint = String::new();
            for (method, ty, file, first, last) in &places {
                hint.push_str(&format!(
                    "\nThe test does not compile because `{method}` does not exist yet. Add only a stub of `{method}` with its intended signature inside the inherent `impl {ty}` at {file}:{first}-{last} (insert_lines after line {}, before its closing `}}`), body `{{ Ok(Default::default()) }}`, `{{ Default::default() }}`, `{{ None }}` or `{{ false }}` matching the return type. Not in a trait impl, not in the test module.",
                    last - 1
                ));
            }
            for (_, _, file, _, last) in &places {
                self.inject_regions(ctx, vec![(file.clone(), last.saturating_sub(3), *last)], "", self.budget.observation_share() / 12, "Impl block end")?;
            }
            let has_hint = !recovery.is_empty() || !hint.is_empty();
            let guidance = if !recovery.is_empty() {
                recovery
            } else {
                format!("Fix the test or, for a missing API, add only a minimal baseline method stub.{hint}")
            };
            self.stub_hint = has_hint.then(|| guidance.clone());
            ctx.push_feedback(format!("RED not established: no unique assertion failure for {name}. Do not implement yet. {guidance}\n{}", outcome.feedback));
        }
        Ok(None)
    }

    fn advance_step(&mut self) -> StageResult<Flow> {
        let next = self.session.update(|state| {
            let current = state.step;
            if let Some(item) = state.plan.iter_mut().find(|p| p.id == current) {
                item.status = StepStatus::Passed;
            }
            if let Some(item) = state.plan.iter().find(|p| p.id > current) {
                state.step = item.id;
                Stage::Execute
            } else {
                Stage::VerifyAll
            }
        })?;
        if next == Stage::Execute {
            self.counts.execute = 0;
            self.counts.execute_base = 0;
            self.counts.execute_extra = 0;
            self.exhausted_failures = 0;
            self.lock_rejections = 0;
            self.last_failure = None;
            self.last_errors.clear();
        }
        Ok(Flow::Next(next))
    }

    async fn check_for_completion(&mut self, ctx: &mut StepContext, requested: Option<VerifyKind>) -> StageResult<Verdict> {
        let state = self.session.state();
        if state.current_step().is_none_or(|s| s.implicit) {
            return self.step_check(ctx, requested, false).await;
        }
        if let Some(step) = state.current_step() && step.assertion.as_ref().and_then(|a| a.red.as_ref()).is_none() {
            if step.assertion.is_some() {
                if let Some(Flow::Stop(reason, detail)) = self.probe_assertion(ctx).await? {
                    return Ok(Verdict::Stop(reason, detail));
                }
            } else {
                ctx.push_feedback("Write the named acceptance assertion first. A passing build alone cannot finish this step.");
            }
            let accepted = self.session.state().current_step()
                .and_then(|s| s.assertion.as_ref())
                .is_some_and(|a| a.no_red && a.red.is_some());
            if !accepted {
                return Ok(Verdict::Failed);
            }
        }
        let state = self.session.state();
        if state.current_op.is_none() && !state.changes.iter().any(|c| c.step == state.step) {
            ctx.push_feedback("No change has been applied for this behavior; implement it and its acceptance test before finishing.");
            return Ok(Verdict::Failed);
        }
        if state.project.check_build.as_ref().is_some_and(|a| !a.is_empty()) {
            let build = self.step_check(ctx, Some(VerifyKind::Build), false).await?;
            if !matches!(build, Verdict::Passed) { return Ok(build); }
        }
        self.step_check(ctx, Some(VerifyKind::Test(String::new())), true).await
    }

    /// Step verification (0003 §3.5): runs the requested or default check, appends the
    /// result to segment 5; a failure counts toward K_fix.
    async fn step_check(
        &mut self,
        ctx: &mut StepContext,
        requested: Option<VerifyKind>,
        behavior_gate: bool,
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
        let outcome = self.run_check(&argv, filtered, if behavior_gate { "behavior" } else { "step" }, &label).await;
        self.session.set_stage(Stage::Execute)?;
        let outcome = match outcome? {
            Ok(outcome) => outcome,
            Err(message) => return Ok(Verdict::Stop(StopReason::CheckUnrunnable, message)),
        };
        if outcome.passed
            && let VerifyKind::Test(filter) = &kind
            && !filter.trim().is_empty()
            && !behavior_gate
            && cl_tools::is_cargo_test(&argv)
            && outcome.passed_count == Some(0)
        {
            ctx.push_feedback(format!(
                "`{label}` ran no test: the filter `{filter}` matches no test name, so nothing was verified (not counted as a failed check). Use a test function or module name as the filter, or `build`."
            ));
            return Ok(Verdict::Failed);
        }
        if outcome.passed {
            self.last_errors.clear();
            self.suggestions.clear();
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
        self.suggestions = outcome.suggestions.clone();
        self.inject_error_context(ctx)?;
        let mut exhausted = false;
        if behavior_gate
            && let Some(step) = self.session.state().current_step().filter(|s| !s.implicit)
            && let Some(name) = step.check.as_deref().and_then(|c| c.strip_prefix("test:"))
            && outcome.assertion_failures.iter().any(|n| n.rsplit("::").next() == Some(name))
        {
            let left = MAX_TEST_REVISIONS.saturating_sub(step.assertion.as_ref().map_or(0, |a| a.revisions));
            ctx.push_feedback(format!(
                "The acceptance test `{name}` fails its assertion. Re-read the task: if the implementation is wrong, fix it; if an assertion in `{name}` contradicts the task, revise only that test function ({left} revision(s) left)."
            ));
            exhausted = left == 0;
        }
        // The test can no longer be revised and keeps failing: either it is wrong or the
        // implementation is beyond the model. Looping on step_done helps neither; the
        // second such failure drops the test and the summary says so.
        if exhausted {
            self.exhausted_failures += 1;
            if self.exhausted_failures >= 2 && self.session.state().current_op.is_none() {
                self.drop_acceptance_test(
                    ctx,
                    "kept_failing",
                    "still fails its assertion after its revisions ran out (it, or the implementation, is wrong; the user must look at it)",
                )?;
                return Ok(Verdict::Failed);
            }
        }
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
        let mut outcome = match outcome {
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
        if outcome.passed && (scope == "behavior" || (scope == "overall" && label == "test")) {
            for step in self.session.state().plan.iter().filter(|s| !s.implicit && s.id <= self.session.state().step) {
                let expected = step.check.as_deref().and_then(|c| c.strip_prefix("test:"))
                    .ok_or_else(|| StageError::Fatal(format!("behavior {} has no acceptance test", step.id)))?;
                let observed = step.assertion.as_ref().and_then(|a| a.red.as_ref());
                let unchanged = if let Some(a) = &step.assertion {
                    let path = self.ws.resolve(&a.file).map_err(|e| StageError::Fatal(e.to_string()))?;
                    match std::fs::read(path.abs()) {
                        Ok(bytes) => crate::test_first::unchanged(&bytes, expected, &a.fingerprint),
                        Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
                        Err(e) => return Err(StageError::Fatal(format!("cannot verify acceptance test {}: {e}", a.file))),
                    }
                } else {
                    false
                };
                if !unchanged || !outcome.passed_tests.iter().any(|name| Some(name) == observed) {
                    outcome.passed = false;
                    let message = format!("Behavior {} requires the unchanged, previously failing test `{expected}` to pass under `{command}`: {}", step.id, step.intent);
                    outcome.feedback = message.clone();
                    outcome.errors.push(cl_tools::ExtractedError { file: None, line: None, message });
                    break;
                }
            }
        }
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
        // What the request asks for that the plan's behaviors and the project's checks do not
        // cover: the interfaces it names (look for each one as written), and the places a
        // setting "like another one" is wired (once).
        let declared = self.session.state().declared.clone();
        let mut problems: Vec<String> = Vec::new();
        if !declared.is_empty() {
            let unmet = crate::declared::unmet(&declared, self.ws.root());
            for item in &declared {
                let problem = unmet.iter().find(|(u, _)| u == item).map(|(_, p)| p.clone());
                self.session.record(&CheckData {
                    scope: "declared".to_owned(),
                    kind: "api".to_owned(),
                    command: item.text.clone(),
                    passed: problem.is_none(),
                    errors: usize::from(problem.is_some()),
                    first_errors: problem.into_iter().collect(),
                    ..CheckData::default()
                })?;
            }
            problems.extend(unmet.into_iter().map(|(_, p)| p));
        }
        let analogs = self.session.state().analogs.clone();
        let mut reminded = Vec::new();
        for (i, analog) in analogs.iter().enumerate() {
            let missing = crate::analog::missing(analog, self.ws.root());
            self.session.record(&CheckData {
                scope: "analog".to_owned(),
                kind: "mirror".to_owned(),
                command: format!("{} like {}", analog.new, analog.like),
                passed: missing.is_empty(),
                errors: missing.len(),
                first_errors: missing.iter().take(3).map(|(f, l, _)| format!("{f}:{l}")).collect(),
                ..CheckData::default()
            })?;
            if !analog.nudged && !missing.is_empty() {
                problems.push(crate::analog::reminder(analog, &missing));
                reminded.push(i);
            }
        }
        if !problems.is_empty() {
            self.session.update(|state| {
                for &i in &reminded {
                    state.analogs[i].nudged = true;
                }
            })?;
            self.counts.verify_all_failures += 1;
            let round = self.counts.verify_all_failures;
            self.session.log(EventKind::StateChange, json!({ "declared_round_failed": round }))?;
            let problems = problems.join("\n");
            self.session.update(|state| state.push_failure("L0", "the task is not covered yet", &problems))?;
            if round > self.limits.verify_all_rounds {
                return Ok(Flow::Stop(
                    StopReason::VerifyAllRounds,
                    format!("{} failed overall verifications", round),
                ));
            }
            self.last_errors.clear();
            self.carry.push(format!(
                "Overall verification failed (repair round {round} of {}). The build and tests pass, but the task is not covered yet:\n{problems}\nDo what applies, then call step_done.",
                self.limits.verify_all_rounds
            ));
            self.counts.execute_base = self.counts.execute;
            self.counts.execute_extra = 0;
            self.set_step_status(StepStatus::Running)?;
            return Ok(Flow::Next(Stage::Execute));
        }
        // 0003 "完成的最小条件": passing checks on an untouched workspace are no proof (the
        // net diff counts: a test that was added and removed again changed nothing), and
        // neither are passing checks once a behavior's own test kept failing and was removed.
        let kept_failing = report::kept_failing_tests(&self.session);
        let outcome = if report::workspace_unchanged(&self.session) {
            self.ui.say(
                Say::Warn,
                "checks passed but no change was applied; the outcome is unverified",
            );
            Outcome::Unverified
        } else if !kept_failing.is_empty() {
            self.ui.say(
                Say::Warn,
                "checks passed, but an acceptance test that kept failing was removed; the outcome is unverified",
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
