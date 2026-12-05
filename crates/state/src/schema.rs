//! `state.json` (0004 §2), version 1.

use serde::{Deserialize, Serialize};

pub use cl_budget::FactKind;

/// Schema version written to `state.json`.
pub const STATE_VERSION: u32 = 1;

/// The whole task state; `state.json` is its JSON form and the single source of truth
/// (0004 §6).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct TaskState {
    pub version: u32,
    /// The workspace's comparison key ([`cl_infra::paths::key`] of its canonical root).
    pub workspace: String,
    /// UTC.
    pub created: String,
    /// UTC.
    pub updated: String,
    /// The user's original request.
    pub request: String,
    /// `null` until clarification defines it.
    #[serde(default)]
    pub goal: Option<Goal>,
    #[serde(default)]
    pub project: Project,
    pub stage: Stage,
    #[serde(default)]
    pub outcome: Option<Outcome>,
    /// The current plan step (MVP: always 1).
    pub step: u32,
    /// Recorded once at task start (0008 §4); `null` before that and for non-git workspaces.
    #[serde(default)]
    pub baseline: Option<Baseline>,
    /// The one side-effect operation in flight, `null` when none (0004 §6).
    #[serde(default)]
    pub current_op: Option<CurrentOp>,
    #[serde(default)]
    pub facts: Vec<Fact>,
    #[serde(default)]
    pub plan: Vec<PlanItem>,
    #[serde(default)]
    pub changes: Vec<Change>,
    #[serde(default)]
    pub failures: Vec<Failure>,
    #[serde(default)]
    pub counters: Counters,
    /// Interfaces the request names that do not exist yet (checked in overall verification).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub declared: Vec<Declared>,
    /// Settings the request says work like an existing one (checked once in overall verification).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub analogs: Vec<Analog>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Goal {
    pub text: String,
    #[serde(default)]
    pub acceptance: Vec<String>,
    pub size: GoalSize,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum GoalSize {
    Trivial,
    Normal,
}

/// Project facts; check commands are argv arrays, never shell strings (0008).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Project {
    #[serde(default)]
    pub check_build: Option<Vec<String>>,
    #[serde(default)]
    pub check_test: Option<Vec<String>>,
    #[serde(default)]
    pub conventions: String,
}

/// Stage of the stage machine (0003 §1); `stopped` is a stop condition reached.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Stage {
    Clarify,
    Locate,
    Plan,
    Execute,
    VerifyStep,
    VerifyAll,
    Summarize,
    Done,
    Stopped,
}

impl Stage {
    /// The serialized name (`verify_step`, …).
    pub fn as_str(self) -> &'static str {
        match self {
            Stage::Clarify => "clarify",
            Stage::Locate => "locate",
            Stage::Plan => "plan",
            Stage::Execute => "execute",
            Stage::VerifyStep => "verify_step",
            Stage::VerifyAll => "verify_all",
            Stage::Summarize => "summarize",
            Stage::Done => "done",
            Stage::Stopped => "stopped",
        }
    }
}

/// How the task ended (0004 §2).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Outcome {
    /// At least one check command passed and at least one change was committed.
    Passed,
    /// The project has no check command, or no change was applied.
    Unverified,
    /// A stop condition was reached.
    Stopped,
}

