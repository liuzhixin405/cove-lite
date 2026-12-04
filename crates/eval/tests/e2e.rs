//! End to end: a throwaway git repo with one task, run through the real runner with fake agents.

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;

use cl_eval::agent::AgentKind;
use cl_eval::runner::{self, RunConfig};
use cl_eval::validate;
use cl_eval::verdict::Verdict;

fn git(cwd: &Path, args: &[&str]) -> String {
    let out = Command::new("git")
        .current_dir(cwd)
        .args(args)
        .output()
        .expect("git");
    assert!(
        out.status.success(),
        "git {args:?}: {}",
        String::from_utf8_lossy(&out.stderr)
    );
    String::from_utf8_lossy(&out.stdout).into_owned()
}

struct Fixture {
    root: PathBuf,
    tasks: PathBuf,
    repos: PathBuf,
    repo: PathBuf,
}

fn fixture(name: &str) -> Fixture {
    let root = PathBuf::from(env!("CARGO_TARGET_TMPDIR"))
        .join(format!("e2e-{name}-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let repo = root.join("repo");
    fs::create_dir_all(&repo).unwrap();
    git(&repo, &["init", "-q"]);
    git(&repo, &["config", "core.autocrlf", "false"]);
    git(&repo, &["config", "user.name", "eval"]);
    git(&repo, &["config", "user.email", "eval@example.invalid"]);
    fs::write(repo.join("result.txt"), "BROKEN\n").unwrap();
    git(&repo, &["add", "-A"]);
    git(&repo, &["commit", "-q", "-m", "init"]);
    let commit = git(&repo, &["rev-parse", "HEAD"]).trim().to_string();

    // Reference answer: modify one file, add another.
    fs::write(repo.join("result.txt"), "FIXED\n").unwrap();
    fs::write(repo.join("added.txt"), "new\n").unwrap();
    git(&repo, &["add", "-A"]);
    let patch = git(&repo, &["diff", "--cached"]);
    git(&repo, &["reset", "-q", "--hard"]);
    git(&repo, &["clean", "-fdq"]);

    let tasks = root.join("eval").join("tasks");
    let t = tasks.join("fix-result");
    fs::create_dir_all(t.join("hidden").join("expect")).unwrap();
    fs::write(
        t.join("hidden").join("expect").join("result.txt"),
        "FIXED\n",
    )
    .unwrap();
    fs::write(t.join("hidden").join("expect").join("added.txt"), "new\n").unwrap();
    fs::write(t.join("patch.diff"), patch).unwrap();
    fs::write(
        t.join("prompt.md"),
        "Make result.txt say FIXED and add added.txt.\n",
    )
    .unwrap();
    fs::write(
        t.join("task.toml"),
        format!(
            r#"id = "fix-result"
repo = "fixture"
commit = "{commit}"
category = "bugfix"
files_touched = 2
split = "dev"
setup = [["git", "status", "--short"]]
check = [["git", "diff", "--no-index", "--quiet", "expect/added.txt", "added.txt"]]
judge = [["git", "diff", "--no-index", "--quiet", "expect/result.txt", "result.txt"]]
timeout_minutes = 1
"#
        ),
    )
    .unwrap();
    let repos = root.join("eval").join("repos.toml");
    fs::write(
        &repos,
        format!(
            "[repos]\nfixture = {:?}\n",
            repo.to_string_lossy().replace('\\', "/")
        ),
    )
    .unwrap();
    Fixture {
        root,
        tasks,
        repos,
        repo,
    }
}

fn config(f: &Fixture, agent: &str, out: &str) -> RunConfig {
    let out_dir = f.root.join("reports").join(out);
    let mut cfg = RunConfig::new(
        f.tasks.clone(),
        f.repos.clone(),
        out_dir,
        AgentKind::parse(agent).unwrap(),
    );
    cfg.self_exe = PathBuf::from(env!("CARGO_BIN_EXE_cl-eval"));
    cfg.work_root = Some(f.root.join("work"));
    cfg.quiet = true;
    cfg
}

#[test]
fn fake_agents_end_to_end() {
    let f = fixture("fake");

    // Runner self-test: empty fails, reference passes, timeout/crash fail and clean up.
    let cfg = config(&f, "empty", "validate");
    let v = validate::validate(&cfg, Duration::from_secs(2)).unwrap();
    assert!(v.ok, "{}", v.table);

    // Reference run with two seeds: diff is captured (tracked + untracked) and reports exist.
    let mut cfg = config(&f, "reference", "ref");
    cfg.seeds = vec!["0".into(), "1".into()];
    let res = runner::run_eval(&cfg).unwrap();
    assert_eq!(res.records.len(), 2);
    assert!(!res.void);
    for r in &res.records {
        assert_eq!(r.verdict, Verdict::Pass, "{r:?}");
        let diff = fs::read_to_string(r.diff_file.as_ref().unwrap()).unwrap();
        assert!(
            diff.contains("added.txt") && diff.contains("+FIXED"),
            "{diff}"
        );
        assert!(
            !diff.contains("expect/"),
            "hidden files must not be in the agent diff"
        );
        assert!(r.metrics.model_calls.is_none());
        assert!(!Path::new(&r.worktree).exists());
    }
    let report = fs::read_to_string(cfg.out_dir.join("report.md")).unwrap();
    assert!(report.contains("100.0% [100.0%, 100.0%]"), "{report}");

    // External agent through an argv template.
    let patch = f.tasks.join("fix-result").join("patch.diff");
    let tmpl = format!(
        r#"command:["git", "-C", "{{workdir}}", "apply", "{}"]"#,
        patch.to_string_lossy().replace('\\', "/")
    );
    let res = runner::run_eval(&config(&f, &tmpl, "cmd")).unwrap();
    assert_eq!(
        res.records[0].verdict,
        Verdict::Pass,
        "{:?}",
        res.records[0]
    );

    // CLI compare between the empty (seed 0) and reference runs.
    let out = Command::new(env!("CARGO_BIN_EXE_cl-eval"))
        .arg("compare")
        .arg(f.root.join("reports").join("validate").join("empty"))
        .arg(f.root.join("reports").join("ref"))
        .output()
        .unwrap();
    let md = String::from_utf8_lossy(&out.stdout);
    assert!(out.status.success(), "{md}");
    assert!(md.contains("+100.0 个百分点"), "{md}");

    // Missing repo → invalid → void.
    fs::write(&f.repos, "[repos]\nfixture = \"D:/no/such/repo\"\n").unwrap();
    let res = runner::run_eval(&config(&f, "reference", "broken")).unwrap();
    assert_eq!(res.records[0].verdict, Verdict::Invalid);
    assert!(res.void);

    // No worktree left registered in the source repo.
    let list = git(&f.repo, &["worktree", "list", "--porcelain"]);
    assert_eq!(
        list.lines().filter(|l| l.starts_with("worktree ")).count(),
        1,
        "{list}"
    );

    let _ = fs::remove_dir_all(&f.root);
}
