//! Stage machine flows with a scripted model on a temporary git repository (0003
//! "验证" 1). The project's checks are a tiny script: `check <word> [<filter>]` passes
//! when `src/config.txt` contains the word (and the filter, when given).

use std::path::Path;

use cl_infra::Workspace;
use cl_model::{CancellationToken, ModelError};
use cl_stage::{
    Agent, ClarifyPolicy, RecordingUi, Scripted, ScriptedModel, StageConfig, StageError,
};
use cl_state::{DataDir, EventKind, Outcome, Project, Session, Stage};
use serde_json::{Value, json};

const CONFIG: &str = "name = demo\nretries = 3\n# end\n";

struct Fx {
    _dir: tempfile::TempDir,
    data: DataDir,
    ws: Workspace,
}

fn git(dir: &Path, args: &[&str]) {
    let status = std::process::Command::new("git")
        .args(args)
        .current_dir(dir)
        .stdout(std::process::Stdio::null())
        .stderr(std::process::Stdio::null())
        .status()
        .unwrap();
    assert!(status.success(), "git {args:?}");
}

fn fixture() -> Fx {
    let dir = tempfile::tempdir().unwrap();
    let root = dir.path().join("ws");
    std::fs::create_dir_all(root.join("src")).unwrap();
    std::fs::write(root.join("src").join("config.txt"), CONFIG).unwrap();
    std::fs::write(
        root.join("check.bat"),
        "@echo off\r\nfindstr /C:\"%~1\" src\\config.txt >nul\r\nif errorlevel 1 goto fail1\r\nif \"%~2\"==\"\" goto ok\r\nfindstr /C:\"%~2\" src\\config.txt >nul\r\nif errorlevel 1 goto fail2\r\n:ok\r\nexit /b 0\r\n:fail1\r\necho src\\config.txt:2: error: missing %~1\r\nexit /b 1\r\n:fail2\r\necho src\\config.txt:2: error: missing %~2\r\nexit /b 1\r\n",
    )
    .unwrap();
    std::fs::write(
        root.join("check.sh"),
        "grep -q \"$1\" src/config.txt || { echo \"src/config.txt:2: error: missing $1\"; exit 1; }\nif [ -n \"$2\" ]; then grep -q \"$2\" src/config.txt || { echo \"src/config.txt:2: error: missing $2\"; exit 1; }; fi\n",
    )
    .unwrap();
    git(&root, &["init", "-q"]);
    for (k, v) in [
        ("user.name", "t"),
        ("user.email", "t@example.com"),
        ("core.autocrlf", "false"),
        ("commit.gpgsign", "false"),
    ] {
        git(&root, &["config", k, v]);
    }
    git(&root, &["add", "-A"]);
    git(&root, &["commit", "-q", "-m", "init"]);
    let data = DataDir::open(dir.path().join("data")).unwrap();
    let ws = Workspace::open(&root).unwrap();
    Fx {
        _dir: dir,
        data,
        ws,
    }
}

fn check(word: &str) -> Vec<String> {
    if cfg!(windows) {
        ["cmd", "/d", "/c", "check.bat", word]
            .map(str::to_owned)
            .to_vec()
    } else {
        ["sh", "check.sh", word].map(str::to_owned).to_vec()
    }
}

fn project(build: Option<&str>, test: Option<&str>) -> Project {
    Project {
        check_build: build.map(check),
        check_test: test.map(check),
        conventions: String::new(),
    }
}

fn cfg() -> StageConfig {
    StageConfig {
        window: 32_768,
        clarify: ClarifyPolicy::Never,
        ..StageConfig::default()
    }
}

fn config_text(fx: &Fx) -> String {
    std::fs::read_to_string(fx.ws.root().join("src").join("config.txt")).unwrap()
}

/// Locate in one call: `done` with a note on line 2.
fn quick_locate() -> Vec<Value> {
    vec![json!({
        "action": "done",
        "files": ["src/config.txt"],
        "notes": [{"text": "retries is set on line 2", "file": "src/config.txt", "start": 2, "end": 2}]
    })]
}

async fn start_and_run(
    fx: &Fx,
    model: &ScriptedModel,
    project: Project,
    cfg: StageConfig,
) -> (Result<Outcome, StageError>, RecordingUi, String) {
    let mut agent = Agent::start(
        &fx.data,
        &fx.ws,
        "Add a timeout setting to src/config.txt and a test marker",
        project,
        model,
        RecordingUi::default(),
        cfg,
        CancellationToken::new(),
    )
    .unwrap();
    let outcome = agent.run().await;
    let id = agent.session().id().to_owned();
    let ui = std::mem::take(agent.ui_mut());
    (outcome, ui, id)
}

fn events(fx: &Fx, id: &str) -> Vec<cl_state::Event> {
    Session::open(&fx.data, id)
        .unwrap()
        .events()
        .read_all()
        .unwrap()
}

fn stop_reason(fx: &Fx, id: &str) -> Option<String> {
    events(fx, id)
        .iter()
        .rev()
        .find_map(|e| e.data["stop_reason"].as_str().map(str::to_owned))
}

