//! Cross-module tests: fault injection of the write order, shell snapshots, undo,
//! sessions.

use std::path::Path;

use cl_infra::Workspace;

use crate::{
    ops::{CrashPoint, set_crash_point},
    *,
};

struct Env {
    _dir: tempfile::TempDir,
    data: DataDir,
    ws: Workspace,
}

fn env() -> Env {
    let dir = tempfile::tempdir().unwrap();
    let root = dir.path().join("ws");
    std::fs::create_dir_all(root.join("src")).unwrap();
    let data = DataDir::open(dir.path().join("data")).unwrap();
    let ws = Workspace::open(&root).unwrap();
    Env {
        _dir: dir,
        data,
        ws,
    }
}

fn run_git(dir: &Path, args: &[&str]) {
    let status = std::process::Command::new("git")
        .args(args)
        .current_dir(cl_infra::paths::plain(dir))
        .stdout(std::process::Stdio::null())
        .stderr(std::process::Stdio::null())
        .status()
        .unwrap();
    assert!(status.success(), "git {args:?}");
}

/// Makes the workspace a repository with `files` committed.
fn git_repo(ws: &Workspace, files: &[(&str, &str)]) {
    let root = ws.root();
    run_git(root, &["init", "-q"]);
    for (key, value) in [
        ("user.name", "t"),
        ("user.email", "t@example.com"),
        ("core.autocrlf", "false"),
        ("commit.gpgsign", "false"),
    ] {
        run_git(root, &["config", key, value]);
    }
    for (file, content) in files {
        write(ws, file, content.as_bytes());
    }
    run_git(root, &["add", "-A"]);
    run_git(root, &["commit", "-q", "-m", "init"]);
}

fn write(ws: &Workspace, rel: &str, bytes: &[u8]) {
    let path = util::join_rel(ws.root(), rel);
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(path, bytes).unwrap();
}

fn read(ws: &Workspace, rel: &str) -> Option<Vec<u8>> {
    std::fs::read(util::join_rel(ws.root(), rel)).ok()
}

fn edit(session: &mut Session, kind: OpKind, rel: &str, bytes: &[u8]) {
    let path = session.workspace().resolve(rel).unwrap();
    let op = session
        .prepare_file_op(kind, &path, bytes.to_vec())
        .unwrap();
    session.apply(op).unwrap();
    session.commit().unwrap();
}

/// Runs prepare/apply/commit of an edit `a.txt: old -> new`, crashing at `point`, then
/// "restarts" (reopens from disk), optionally after the user changed the file, and
/// recovers.
fn crash_and_recover(point: CrashPoint, tamper: Option<&[u8]>) -> (Env, Session, Recovery) {
    let env = env();
    write(&env.ws, "a.txt", b"old");
    let mut session = Session::create(&env.data, &env.ws, "change a").unwrap();
    set_crash_point(Some(point));
    let path = env.ws.resolve("a.txt").unwrap();
    let result = session
        .prepare_file_op(OpKind::Edit, &path, b"new".to_vec())
        .and_then(|op| session.apply(op))
        .and_then(|()| session.commit().map(|_| ()));
    set_crash_point(None);
    assert!(result.is_err(), "{point:?} should have crashed");
    let id = session.id().to_owned();
    drop(session);
    if let Some(bytes) = tamper {
        write(&env.ws, "a.txt", bytes);
    }
    let mut session = Session::open(&env.data, &id).unwrap();
    let recovery = session.recover().unwrap();
    (env, session, recovery)
}