/// The task baseline (0008 §4): `HEAD` and the content hash of every file git reported
/// as changed or untracked when the task started (no content).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Baseline {
    #[serde(default)]
    pub head: Option<String>,
    #[serde(default)]
    pub dirty: Vec<BaselineEntry>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct BaselineEntry {
    /// Workspace-relative, `/`-separated.
    pub file: String,
    /// `sha256:…` or `deleted`.
    pub hash: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum OpKind {
    Edit,
    Write,
    Shell,
}

/// Operation state (0004 §6). "Interrupted" is not a state: it is what recovery decides.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum OpState {
    Prepared,
    Applied,
    Committed,
    Reverted,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CurrentOp {
    /// `op-0041`.
    pub op_id: String,
    pub kind: OpKind,
    pub state: OpState,
    pub idempotent: bool,
    /// `cp-0041`; the checkpoint lives in `checkpoints/<op_id>/`.
    pub checkpoint: String,
    #[serde(default)]
    pub targets: Vec<Target>,
    /// Shell only: the pre-run snapshot file, relative to the session directory;
    /// `null` for a non-git workspace (effects unknown).
    #[serde(default)]
    pub shell_snapshot: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Target {
    /// Workspace-relative, `/`-separated.
    pub file: String,
    /// `sha256:…` or `absent`.
    pub before_hash: String,
    /// Expected (`edit`/`write`, known at `prepared`) or observed (`shell`) hash;
    /// `sha256:…` or `absent`.
    pub after_hash: String,
}

/// A fact (0004 §3).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Fact {
    /// `F1`, `F2`, … never reused within a session.
    pub id: String,
    pub kind: FactKind,
    /// At most [`crate::facts::FACT_MAX_CHARS`] characters.
    pub text: String,
    #[serde(default)]
    pub loc: Option<Loc>,
    #[serde(default)]
    pub snippet: Option<String>,
    #[serde(default)]
    pub symbol: Option<String>,
    /// Hash of `loc.file` when the fact was recorded or last re-verified.
    #[serde(default)]
    pub file_hash: Option<String>,
    pub step: u32,
    #[serde(default)]
    pub stale: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Loc {
    pub file: String,
    pub start: u32,
    pub end: u32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PlanItem {
    pub id: u32,
    pub intent: String,
    #[serde(default)]
    pub files: Vec<String>,
    /// Referenced fact ids.
    #[serde(default)]
    pub facts: Vec<String>,
    /// `build` or `test:<filter>`.
    #[serde(default)]
    pub check: Option<String>,
    pub status: StepStatus,
    #[serde(default)]
    pub attempts: u32,
    /// MVP: a single implicit step (0003).
    #[serde(default)]
    pub implicit: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub assertion: Option<AssertionEvidence>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AssertionEvidence {
    pub file: String,
    pub fingerprint: String,
    /// Full libtest name, only set after observing this test's assertion fail.
    pub red: Option<String>,
    /// Test-only revisions of the test after its RED was observed (reported in the
    /// summary: the assertion that finally passed is not the one seen failing).
    #[serde(default, skip_serializing_if = "is_zero")]
    pub revisions: u32,
    /// The test passed on the code before any implementation and the model confirmed
    /// the behavior already existed: no RED was observed (reported in the summary).
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub no_red: bool,
    /// The acceptance test that was removed for want of a trustworthy failing-then-passing
    /// record (reported in the summary): the step continues as a plain change.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dropped: Option<DroppedTest>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct DroppedTest {
    pub name: String,
    /// `never_red`: no failing run within the step's allowance. `kept_failing`: it still
    /// failed after its revisions ran out, although the implementation was written.
    pub reason: String,
}

/// A setting or key the request says works like an existing one (`live_output` "like
/// `show_reasoning`"): the existing one's source files at task start, where the new one
/// is expected too.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Analog {
    pub new: String,
    pub like: String,
    pub files: Vec<String>,
    /// The reminder was given (once): the model decides after that.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub nudged: bool,
}

/// An interface the task names in code formatting that did not exist when the task
/// started (`fn` or `field`): it must exist, as named, when the task ends.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Declared {
    pub kind: String,
    pub name: String,
    /// The code span as the user wrote it, e.g. `pub fn set_live_output(live: bool)`.
    pub text: String,
    /// The Rust file the sentence names for a function.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub file: Option<String>,
    /// The type a field belongs to.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub owner: Option<String>,
}

fn is_zero(n: &u32) -> bool {
    *n == 0
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum StepStatus {
    Pending,
    Running,
    Passed,
    Failed,
    Skipped,
}

impl StepStatus {
    pub fn as_str(self) -> &'static str {
        match self {
            StepStatus::Pending => "pending",
            StepStatus::Running => "running",
            StepStatus::Passed => "passed",
            StepStatus::Failed => "failed",
            StepStatus::Skipped => "skipped",
        }
    }
}

/// One committed operation's effect on one file.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Change {
    pub file: String,
    pub step: u32,
    pub op_id: String,
    pub checkpoint: String,
    pub kind: ChangeKind,
    /// `sha256:…` or `absent` (a file a shell command deleted).
    pub after_hash: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ChangeKind {
    /// `edit`, or `write` over an existing file.
    Edit,
    /// `write` of a file that did not exist.
    Create,
    Shell,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Failure {
    pub step: u32,
    /// `L0`…`L3`.
    pub level: String,
    /// At most 200 characters.
    pub what: String,
    /// At most 500 characters.
    pub error: String,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Counters {
    pub model_calls: u64,
    pub input_tokens: u64,
    pub output_tokens: u64,
}

impl TaskState {
    /// A new task in `clarify` with the MVP's single implicit step.
    pub fn new(workspace_key: &str, request: &str) -> Self {
        let now = crate::util::now_utc();
        Self {
            version: STATE_VERSION,
            workspace: workspace_key.to_owned(),
            created: now.clone(),
            updated: now,
            request: request.to_owned(),
            goal: None,
            project: Project::default(),
            stage: Stage::Clarify,
            outcome: None,
            step: 1,
            baseline: None,
            current_op: None,
            facts: Vec::new(),
            plan: vec![PlanItem {
                id: 1,
                intent: cl_infra::text::clip_chars(request, 200),
                files: Vec::new(),
                facts: Vec::new(),
                check: None,
                status: StepStatus::Pending,
                attempts: 0,
                implicit: true,
                assertion: None,
            }],
            changes: Vec::new(),
            failures: Vec::new(),
            counters: Counters::default(),
            declared: Vec::new(),
            analogs: Vec::new(),
        }
    }

    /// Records a failure, clipping `what` to 200 and `error` to 500 characters.
    pub fn push_failure(&mut self, level: &str, what: &str, error: &str) {
        self.failures.push(Failure {
            step: self.step,
            level: level.to_owned(),
            what: cl_infra::text::clip_chars(what, 200),
            error: cl_infra::text::clip_chars(error, 500),
        });
    }

    /// The plan item of the current step.
    pub fn current_step(&self) -> Option<&PlanItem> {
        self.plan.iter().find(|item| item.id == self.step)
    }

    /// Committed changes not yet undone exist.
    pub fn has_changes(&self) -> bool {
        !self.changes.is_empty() || self.current_op.is_some()
    }

    /// The latest recorded hash of `file` as this task left it: the last change's
    /// `after_hash`, or the in-flight op's expected one.
    pub fn task_hash(&self, file: &str) -> Option<&str> {
        if let Some(op) = &self.current_op
            && let Some(target) = op.targets.iter().find(|t| t.file == file)
            && matches!(op.state, OpState::Applied)
        {
            return Some(&target.after_hash);
        }
        self.changes
            .iter()
            .rev()
            .find(|change| change.file == file)
            .map(|change| change.after_hash.as_str())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn schema_round_trip() {
        let mut state = TaskState::new("c:/work", "add a flag");
        state.goal = Some(Goal {
            text: "flag".into(),
            acceptance: vec!["builds".into()],
            size: GoalSize::Normal,
        });
        state.project.check_build = Some(vec!["cargo".into(), "build".into()]);
        state.stage = Stage::VerifyStep;
        state.outcome = Some(Outcome::Unverified);
        state.baseline = Some(Baseline {
            head: None,
            dirty: vec![BaselineEntry {
                file: "a".into(),
                hash: crate::util::DELETED.into(),
            }],
        });
        state.current_op = Some(CurrentOp {
            op_id: "op-0001".into(),
            kind: OpKind::Shell,
            state: OpState::Prepared,
            idempotent: false,
            checkpoint: "cp-0001".into(),
            targets: vec![Target {
                file: "src/a.rs".into(),
                before_hash: "absent".into(),
                after_hash: "sha256:00".into(),
            }],
            shell_snapshot: Some("checkpoints/op-0001/snapshot.json".into()),
        });
        state.facts.push(Fact {
            id: "F1".into(),
            kind: FactKind::FailureCause,
            text: "x".into(),
            loc: Some(Loc {
                file: "a".into(),
                start: 1,
                end: 2,
            }),
            snippet: None,
            symbol: None,
            file_hash: None,
            step: 1,
            stale: true,
        });
        state.changes.push(Change {
            file: "a".into(),
            step: 1,
            op_id: "op-0001".into(),
            checkpoint: "cp-0001".into(),
            kind: ChangeKind::Create,
            after_hash: "sha256:00".into(),
        });
        state.push_failure("L0", "w", "e");
        let json = serde_json::to_string(&state).unwrap();
        for needle in [
            r#""stage":"verify_step""#,
            r#""outcome":"unverified""#,
            r#""kind":"failure_cause""#,
            r#""state":"prepared""#,
            r#""check_build":["cargo","build"]"#,
            r#""implicit":true"#,
            r#""version":1"#,
        ] {
            assert!(json.contains(needle), "{needle} in {json}");
        }
        let back: TaskState = serde_json::from_str(&json).unwrap();
        assert_eq!(back, state);
        let stopped: Stage = serde_json::from_str(r#""stopped""#).unwrap();
        assert_eq!(stopped, Stage::Stopped);
    }
}