fn resume<'m>(
    fx: &Fx,
    id: Option<&str>,
    note: Option<&str>,
    model: &'m ScriptedModel,
) -> Agent<&'m ScriptedModel, RecordingUi> {
    Agent::resume(
        &fx.data,
        &fx.ws,
        id,
        note,
        None,
        model,
        RecordingUi::default(),
        cfg(),
        CancellationToken::new(),
    )
    .unwrap()
}

#[tokio::test]
async fn example_flow_of_0003_s11() {
    let fx = fixture();
    let model = ScriptedModel::actions([
        json!({"action": "search", "pattern": "retries"}),
        json!({"action": "read", "path": "src/config.txt"}),
        json!({"action": "done", "files": ["src/config.txt"],
               "notes": [{"text": "retries on line 2", "file": "src/config.txt", "start": 2, "end": 2},
                         {"text": "file ends with a comment", "file": "src/config.txt", "start": 3, "end": 3}]}),
        // Target region injected: no read needed. verify without finish stays in execute.
        json!({"action": "edit", "path": "src/config.txt", "search": "retries = 3",
               "replace": "retries = 3\ntimeout = 5", "verify": "build"}),
        json!({"action": "read", "path": "src/config.txt"}),
        json!({"action": "edit", "path": "src/config.txt", "search": "# end",
               "replace": "# end\n# tests", "verify": "test:timeout_test"}),
        // Consecutive edit without a new read; finish ends the step.
        json!({"action": "edit", "path": "src/config.txt", "search": "# tests",
               "replace": "# tests: timeout_test", "verify": "test:timeout_test", "finish": true}),
    ]);
    let (outcome, ui, id) = start_and_run(
        &fx,
        &model,
        project(Some("timeout"), Some("timeout")),
        cfg(),
    )
    .await;
    assert_eq!(outcome.unwrap(), Outcome::Passed, "{}", ui.text());
    assert_eq!(model.remaining(), 0);
    assert_eq!(
        config_text(&fx),
        "name = demo\nretries = 3\ntimeout = 5\n# end\n# tests: timeout_test\n"
    );
    let seen = model.seen();
    let stages: Vec<&str> = seen.iter().map(|s| s.stage.as_str()).collect();
    assert_eq!(
        stages,
        ["locate", "locate", "locate", "execute", "execute", "execute", "execute"]
    );
    // Thinking off in locate/execute; the build check's result is fed back in execute.
    assert!(seen.iter().all(|s| s.thinking == Some(false)));
    assert!(seen[4].messages.iter().any(|m| m.content.contains("检查通过")));
    // The task card is frozen within the step: same second message on every execute call.
    let card = &seen[3].messages[1].content;
    assert!(seen[4..].iter().all(|s| &s.messages[1].content == card));
    // Segments 1-5 of call N are a prefix of call N+1 within the step.
    for pair in seen[3..].windows(2) {
        let (a, b) = (&pair[0].messages, &pair[1].messages);
        assert!(a[..a.len() - 1].iter().zip(b.iter()).all(|(x, y)| x == y));
    }
    let session = Session::open(&fx.data, &id).unwrap();
    let state = session.state();
    assert_eq!(state.stage, Stage::Done);
    assert_eq!(state.outcome, Some(Outcome::Passed));
    assert_eq!(state.plan[0].attempts, 1);
    assert_eq!(state.facts.len(), 2);
    assert_eq!(state.changes.len(), 3);
    assert!(state.current_op.is_none());
    assert_eq!(state.counters.model_calls, 7);
    let evs = events(&fx, &id);
    let count = |kind: EventKind| evs.iter().filter(|e| e.kind == kind).count();
    assert_eq!(count(EventKind::ModelCall), 7);
    assert_eq!(count(EventKind::Action), 7);
    let checks: Vec<(&str, bool)> = evs
        .iter()
        .filter(|e| e.kind == EventKind::Check)
        .map(|e| {
            (
                e.data["scope"].as_str().unwrap(),
                e.data["passed"].as_bool().unwrap(),
            )
        })
        .collect();
    assert_eq!(
        checks,
        [
            ("step", true),
            ("step", false),
            ("step", true),
            ("overall", true),
            ("overall", true)
        ]
    );
    let model_call = evs.iter().find(|e| e.kind == EventKind::ModelCall).unwrap();
    for field in ["input_tokens_est", "input_tokens", "cache_n", "prompt_n", "duration_ms"] {
        assert!(!model_call.data[field].is_null(), "{field}");
    }
    assert!(evs.iter().any(|e| e.data["match"] == "exact"));
    assert!(ui.text().contains("Outcome: passed"));
}