#[test]
fn fault_injection_matches_the_recovery_table() {
    // After step 1: nothing persisted.
    let (env, s, r) = crash_and_recover(CrashPoint::AfterCompute, None);
    assert_eq!(r.outcome, RecoveryOutcome::Clean);
    assert!(r.orphans_removed.is_empty() && s.state().current_op.is_none());
    assert_eq!(read(&env.ws, "a.txt").unwrap(), b"old");

    // After step 2: orphan checkpoint, deleted.
    let (env, s, r) = crash_and_recover(CrashPoint::AfterCheckpoint, None);
    assert_eq!(r.outcome, RecoveryOutcome::Clean);
    assert_eq!(r.orphans_removed, ["op-0001"]);
    assert!(!s.paths().checkpoint("op-0001").exists());
    assert_eq!(read(&env.ws, "a.txt").unwrap(), b"old");

    // After step 3: prepared, hashes == before -> discarded.
    let (env, s, r) = crash_and_recover(CrashPoint::AfterPrepared, None);
    assert_eq!(
        r.outcome,
        RecoveryOutcome::NotApplied {
            op_id: "op-0001".into()
        }
    );
    assert!(s.state().current_op.is_none() && s.state().changes.is_empty());
    assert!(!s.paths().checkpoint("op-0001").exists());
    assert_eq!(read(&env.ws, "a.txt").unwrap(), b"old");

    // After steps 4 and 5: hashes == expected after -> applied; checks re-run, commit.
    for point in [CrashPoint::AfterWrite, CrashPoint::AfterApplied] {
        let (env, mut s, r) = crash_and_recover(point, None);
        assert_eq!(
            r.outcome,
            RecoveryOutcome::Applied {
                op_id: "op-0001".into()
            }
        );
        assert_eq!(
            s.state().current_op.as_ref().unwrap().state,
            OpState::Applied
        );
        assert_eq!(read(&env.ws, "a.txt").unwrap(), b"new");
        assert_eq!(s.commit().unwrap().len(), 1);
    }

    // After step 6: committed, nothing to do; the checkpoint stays for undo.
    let (_env, s, r) = crash_and_recover(CrashPoint::AfterCommit, None);
    assert_eq!(r.outcome, RecoveryOutcome::Clean);
    assert!(r.orphans_removed.is_empty());
    assert_eq!(s.state().changes.len(), 1);
    assert!(s.paths().checkpoint("op-0001").join("meta.json").exists());
}

#[test]
fn external_modification_is_a_conflict_and_never_overwritten() {
    for point in [
        CrashPoint::AfterPrepared,
        CrashPoint::AfterWrite,
        CrashPoint::AfterApplied,
    ] {
        let (env, mut s, r) = crash_and_recover(point, Some(b"user"));
        let RecoveryOutcome::Conflict { op_id, files } = &r.outcome else {
            panic!("{point:?}: {r:?}");
        };
        assert_eq!(op_id, "op-0001");
        assert_eq!(files.len(), 1);
        assert_eq!(files[0].file, "a.txt");
        assert_eq!(files[0].actual, util::hash_bytes(b"user"));
        assert_eq!(read(&env.ws, "a.txt").unwrap(), b"user");
        // Recovering again changes nothing.
        assert!(matches!(
            s.recover().unwrap().outcome,
            RecoveryOutcome::Conflict { .. }
        ));
        assert_eq!(read(&env.ws, "a.txt").unwrap(), b"user");
        // The user decides: restore the checkpoint, or keep the workspace.
        if point == CrashPoint::AfterWrite {
            s.revert().unwrap();
            assert_eq!(read(&env.ws, "a.txt").unwrap(), b"old");
        } else {
            s.resolve_conflict_keep().unwrap();
            assert_eq!(read(&env.ws, "a.txt").unwrap(), b"user");
        }
        assert!(s.state().current_op.is_none() && s.state().changes.is_empty());
    }
}

#[test]
fn a_crash_while_creating_nested_files_leaves_no_directories() {
    let env = env();
    let mut session = Session::create(&env.data, &env.ws, "new file").unwrap();
    let path = env.ws.resolve("src/a/b/new.rs").unwrap();
    let op = session
        .prepare_file_op(OpKind::Write, &path, b"x".to_vec())
        .unwrap();
    // A crash in step 4 after the directories were made, before the rename.
    std::fs::create_dir_all(util::join_rel(env.ws.root(), "src/a/b")).unwrap();
    drop(op);
    let id = session.id().to_owned();
    drop(session);
    let mut session = Session::open(&env.data, &id).unwrap();
    assert!(matches!(
        session.recover().unwrap().outcome,
        RecoveryOutcome::NotApplied { .. }
    ));
    assert!(!util::join_rel(env.ws.root(), "src/a").exists());
    assert!(util::join_rel(env.ws.root(), "src").exists());
}

#[test]
fn shell_snapshot_diff_reports_changes_and_restorability() {
    let env = env();
    git_repo(
        &env.ws,
        &[
            ("a.txt", "a\n"),
            ("b.txt", "b\n"),
            ("c.txt", "c\n"),
            ("same.txt", "s\n"),
        ],
    );
    write(&env.ws, "b.txt", b"b dirty\n");
    write(&env.ws, "u.txt", b"untracked\n");
    let mut session = Session::create(&env.data, &env.ws, "run").unwrap();
    session.prepare_shell_op("tool --fix").unwrap();
    // "The command": changes a clean file and a dirty one, deletes one, creates one.
    write(&env.ws, "a.txt", b"a changed\n");
    write(&env.ws, "b.txt", b"b dirtier\n");
    std::fs::remove_file(util::join_rel(env.ws.root(), "c.txt")).unwrap();
    write(&env.ws, "sub/n.txt", b"new\n");
    let effects = session.finish_shell_op().unwrap();
    assert!(effects.known);
    let got: Vec<(&str, FileEffect, bool)> = effects
        .files
        .iter()
        .map(|c| (c.file.as_str(), c.effect, c.restorable))
        .collect();
    assert_eq!(
        got,
        [
            ("a.txt", FileEffect::Modified, true),
            ("b.txt", FileEffect::Modified, false),
            ("c.txt", FileEffect::Deleted, true),
            ("sub/n.txt", FileEffect::Created, false),
        ]
    );
    assert_eq!(effects.files[0].before_hash, util::hash_bytes(b"a\n"));
    let changes = session.commit().unwrap();
    assert!(changes.iter().all(|c| c.kind == ChangeKind::Shell));
    assert_eq!(changes.len(), 4);
}

#[test]
fn an_interrupted_shell_op_is_reported_not_replayed() {
    let env = env();
    git_repo(&env.ws, &[("a.txt", "a\n")]);
    let mut session = Session::create(&env.data, &env.ws, "run").unwrap();
    let op_id = session.prepare_shell_op("make").unwrap();
    write(&env.ws, "a.txt", b"half\n");
    let id = session.id().to_owned();
    drop(session);
    let mut session = Session::open(&env.data, &id).unwrap();
    let recovery = session.recover().unwrap();
    let RecoveryOutcome::ShellUncertain {
        op_id: got,
        effects,
    } = recovery.outcome
    else {
        panic!("{recovery:?}");
    };
    assert_eq!(got, op_id);
    assert_eq!(effects.files.len(), 1);
    assert_eq!(effects.files[0].file, "a.txt");
    // The user chooses to undo these files.
    let report = session.revert().unwrap();
    assert_eq!(report.restored, ["a.txt"]);
    assert_eq!(read(&env.ws, "a.txt").unwrap(), b"a\n");
    assert!(session.state().current_op.is_none());
}

#[test]
fn non_git_shell_effects_are_unknown() {
    let env = env();
    let mut session = Session::create(&env.data, &env.ws, "run").unwrap();
    assert!(session.state().baseline.is_none());
    session.prepare_shell_op("make").unwrap();
    let effects = session.finish_shell_op().unwrap();
    assert!(!effects.known);
    session.commit().unwrap();
    let report = session.undo(UndoScope::Task, true).unwrap();
    assert!(report.shell_effects_unknown);
    assert!(session.state().changes.is_empty());
}

#[test]
fn undo_walks_chains_and_removes_created_files_and_dirs() {
    let env = env();
    let original = b"line one\r\nline two\r\n\xef\xbb\xbfmixed\n";
    write(&env.ws, "a.txt", original);
    let mut session = Session::create(&env.data, &env.ws, "edits").unwrap();
    edit(&mut session, OpKind::Edit, "a.txt", b"first\r\n");
    edit(&mut session, OpKind::Edit, "a.txt", b"second\r\n");
    edit(
        &mut session,
        OpKind::Write,
        "src/new/deep/f.rs",
        b"fn f() {}\n",
    );
    edit(&mut session, OpKind::Edit, "a.txt", b"third\r\n");
    assert_eq!(session.state().changes.len(), 4);
    assert_eq!(session.state().changes[2].kind, ChangeKind::Create);
    let report = session.undo(UndoScope::Task, false).unwrap();
    assert!(report.conflicts.is_empty());
    assert_eq!(read(&env.ws, "a.txt").unwrap(), original);
    assert_eq!(report.restored, ["a.txt"]);
    assert_eq!(report.deleted, ["src/new/deep/f.rs"]);
    assert_eq!(report.removed_dirs, ["src/new/deep", "src/new"]);
    assert!(read(&env.ws, "src/new/deep/f.rs").is_none());
    assert!(!util::join_rel(env.ws.root(), "src/new").exists());
    assert!(util::join_rel(env.ws.root(), "src").is_dir());
    assert!(session.state().changes.is_empty());
    assert!(
        std::fs::read_dir(session.paths().checkpoints())
            .unwrap()
            .next()
            .is_none()
    );
}