#[tokio::test]
async fn k_fix_stops_and_keeps_changes() {
    let fx = fixture();
    let mut script = quick_locate();
    for (from, to) in [("3", "a"), ("a", "b"), ("b", "c")] {
        script.push(json!({"action": "edit", "path": "src/config.txt",
                           "search": format!("retries = {from}"),
                           "replace": format!("retries = {to}"), "verify": "build"}));
    }
    let model = ScriptedModel::actions(script);
    let (outcome, ui, id) =
        start_and_run(&fx, &model, project(Some("timeout"), None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Stopped);
    assert_eq!(stop_reason(&fx, &id).as_deref(), Some("k_fix"));
    // Stopping does not roll back.
    assert!(config_text(&fx).contains("retries = c"));
    let text = ui.text();
    assert!(text.contains("STOPPED in stage execute"), "{text}");
    assert!(text.contains("cove-lite undo"));
    let session = Session::open(&fx.data, &id).unwrap();
    assert_eq!(session.state().stage, Stage::Stopped);
    assert_eq!(session.state().plan[0].attempts, 3);
}

#[tokio::test]
async fn overall_verification_two_rounds_then_stop() {
    let fx = fixture();
    let mut script = quick_locate();
    script.push(json!({"action": "edit", "path": "src/config.txt", "search": "retries = 3",
                       "replace": "retries = 3\ntimeout = 5", "verify": "build", "finish": true}));
    // Each repair round is a new execute context; step_done passes the build check, the
    // overall test check keeps failing.
    script.push(json!({"action": "step_done"}));
    script.push(json!({"action": "step_done", "check": "build"}));
    let model = ScriptedModel::actions(script);
    let (outcome, ui, id) = start_and_run(
        &fx,
        &model,
        project(Some("timeout"), Some("final")),
        cfg(),
    )
    .await;
    assert_eq!(outcome.unwrap(), Outcome::Stopped, "{}", ui.text());
    assert_eq!(stop_reason(&fx, &id).as_deref(), Some("verify_all_rounds"));
    let overall_failures = events(&fx, &id)
        .iter()
        .filter(|e| {
            e.kind == EventKind::Check && e.data["scope"] == "overall" && e.data["passed"] == false
        })
        .count();
    assert_eq!(overall_failures, 3);
    let seen = model.seen();
    assert!(
        seen[2]
            .messages
            .iter()
            .any(|m| m.content.contains("Overall verification failed (repair round 1 of 2)"))
    );
}

#[tokio::test]
async fn no_check_command_is_unverified() {
    let fx = fixture();
    let mut script = quick_locate();
    script.push(json!({"action": "edit", "path": "src/config.txt", "search": "retries = 3",
                       "replace": "retries = 4"}));
    script.push(json!({"action": "step_done"}));
    let model = ScriptedModel::actions(script);
    let (outcome, ui, id) = start_and_run(&fx, &model, project(None, None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Unverified);
    let session = Session::open(&fx.data, &id).unwrap();
    assert_eq!(session.state().stage, Stage::Done);
    assert!(config_text(&fx).contains("retries = 4"));
    assert!(ui.text().contains("src/config.txt  +1 -1  (edited)"), "{}", ui.text());
}

#[tokio::test]
async fn shell_needing_confirmation_is_denied_non_interactively() {
    let fx = fixture();
    let mut script = quick_locate();
    script.push(json!({"action": "shell", "command": "git push origin main"}));
    script.push(json!({"action": "edit", "path": "src/config.txt", "search": "retries = 3",
                       "replace": "retries = 3\ntimeout = 5", "verify": "build", "finish": true}));
    let model = ScriptedModel::actions(script);
    let (outcome, _ui, _id) =
        start_and_run(&fx, &model, project(Some("timeout"), None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Passed);
    let seen = model.seen();
    assert!(
        seen[2].messages.iter().any(|m| m.content.contains("非交互模式")),
        "{:#?}",
        seen[2].messages
    );
}

#[tokio::test]
async fn loop_detection_caches_then_stops() {
    let fx = fixture();
    let read = json!({"action": "read", "path": "src/config.txt", "start": 1});
    let model = ScriptedModel::actions([read.clone(), read.clone(), read.clone(), read]);
    let (outcome, _ui, id) =
        start_and_run(&fx, &model, project(Some("timeout"), None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Stopped);
    assert_eq!(stop_reason(&fx, &id).as_deref(), Some("loop"));
    let seen = model.seen();
    let observation = |i: usize| seen[i].messages.iter().rev().nth(1).unwrap().content.clone();
    assert!(observation(2).contains("Repeated action"), "{}", observation(2));
    assert!(
        seen[3]
            .messages
            .last()
            .unwrap()
            .content
            .contains("repeated the same action three times")
    );
}

#[tokio::test]
async fn invalid_action_counts_and_bad_note_is_dropped_alone() {
    let fx = fixture();
    let model = ScriptedModel::actions([
        json!({"action": "read"}),
        json!({"action": "search", "pattern": "retries", "notes": [
            {"text": "bad", "file": "missing.txt", "start": 1},
            {"text": "retries line", "file": "src/config.txt", "start": 2, "end": 2}]}),
        json!({"action": "done", "files": ["src/config.txt"]}),
        json!({"action": "step_done"}),
    ]);
    let (outcome, _ui, id) = start_and_run(&fx, &model, project(None, None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Unverified);
    let seen = model.seen();
    let instruction = |i: usize| seen[i].messages.last().unwrap().content.clone();
    assert!(instruction(1).contains("rejected"), "{}", instruction(1));
    assert!(instruction(1).contains("11 left"), "{}", instruction(1));
    assert!(instruction(2).contains("note was dropped"), "{}", instruction(2));
    // The retry after a missing parameter is constrained to that action.
    assert_eq!(seen[0].require_action, None);
    assert_eq!(seen[1].require_action.as_deref(), Some("read"));
    assert_eq!(seen[2].require_action, None);
    assert!(seen.iter().all(|s| s.schema_mode == Some(cl_model::SchemaMode::Flat)));
    let session = Session::open(&fx.data, &id).unwrap();
    assert_eq!(session.state().facts.len(), 1);
    let invalid = events(&fx, &id)
        .iter()
        .filter(|e| e.kind == EventKind::Action && e.data["valid"] == false)
        .count();
    assert_eq!(invalid, 1);
}

#[tokio::test]
async fn edit_without_read_is_refused() {
    let fx = fixture();
    let model = ScriptedModel::actions([
        json!({"action": "done", "files": ["src/config.txt"],
               "notes": [{"text": "name on line 1", "file": "src/config.txt", "start": 1, "end": 1}]}),
        // check.sh was neither read nor injected in this step.
        json!({"action": "edit", "path": "check.sh", "search": "grep", "replace": "egrep", "all": true}),
        json!({"action": "step_done"}),
    ]);
    let (outcome, _ui, _id) = start_and_run(&fx, &model, project(None, None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Unverified);
    let seen = model.seen();
    assert!(seen[2].messages.iter().any(|m| m.content.contains("not_read")));
    let script = std::fs::read_to_string(fx.ws.root().join("check.sh")).unwrap();
    assert!(!script.contains("egrep"));
}

#[tokio::test]
async fn ctrl_c_leaves_a_resumable_state() {
    let fx = fixture();
    let model = ScriptedModel::new(
        quick_locate()
            .into_iter()
            .map(Scripted::Action)
            .chain([Scripted::Cancel]),
    );
    let (outcome, _ui, id) =
        start_and_run(&fx, &model, project(Some("timeout"), None), cfg()).await;
    assert!(matches!(outcome, Err(StageError::Interrupted)));
    assert_eq!(
        Session::open(&fx.data, &id).unwrap().state().stage,
        Stage::Execute
    );
    let model = ScriptedModel::actions([json!({"action": "edit", "path": "src/config.txt",
        "search": "retries = 3", "replace": "retries = 3\ntimeout = 5", "verify": "build", "finish": true})]);
    let mut agent = resume(&fx, Some(&id), None, &model);
    assert_eq!(agent.run().await.unwrap(), Outcome::Passed);
}

#[tokio::test]
async fn crash_mid_write_then_resume_continues() {
    let fx = fixture();
    let mut script = quick_locate();
    script.push(json!({"action": "edit", "path": "src/config.txt", "search": "retries = 3",
                       "replace": "retries = 3\ntimeout = 5"}));
    let model = ScriptedModel::actions(script);
    cl_state::ops::set_crash_point(Some(cl_state::CrashPoint::AfterWrite));
    let (outcome, _ui, id) =
        start_and_run(&fx, &model, project(Some("timeout"), None), cfg()).await;
    cl_state::ops::set_crash_point(None);
    assert!(matches!(outcome, Err(StageError::Fatal(_))), "{outcome:?}");
    {
        let session = Session::open(&fx.data, &id).unwrap();
        assert!(session.state().current_op.is_some(), "the op is still in flight");
        assert!(config_text(&fx).contains("timeout = 5"));
    }
    // Resume: recovery finds the expected after-hash and keeps the op; the model finishes.
    let model = ScriptedModel::actions([json!({"action": "step_done"})]);
    let mut agent = resume(&fx, None, Some("the timeout must be 5 seconds"), &model);
    assert_eq!(agent.run().await.unwrap(), Outcome::Passed);
    let seen = model.seen();
    let context: String = seen[0]
        .messages
        .iter()
        .map(|m| m.content.as_str())
        .collect();
    assert!(context.contains("applied before an interruption"), "{context}");
    assert!(context.contains("the timeout must be 5 seconds"));
    let session = Session::open(&fx.data, &id).unwrap();
    let state = session.state();
    assert!(state.current_op.is_none());
    assert_eq!(state.changes.len(), 1);
    assert_eq!(state.counters.model_calls, 3);
}

#[tokio::test]
async fn resume_after_stop_keeps_counters_and_undo_restores() {
    let fx = fixture();
    let mut script = quick_locate();
    for (from, to) in [("3", "9"), ("9", "8"), ("8", "7")] {
        script.push(json!({"action": "edit", "path": "src/config.txt",
                           "search": format!("retries = {from}"),
                           "replace": format!("retries = {to}"), "verify": "build"}));
    }
    let model = ScriptedModel::actions(script);
    let (outcome, _ui, id) =
        start_and_run(&fx, &model, project(Some("timeout"), None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Stopped);
    // Resume from execute with attempts kept (3) and the K_fix allotment extended. The
    // fact about line 2 went stale with the edits, so the model reads first.
    let model = ScriptedModel::actions([
        json!({"action": "read", "path": "src/config.txt"}),
        json!({"action": "edit", "path": "src/config.txt", "search": "retries = 7",
               "replace": "retries = 7\ntimeout = 1", "verify": "build", "finish": true}),
    ]);
    let mut agent = resume(&fx, Some(&id), None, &model);
    assert_eq!(agent.limits().k_fix, 6);
    assert_eq!(agent.session().state().plan[0].attempts, 3);
    assert_eq!(agent.session().state().stage, Stage::Execute);
    assert_eq!(agent.run().await.unwrap(), Outcome::Passed);
    drop(agent);
    // Undo the whole task: the file is back to the committed content.
    let mut session = Session::open(&fx.data, &id).unwrap();
    let report = session.undo(cl_state::UndoScope::Task, false).unwrap();
    assert!(report.conflicts.is_empty());
    assert_eq!(config_text(&fx), CONFIG);
}

#[tokio::test]
async fn overflow_is_retried_once_with_the_reported_window() {
    let fx = fixture();
    let model = ScriptedModel::new([
        Scripted::Error(Box::new(|| ModelError::Overflow {
            status: 400,
            window: Some(16_384),
            body: "exceed_context_size_error".into(),
        })),
        Scripted::Action(json!({"action": "done", "files": ["src/config.txt"],
            "notes": [{"text": "x", "file": "src/config.txt", "start": 1, "end": 1}]})),
        Scripted::Action(json!({"action": "step_done"})),
    ]);
    let mut agent = Agent::start(
        &fx.data,
        &fx.ws,
        "Add a timeout setting to src/config.txt",
        project(None, None),
        &model,
        RecordingUi::default(),
        cfg(),
        CancellationToken::new(),
    )
    .unwrap();
    assert_eq!(agent.run().await.unwrap(), Outcome::Unverified);
    assert_eq!(agent.budget().window, 16_384);
}

/// The event log a scripted run writes is what cl-eval's metrics read (0004 §5, 0007 §6).
#[tokio::test]
async fn scripted_run_events_feed_cl_eval_metrics() {
    let fx = fixture();
    let model = ScriptedModel::actions([
        json!({"action": "search", "pattern": "retries",
               "notes": [{"text": "retries on line 2", "file": "src/config.txt", "start": 2, "end": 2}]}),
        json!({"action": "read"}),
        json!({"action": "read", "path": "src/config.txt"}),
        json!({"action": "done", "files": ["src/config.txt"]}),
        json!({"action": "edit", "path": "src/config.txt", "search": "retries = 3",
               "replace": "retries = 3\ntimeout = 5", "verify": "build"}),
        json!({"action": "edit", "path": "src/config.txt", "search": "no such text", "replace": "x"}),
        json!({"action": "note", "text": "timeout is on line 3", "file": "src/config.txt", "start": 3, "end": 3}),
        json!({"action": "edit", "path": "src/config.txt", "search": "# end",
               "replace": "# end\n# timeout", "verify": "test:timeout", "finish": true}),
    ]);
    let (outcome, ui, id) = start_and_run(
        &fx,
        &model,
        project(Some("timeout"), Some("timeout")),
        cfg(),
    )
    .await;
    assert_eq!(outcome.unwrap(), Outcome::Passed, "{}", ui.text());
    let session = Session::open(&fx.data, &id).unwrap();
    let text = std::fs::read_to_string(session.paths().events()).unwrap();
    let m = cl_eval::metrics::Metrics::from_events(&text);
    assert_eq!(m.events_parse_errors, Some(0));
    assert_eq!(m.model_calls, Some(8));
    let by_stage = m.model_calls_by_stage.as_ref().unwrap();
    assert_eq!((by_stage["locate"], by_stage["execute"]), (4, 4));
    assert!(m.input_tokens.unwrap() > 0 && m.output_tokens == Some(160));
    assert!(m.max_input_tokens.unwrap() > 0);
    assert_eq!(m.count_error.as_ref().unwrap().n, 8);
    assert_eq!(m.cache_hit_ratio, Some(0.0));
    assert_eq!(m.format_errors, Some(1));
    assert_eq!((m.edit_exact, m.edit_whitespace, m.edit_failed), (Some(2), Some(0), Some(1)));
    assert_eq!(m.actions, Some(7));
    assert_eq!(
        (m.actions_with_notes, m.actions_with_verify, m.actions_with_finish, m.note_calls),
        (Some(1), Some(2), Some(1), Some(1))
    );
    assert_eq!(m.checks, Some(4));
    assert_eq!(m.checks_passed, Some(4));
    assert_eq!(m.agent_outcome.as_deref(), Some("passed"));
    assert_eq!(m.schema.as_deref(), Some("flat"));
    assert_eq!(m.last_stop_reason, None);
}
/// Adds and commits `rel` with `content` in the fixture repository.
fn add_file(fx: &Fx, rel: &str, content: &str) {
    std::fs::write(fx.ws.root().join(rel), content).unwrap();
    git(fx.ws.root(), &["add", "-A"]);
    git(fx.ws.root(), &["commit", "-q", "-m", "add"]);
}

/// 0003 §6 (D4): first reads and searches hitting a new file reset the no-progress count;
/// re-reads and repeat searches do not. The note reminder appears in the instruction only;
/// the forced wrap-up comes at no-progress N-1 with zero facts and a valid `done` executes.
#[tokio::test]
async fn first_reads_and_new_search_results_are_progress() {
    let fx = fixture();
    add_file(&fx, "src/extra.txt", "extra_key = 1\n");
    let note = json!([{"text": "retries on line 2", "file": "src/config.txt", "start": 2, "end": 2}]);
    let model = ScriptedModel::actions([
        json!({"action": "read", "path": "src/config.txt"}),                      // first read
        json!({"action": "read", "path": "src/config.txt", "start": 2, "lines": 1}), // re-read: 1
        json!({"action": "search", "pattern": "retries"}),                      // seen file: 2
        json!({"action": "search", "pattern": "extra_key"}),                    // new file
        json!({"action": "search", "pattern": "extra_key", "glob": "*.txt"}),   // repeat: 1
        json!({"action": "read", "path": "src/config.txt", "start": 3}),        // 2
        json!({"action": "read", "path": "src/config.txt", "start": 1, "lines": 2}), // 3
        json!({"action": "search", "pattern": "demo"}),                         // 4
        json!({"action": "search", "pattern": "name"}),                         // 5 = N-1
        json!({"action": "done", "files": ["src/config.txt"], "notes": note}),
        json!({"action": "step_done"}),
    ]);
    let (outcome, ui, id) = start_and_run(&fx, &model, project(None, None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Unverified, "{}", ui.text());
    let seen = model.seen();
    assert_eq!(seen.len(), 11);
    for (i, s) in seen.iter().enumerate().take(9) {
        assert_eq!((s.require_action.as_deref(), s.require_notes), (None, false), "call {i}");
    }
    assert_eq!(seen[9].require_action.as_deref(), Some("done"));
    assert!(seen[9].require_notes);
    assert!(!seen[10].require_notes);
    let instruction = |i: usize| seen[i].messages.last().unwrap().content.clone();
    assert!(instruction(9).contains("Locating must end now"), "{}", instruction(9));
    // Reminder after 3 actions without a fact once content was read.
    assert!(!instruction(2).contains("recorded no fact"), "{}", instruction(2));
    assert!(instruction(3).contains("recorded no fact"), "{}", instruction(3));
    // 0003 §6 wording: notes go on the next action, no separate note; done when enough.
    assert!(instruction(3).contains("In your next action, attach notes"));
    assert!(instruction(3).contains("no separate note action is needed"));
    assert!(instruction(3).contains("reply with done"));
    // Segments 1-5 stay a prefix of the next call (except after an announced mask batch,
    // 0002 §5): the reminder lives in segment 6.
    for pair in seen[..10].windows(2) {
        let (a, b) = (&pair[0].messages, &pair[1].messages);
        if a.last().unwrap().content.contains("will be hidden") {
            continue;
        }
        let bad = a[..a.len() - 1].iter().zip(b.iter()).position(|(x, y)| x != y);
        assert!(bad.is_none(), "{bad:?}\nA: {a:#?}\nB: {b:#?}");
    }
    assert!(!seen[2].messages.last().unwrap().content.contains("will be hidden"));
    assert_eq!(Session::open(&fx.data, &id).unwrap().state().facts.len(), 1);
    let nudges: Vec<String> = events(&fx, &id)
        .iter()
        .filter_map(|e| e.data["nudge"].as_str().map(str::to_owned))
        .collect();
    assert_eq!(nudges.last().map(String::as_str), Some("forced_wrap_up"));
    assert!(nudges.iter().any(|n| n == "note_reminder"));
}

/// Forced wrap-up at 2 actions left; a `done` that still records no fact stops.
#[tokio::test]
async fn forced_wrap_up_without_a_fact_stops() {
    let fx = fixture();
    let big: String = (1..=20).map(|i| format!("line {i}\n")).collect();
    add_file(&fx, "src/big.txt", &big);
    let mut script: Vec<Value> = (1..=10)
        .map(|i| json!({"action": "read", "path": "src/big.txt", "start": i, "lines": 1}))
        .collect();
    script.push(json!({"action": "done", "files": ["src/big.txt"]}));
    let model = ScriptedModel::actions(script);
    let (outcome, ui, id) = start_and_run(&fx, &model, project(None, None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Stopped, "{}", ui.text());
    assert_eq!(stop_reason(&fx, &id).as_deref(), Some("locate_no_facts"));
    let seen = model.seen();
    assert_eq!(seen.len(), 11);
    assert!(seen[..10].iter().all(|s| s.require_action.is_none() && !s.require_notes));
    assert_eq!(seen[10].require_action.as_deref(), Some("done"));
    assert!(seen[10].require_notes);
    assert!(seen[10].messages.last().unwrap().content.contains("2 left"));
}

/// 0003 "完成的最小条件": an edit that did not match, then `step_done` on unchanged code
/// whose checks pass, is not `passed` (seen in D4: classify-rewrite-tests).
#[tokio::test]
async fn passing_checks_without_a_change_are_unverified() {
    let fx = fixture();
    let mut script = quick_locate();
    script.push(json!({"action": "edit", "path": "src/config.txt",
                       "search": "retries = \\\"3\\\"", "replace": "retries = 4"}));
    script.push(json!({"action": "step_done"}));
    let model = ScriptedModel::actions(script);
    let (outcome, ui, id) =
        start_and_run(&fx, &model, project(Some("retries"), Some("name")), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Unverified, "{}", ui.text());
    assert_eq!(config_text(&fx), CONFIG);
    let session = Session::open(&fx.data, &id).unwrap();
    assert_eq!(session.state().outcome, Some(Outcome::Unverified));
    assert!(session.state().changes.is_empty());
    let text = ui.text();
    assert!(text.contains("Outcome: unverified"), "{text}");
    assert!(text.contains("No change was applied"), "{text}");
    let overall_passed = events(&fx, &id)
        .iter()
        .filter(|e| e.kind == EventKind::Check && e.data["scope"] == "overall" && e.data["passed"] == true)
        .count();
    assert_eq!(overall_passed, 2);
    let end = events(&fx, &id)
        .into_iter()
        .rev()
        .find(|e| e.data["outcome"].is_string())
        .unwrap();
    assert_eq!(end.data["outcome"], "unverified");
}

/// 0003 §3.2: a `note` repeating one of its own `notes` is recorded once; a note with
/// `end` but no `start` takes the latest read of that file, not line 1.
#[tokio::test]
async fn note_repeating_its_notes_is_recorded_once() {
    let fx = fixture();
    let big: String = (1..=30).map(|i| format!("line {i}\n")).collect();
    add_file(&fx, "src/big.txt", &big);
    let model = ScriptedModel::actions([
        json!({"action": "read", "path": "src/big.txt", "start": 11, "lines": 10}),
        json!({"action": "read", "path": "src/config.txt"}),
        json!({"action": "note", "text": "the value is held here", "file": "src/big.txt", "end": 16,
               "notes": [{"text": "The value is held here.", "file": "src/big.txt", "start": 14, "end": 15}]}),
        json!({"action": "done", "files": ["src/big.txt"]}),
        json!({"action": "step_done"}),
    ]);
    let (outcome, ui, id) = start_and_run(&fx, &model, project(None, None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Unverified, "{}", ui.text());
    let facts = Session::open(&fx.data, &id).unwrap().state().facts.clone();
    assert_eq!(facts.len(), 1, "{facts:#?}");
    let loc = facts[0].loc.as_ref().unwrap();
    assert_eq!((loc.start, loc.end), (14, 15));
    let seen = model.seen();
    assert!(
        seen[3].messages.iter().any(|m| m.content.contains("not recorded twice")),
        "{:#?}",
        seen[3].messages
    );
}

/// A check that reports a missing word for each of `words` absent from
/// `src/config.txt`: all of them (`mode = "all"`), or only the first (`"first"`).
fn word_check(fx: &Fx, mode: &str, words: &[&str]) -> Project {
    std::fs::write(
        fx.ws.root().join("seq.bat"),
        "@echo off\r\nset mode=%~1\r\nset failed=0\r\nshift\r\n:loop\r\nif \"%~1\"==\"\" goto end\r\nfindstr /C:\"%~1\" src\\config.txt >nul\r\nif errorlevel 1 goto missing\r\nshift\r\ngoto loop\r\n:missing\r\necho src\\config.txt:2: error: missing %~1\r\nset failed=1\r\nif \"%mode%\"==\"first\" goto end\r\nshift\r\ngoto loop\r\n:end\r\nexit /b %failed%\r\n",
    )
    .unwrap();
    std::fs::write(
        fx.ws.root().join("seq.sh"),
        "mode=$1; shift; failed=0\nfor w in \"$@\"; do\n  if ! grep -q \"$w\" src/config.txt; then echo \"src/config.txt:2: error: missing $w\"; failed=1; [ \"$mode\" = first ] && break; fi\ndone\nexit $failed\n",
    )
    .unwrap();
    git(fx.ws.root(), &["add", "-A"]);
    git(fx.ws.root(), &["commit", "-q", "-m", "checks"]);
    let mut argv: Vec<String> = if cfg!(windows) {
        ["cmd", "/d", "/c", "seq.bat"].map(str::to_owned).to_vec()
    } else {
        ["sh", "seq.sh"].map(str::to_owned).to_vec()
    };
    argv.push(mode.to_owned());
    argv.extend(words.iter().map(|w| (*w).to_owned()));
    Project {
        check_build: Some(argv),
        check_test: None,
        conventions: String::new(),
    }
}

fn edit(search: &str, replace: &str) -> Value {
    json!({"action": "edit", "path": "src/config.txt", "search": search,
           "replace": replace, "verify": "build"})
}

/// 0003 §3.5 (54k live-output): failures whose errors are all new while the previous
/// ones are gone are the model converging; they do not count toward K_fix (3).
#[tokio::test]
async fn converging_check_failures_do_not_count_toward_k_fix() {
    let fx = fixture();
    let project = word_check(&fx, "first", &["wone", "wtwo", "wthree", "wfour"]);
    let mut script = quick_locate();
    script.push(edit("# end", "# end\nzzz")); // missing wone: counted (1)
    script.push(edit("zzz", "wone")); // missing wtwo: not counted
    script.push(edit("wone", "wone\nwtwo")); // missing wthree: not counted
    script.push(edit("wtwo", "wtwo\nwthree")); // missing wfour: not counted
    let mut last = edit("wthree", "wthree\nwfour");
    last["finish"] = json!(true);
    script.push(last);
    let model = ScriptedModel::actions(script);
    let (outcome, ui, id) = start_and_run(&fx, &model, project, cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Passed, "{}", ui.text());
    let session = Session::open(&fx.data, &id).unwrap();
    assert_eq!(session.state().plan[0].attempts, 1);
    let failed = events(&fx, &id)
        .iter()
        .filter(|e| e.kind == EventKind::Check && e.data["passed"] == false)
        .count();
    assert_eq!(failed, 4);
    let not_counted = events(&fx, &id)
        .iter()
        .filter(|e| e.data["k_fix"] == "not_counted")
        .count();
    assert_eq!(not_counted, 3);
    let seen = model.seen();
    assert!(
        seen[2].messages.iter().any(|m| m.content.contains("failed checks in this step: 1 of 3")),
        "{:#?}",
        seen[2].messages
    );
    assert!(seen[3].messages.iter().any(|m| m.content.contains("not counted")));
}

/// A failure that keeps one of the previous errors counts (here the third stops).
#[tokio::test]
async fn partially_overlapping_check_failures_count() {
    let fx = fixture();
    let project = word_check(&fx, "all", &["wone", "wtwo", "wthree"]);
    let mut script = quick_locate();
    script.push(edit("# end", "# end\nwone")); // missing {wtwo, wthree}
    script.push(edit("wone", "wtwo")); // missing {wone, wthree}
    script.push(edit("wtwo", "wthree")); // missing {wone, wtwo}
    let model = ScriptedModel::actions(script);
    let (outcome, ui, id) = start_and_run(&fx, &model, project, cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Stopped, "{}", ui.text());
    assert_eq!(stop_reason(&fx, &id).as_deref(), Some("k_fix"));
    let session = Session::open(&fx.data, &id).unwrap();
    assert_eq!(session.state().plan[0].attempts, 3);
}

#[test]
fn error_sets_are_normalized_and_compared() {
    use cl_stage::engine::{converging, error_signatures};
    use cl_tools::ExtractedError;
    let err = |file: &str, line: usize, message: &str| ExtractedError {
        file: Some(file.into()),
        line: Some(line),
        message: message.into(),
    };
    // live-output (54k): E0063 Settings → E0609 Profile → E0063 Profile, each in turn.
    let a = error_signatures(&[err(
        "src/config/mod.rs",
        1080,
        "error[E0063]: missing field `show_reasoning` in initializer of `Settings`",
    )]);
    let b = error_signatures(&[err(
        "src/config/mod.rs",
        1102,
        "error[E0609]: no field `show_reasoning` on type `Profile`",
    )]);
    let c = error_signatures(&[err(
        "src/config/mod.rs",
        420,
        "error[E0063]: missing field `show_reasoning` in initializer of `Profile`\n  note: x",
    )]);
    assert!(!converging(None, &a));
    assert!(converging(Some(&a), &b));
    assert!(converging(Some(&b), &c));
    // The same error at a moved line is the same error.
    let a_moved = error_signatures(&[err(
        "src\\config\\mod.rs",
        1090,
        "error[E0063]:  missing field `show_reasoning` in initializer of `Settings`",
    )]);
    assert_eq!(a, a_moved);
    assert!(!converging(Some(&a), &a_moved));
    let mut ab = a.clone();
    ab.extend(b.clone());
    assert!(!converging(Some(&ab), &b));
    assert!(!converging(Some(&a), &Default::default()));
}

/// 0003 §6 (54k critical-paths read safety.rs 1-600 in 100-line steps): the third read
/// in a row just below the previous one gets the file outline first; jumps and a read
/// that finishes the file do not.
#[tokio::test]
async fn third_sequential_read_gets_the_outline() {
    let fx = fixture();
    let big: String = (1..=300)
        .map(|i| {
            if i % 20 == 1 {
                format!("pub fn handler_{i}() {{\n")
            } else {
                format!("    // line {i}\n")
            }
        })
        .collect();
    add_file(&fx, "src/big.rs", &big);
    let small: String = (1..=120).map(|i| format!("fn s{i}() {{}}\n")).collect();
    add_file(&fx, "src/small.rs", &small);
    let read = |path: &str, start: u64, lines: u64| {
        json!({"action": "read", "path": path, "start": start, "lines": lines})
    };
    let model = ScriptedModel::actions([
        read("src/big.rs", 1, 50),
        read("src/big.rs", 51, 50),
        json!({"action": "search", "pattern": "handler_41"}), // does not break the run
        read("src/big.rs", 105, 50), // third, starts within 10 lines: outline
        read("src/big.rs", 200, 20), // jump
        read("src/small.rs", 1, 50),
        read("src/small.rs", 51, 50),
        read("src/small.rs", 101, 50), // third, but nothing is left unread
        json!({"action": "done", "files": ["src/big.rs"],
               "notes": [{"text": "handler_201 is here", "file": "src/big.rs", "start": 201, "end": 210}]}),
        json!({"action": "step_done"}),
    ]);
    let (outcome, ui, id) = start_and_run(&fx, &model, project(None, None), cfg()).await;
    assert_eq!(outcome.unwrap(), Outcome::Unverified, "{}", ui.text());
    let outlines: Vec<u64> = events(&fx, &id)
        .iter()
        .filter(|e| e.data["nudge"] == "outline")
        .map(|e| e.data["action_no"].as_u64().unwrap())
        .collect();
    assert_eq!(outlines, [4]);
    let seen = model.seen();
    let obs = seen[4]
        .messages
        .iter()
        .find(|m| m.content.contains("[大纲] src/big.rs"))
        .map(|m| m.content.clone())
        .unwrap_or_else(|| panic!("{:#?}", seen[4].messages));
    assert!(obs.contains("[大纲] src/big.rs（共 300 行）的定义：\n  1: pub fn handler_1()\n  21: pub fn handler_21()"), "{obs}");
    assert!(obs.contains("按大纲直接读目标定义所在的行"), "{obs}");
    assert!(obs.contains("src/big.rs  第 105-154 行"), "{obs}");
}