#[test]
fn undo_stops_on_external_modification() {
    let env = env();
    write(&env.ws, "a.txt", b"orig");
    write(&env.ws, "b.txt", b"orig b");
    let mut session = Session::create(&env.data, &env.ws, "edits").unwrap();
    edit(&mut session, OpKind::Edit, "a.txt", b"task");
    edit(&mut session, OpKind::Edit, "b.txt", b"task b");
    write(&env.ws, "a.txt", b"user");
    let report = session.undo(UndoScope::Task, false).unwrap();
    assert_eq!(report.conflicts.len(), 1);
    assert_eq!(report.conflicts[0].file, "a.txt");
    // Nothing was touched, including the file without a conflict.
    assert_eq!(read(&env.ws, "a.txt").unwrap(), b"user");
    assert_eq!(read(&env.ws, "b.txt").unwrap(), b"task b");
    assert_eq!(session.state().changes.len(), 2);
}

#[test]
fn undo_by_step_refuses_files_a_later_step_changed() {
    let env = env();
    write(&env.ws, "a.txt", b"0");
    let mut session = Session::create(&env.data, &env.ws, "steps").unwrap();
    edit(&mut session, OpKind::Edit, "a.txt", b"1");
    edit(&mut session, OpKind::Write, "b.txt", b"1");
    session.update(|s| s.step = 2).unwrap();
    edit(&mut session, OpKind::Edit, "a.txt", b"2");
    assert!(session.undo(UndoScope::Step(1), false).is_err());
    let report = session.undo(UndoScope::Step(2), false).unwrap();
    assert_eq!(report.restored, ["a.txt"]);
    assert_eq!(read(&env.ws, "a.txt").unwrap(), b"1");
    let report = session.undo(UndoScope::Step(1), false).unwrap();
    assert_eq!(report.deleted, ["b.txt"]);
    assert_eq!(read(&env.ws, "a.txt").unwrap(), b"0");
}

#[test]
fn whole_task_undo_keeps_preexisting_changes_and_reports_shell_leftovers() {
    let env = env();
    git_repo(
        &env.ws,
        &[
            ("src/a.rs", "fn a() {}\n"),
            ("src/b.rs", "fn b() {}\n"),
            ("src/c.rs", "fn c() {}\n"),
            ("src/d.rs", "fn d() {}\n"),
        ],
    );
    // Uncommitted work from before the task.
    write(&env.ws, "src/d.rs", b"fn d() { /* wip */ }\n");
    write(&env.ws, "notes.txt", b"todo\n");
    write(&env.ws, "src/b.rs", b"fn b() { /* wip */ }\r\n");

    let mut session = Session::create(&env.data, &env.ws, "refactor").unwrap();
    let baseline = session.state().baseline.clone().unwrap();
    assert!(baseline.head.is_some());
    let mut dirty: Vec<&str> = baseline.dirty.iter().map(|e| e.file.as_str()).collect();
    dirty.sort();
    assert_eq!(dirty, ["notes.txt", "src/b.rs", "src/d.rs"]);

    edit(&mut session, OpKind::Edit, "src/a.rs", b"fn a() { 1 }\n");
    edit(&mut session, OpKind::Edit, "src/b.rs", b"fn b() { 2 }\r\n");
    edit(
        &mut session,
        OpKind::Write,
        "src/gen/x.rs",
        b"// generated\n",
    );
    session.prepare_shell_op("cargo fmt").unwrap();
    write(&env.ws, "src/c.rs", b"fn c() {\n}\n");
    write(&env.ws, "src/a.rs", b"fn a() {\n    1\n}\n");
    let effects = session.finish_shell_op().unwrap();
    assert_eq!(effects.files.len(), 2);
    session.commit().unwrap();

    // Without the flag shell changes are only listed, and a.rs (whose chain ends with
    // the shell op) is left alone.
    let report = session.undo(UndoScope::Task, false).unwrap();
    assert!(report.conflicts.is_empty());
    let mut leftovers: Vec<(&str, bool)> = report
        .shell_leftovers
        .iter()
        .map(|l| (l.file.as_str(), l.restorable))
        .collect();
    leftovers.sort();
    // a.rs was dirty (by the task's own edit) before the command: not restorable.
    assert_eq!(leftovers, [("src/a.rs", false), ("src/c.rs", true)]);
    assert_eq!(
        read(&env.ws, "src/b.rs").unwrap(),
        b"fn b() { /* wip */ }\r\n"
    );
    assert!(read(&env.ws, "src/gen/x.rs").is_none());
    let check = report.baseline.unwrap();
    assert!(check.preexisting_changed.is_empty(), "{check:?}");
    assert!(check.touched_differs.is_empty(), "{check:?}");

    // With the flag c.rs comes back from HEAD; a.rs stays a reported leftover.
    let report = session.undo(UndoScope::Task, true).unwrap();
    assert_eq!(report.shell_restored, ["src/c.rs"]);
    assert_eq!(read(&env.ws, "src/c.rs").unwrap(), b"fn c() {}\n");
    assert_eq!(report.shell_leftovers.len(), 1);
    let check = report.baseline.unwrap();
    assert!(!check.head_changed);
    let mut intact = check.preexisting_intact.clone();
    intact.sort();
    assert_eq!(intact, ["notes.txt", "src/b.rs", "src/d.rs"]);
    assert_eq!(check.touched_restored, ["src/c.rs"]);
    assert_eq!(
        read(&env.ws, "src/d.rs").unwrap(),
        b"fn d() { /* wip */ }\n"
    );
    assert_eq!(read(&env.ws, "notes.txt").unwrap(), b"todo\n");
}

#[test]
fn whole_task_undo_in_a_dirty_repo_returns_to_the_baseline() {
    let env = env();
    git_repo(
        &env.ws,
        &[
            ("src/a.rs", "a\n"),
            ("src/c.rs", "c\n"),
            ("src/d.rs", "d\n"),
        ],
    );
    write(&env.ws, "src/d.rs", b"d wip\n");
    write(&env.ws, "notes.txt", b"untracked\n");
    let mut session = Session::create(&env.data, &env.ws, "task").unwrap();
    edit(&mut session, OpKind::Edit, "src/a.rs", b"a1\n");
    edit(&mut session, OpKind::Edit, "src/d.rs", b"d task\n");
    edit(&mut session, OpKind::Write, "src/new/x.rs", b"x\n");
    session.prepare_shell_op("touch-c").unwrap();
    write(&env.ws, "src/c.rs", b"c by shell\n");
    session.finish_shell_op().unwrap();
    session.commit().unwrap();
    let report = session.undo(UndoScope::Task, true).unwrap();
    assert!(report.conflicts.is_empty() && report.shell_leftovers.is_empty());
    assert_eq!(read(&env.ws, "src/a.rs").unwrap(), b"a\n");
    assert_eq!(read(&env.ws, "src/c.rs").unwrap(), b"c\n");
    assert_eq!(read(&env.ws, "src/d.rs").unwrap(), b"d wip\n");
    assert_eq!(read(&env.ws, "notes.txt").unwrap(), b"untracked\n");
    assert!(!util::join_rel(env.ws.root(), "src/new").exists());
    let check = report.baseline.unwrap();
    let mut intact = check.preexisting_intact.clone();
    intact.sort();
    assert_eq!(intact, ["notes.txt", "src/d.rs"]);
    let mut touched = check.touched_restored.clone();
    touched.sort();
    assert_eq!(
        touched,
        ["src/a.rs", "src/c.rs", "src/d.rs", "src/new/x.rs"]
    );
    assert!(check.touched_differs.is_empty() && check.preexisting_changed.is_empty());
    assert!(session.state().changes.is_empty());
}

#[test]
fn facts_are_numbered_limited_and_rechecked() {
    let env = env();
    write(&env.ws, "src/a.rs", b"fn main() {\n    run();\n}\n");
    write(&env.ws, "src/b.rs", b"fn b() {}\n");
    let mut session = Session::create(&env.data, &env.ws, "facts").unwrap();
    let plain = |kind, text: String| NewFact {
        kind,
        text,
        loc: None,
        snippet: None,
        symbol: None,
    };
    assert!(matches!(
        session.add_fact(plain(FactKind::User, "x".repeat(FACT_MAX_CHARS + 1))),
        Err(FactError::TooLong { chars: 301 })
    ));
    assert!(matches!(
        session.add_fact(plain(FactKind::Code, "x".into())),
        Err(FactError::MissingLoc)
    ));
    let code = |file: &str, snippet: &str| NewFact {
        kind: FactKind::Code,
        text: format!("{file} matters"),
        loc: Some(Loc {
            file: file.into(),
            start: 2,
            end: 2,
        }),
        snippet: Some(snippet.into()),
        symbol: None,
    };
    assert_eq!(
        session.add_fact(code("src/a.rs", "    run();")).unwrap(),
        "F1"
    );
    assert_eq!(
        session.add_fact(code("src/b.rs", "fn b() {}")).unwrap(),
        "F2"
    );
    let assumption = plain(FactKind::Assumption, "非交互模式".into());
    assert_eq!(session.add_fact(assumption).unwrap(), "F3");
    // The task edits a.rs (the snippet moves down a line); someone else edits b.rs.
    edit(
        &mut session,
        OpKind::Edit,
        "src/a.rs",
        b"// header\nfn main() {\n    run();\n}\n",
    );
    write(&env.ws, "src/b.rs", b"fn b() {}\n// external\n");
    let check = session.check_facts().unwrap();
    assert_eq!(
        (check.relocated, check.newly_stale, check.stale_total),
        (1, 1, 1)
    );
    let facts = &session.state().facts;
    assert_eq!(facts[0].loc.as_ref().unwrap().start, 3);
    assert!(!facts[0].stale && facts[1].stale && !facts[2].stale);
    let input = session.task_card_input();
    assert_eq!(input.facts.len(), 3);
    let card = cl_budget::build_task_card(&input, 10_000, &|text: &str| text.len() / 4 + 1);
    assert_eq!(card.stale_facts, 1);
}

#[test]
fn sessions_list_resume_and_drop() {
    let env = env();
    write(&env.ws, "a.txt", b"0");
    let key = cl_infra::paths::key(env.ws.root());
    let mut first = Session::create(
        &env.data,
        &env.ws,
        "a long request that certainly exceeds forty columns of text",
    )
    .unwrap();
    edit(&mut first, OpKind::Edit, "a.txt", b"1");
    first.finish(Stage::Stopped, Outcome::Stopped).unwrap();
    let first_id = first.id().to_owned();
    drop(first);
    let list = list_sessions(&env.data, &key).unwrap();
    assert_eq!(list.len(), 1);
    assert_eq!(list[0].stage, Stage::Stopped);
    assert_eq!(list[0].progress, "0/1");
    assert!(cl_infra::text::width(&list[0].request) <= 40);
    assert!(list_sessions(&env.data, "elsewhere").unwrap().is_empty());

    let resumed = resume(&env.data, &env.ws, None).unwrap();
    assert_eq!(resumed.session.id(), first_id);
    assert_eq!(resumed.recovery.outcome, RecoveryOutcome::Clean);
    assert_eq!(resumed.session.state().stage, Stage::Execute);
    assert!(resumed.session.state().outcome.is_none());
    // The lock is held: a second resume fails and the session cannot be dropped.
    assert!(resume(&env.data, &env.ws, Some(&first_id)).is_err());
    assert!(drop_info(&env.data, &first_id).unwrap().in_use);
    drop(resumed);
    let info = drop_info(&env.data, &first_id).unwrap();
    assert!(info.has_undoable_changes && !info.in_use);
    drop_session(&env.data, &first_id).unwrap();
    assert!(list_sessions(&env.data, &key).unwrap().is_empty());
}

#[test]
fn resume_reports_external_changes() {
    let env = env();
    write(&env.ws, "a.txt", b"0");
    let mut session = Session::create(&env.data, &env.ws, "r").unwrap();
    edit(&mut session, OpKind::Edit, "a.txt", b"1");
    let id = session.id().to_owned();
    drop(session);
    write(&env.ws, "a.txt", b"user");
    let resumed = resume(&env.data, &env.ws, Some(&id)).unwrap();
    assert_eq!(resumed.external_changes, ["a.txt"]);
}
