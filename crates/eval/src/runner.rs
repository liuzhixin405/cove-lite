//! The evaluation pipeline (0007 §3): one git worktree per run, sequential runs.

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};

use crate::agent::{self, AgentCtx, AgentKind};
use crate::metrics::Metrics;
use crate::proc::{self, ChildEnv, CmdRequest};
use crate::task::{Repos, Task};
use crate::util::{self, Error, Result, err};
use crate::verdict::{self, Observed, Verdict};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Tier {
    pub label: String,
    pub window: u64,
}

impl Tier {
    /// `32k` → 32768 tokens; plain numbers are taken as tokens.
    pub fn parse(s: &str) -> Result<Tier> {
        let t = s.trim();
        let lower = t.to_ascii_lowercase();
        let window = if let Some(n) = lower.strip_suffix('k') {
            n.parse::<u64>().ok().map(|n| n * 1024)
        } else {
            lower.parse::<u64>().ok()
        };
        match window {
            Some(w) if w > 0 => Ok(Tier {
                label: lower,
                window: w,
            }),
            _ => err(format!("invalid tier `{s}` (expected e.g. 32k or 32768)")),
        }
    }

    pub fn parse_list(s: &str) -> Result<Vec<Tier>> {
        let tiers: Vec<Tier> = s
            .split(',')
            .filter(|x| !x.trim().is_empty())
            .map(Tier::parse)
            .collect::<Result<_>>()?;
        if tiers.is_empty() {
            return err("no tiers given");
        }
        Ok(tiers)
    }
}

#[derive(Debug, Clone)]
pub struct RunConfig {
    pub tasks_dir: PathBuf,
    pub repos_file: PathBuf,
    pub tiers: Vec<Tier>,
    pub seeds: Vec<String>,
    pub agent: AgentKind,
    pub out_dir: PathBuf,
    /// `cl-eval` executable used by the fake `timeout`/`crash` agents.
    pub self_exe: PathBuf,
    /// Explicitly allowed extra env vars for every child (`--env K=V`).
    pub extra_env: Vec<(String, String)>,
    /// Overrides the task's `timeout_minutes` for the agent.
    pub agent_timeout: Option<Duration>,
    pub check_timeout: Duration,
    pub setup_timeout: Duration,
    pub only: Option<Vec<String>>,
    pub split: Option<crate::task::Split>,
    /// Base directory for worktrees; defaults to the system temp dir.
    pub work_root: Option<PathBuf>,
    pub quiet: bool,
}

impl RunConfig {
    pub fn new(
        tasks_dir: PathBuf,
        repos_file: PathBuf,
        out_dir: PathBuf,
        agent: AgentKind,
    ) -> RunConfig {
        RunConfig {
            tasks_dir,
            repos_file,
            tiers: vec![Tier {
                label: "32k".into(),
                window: 32768,
            }],
            seeds: vec!["1".into()],
            agent,
            out_dir,
            self_exe: std::env::current_exe().unwrap_or_else(|_| PathBuf::from("cl-eval")),
            extra_env: Vec::new(),
            agent_timeout: None,
            check_timeout: Duration::from_secs(600),
            setup_timeout: Duration::from_secs(1800),
            only: None,
            split: None,
            work_root: None,
            quiet: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CmdResult {
    pub argv: Vec<String>,
    pub exit_code: Option<i32>,
    pub timed_out: bool,
    pub secs: f64,
    pub log: String,
    pub output_tail: String,
}

impl CmdResult {
    pub fn ok(&self) -> bool {
        !self.timed_out && self.exit_code == Some(0)
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RunRecord {
    pub task: String,
    pub category: String,
    pub files_touched: u32,
    pub split: String,
    pub tier: String,
    pub window: u64,
    pub seed: String,
    pub repeat: usize,
    pub agent: String,
    pub verdict: Verdict,
    pub invalid_reason: Option<String>,
    pub agent_argv: Option<Vec<String>>,
    pub agent_exit_code: Option<i32>,
    pub agent_timed_out: bool,
    /// Agent wall time (seconds); the "总耗时" used in reports.
    pub agent_secs: Option<f64>,
    pub total_secs: f64,
    pub setup: Vec<CmdResult>,
    pub judge: Vec<CmdResult>,
    pub check: Vec<CmdResult>,
    pub diff_file: Option<String>,
    pub diff_bytes: Option<u64>,
    pub events_file: Option<String>,
    pub run_dir: String,
    pub worktree: String,
    pub cleanup_ok: bool,
    pub cleanup_error: Option<String>,
    pub metrics: Metrics,
}

/// Everything known about the evaluation needed to write reports.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct EvalInfo {
    pub runner_version: String,
    pub agent: String,
    pub tiers: Vec<Tier>,
    pub seeds: Vec<String>,
    pub repeat: usize,
    pub tasks_dir: String,
    pub repos_file: String,
    pub tasks: Vec<String>,
    pub extra_env: Vec<String>,
    pub agent_timeout_secs: Option<f64>,
    pub check_timeout_secs: f64,
    pub started_at: String,
    pub finished_at: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ResultsFile {
    pub schema_version: u32,
    pub info: EvalInfo,
    pub invalid_ratio: f64,
    pub void: bool,
    pub records: Vec<RunRecord>,
}

static UNIQUE: AtomicU64 = AtomicU64::new(0);

fn unique_dir(root: &Path, prefix: &str) -> PathBuf {
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.subsec_nanos())
        .unwrap_or(0);
    let n = UNIQUE.fetch_add(1, Ordering::Relaxed);
    root.join(format!("{prefix}-{}-{nanos:09}-{n}", std::process::id()))
}

/// Run the whole matrix (task × tier × seed), write `results.json` and `report.md`.
pub fn run_eval(cfg: &RunConfig) -> Result<ResultsFile> {
    let started_at = util::utc_now();
    let mut tasks = crate::task::load_tasks(&cfg.tasks_dir)?;
    if let Some(only) = &cfg.only {
        for id in only {
            if !tasks.iter().any(|t| &t.spec.id == id) {
                return err(format!("--only: unknown task `{id}`"));
            }
        }
        tasks.retain(|t| only.contains(&t.spec.id));
    }
    if let Some(split) = cfg.split {
        tasks.retain(|t| t.spec.split == split);
    }
    if tasks.is_empty() {
        return err(format!("no tasks found under {}", cfg.tasks_dir.display()));
    }
    if cfg.seeds.is_empty() {
        return err("no seeds");
    }
    let repos = Repos::load(&cfg.repos_file)?;
    fs::create_dir_all(&cfg.out_dir)?;
    let env = ChildEnv::from_current(&cfg.extra_env);

    let mut records = Vec::new();
    let total = tasks.len() * cfg.tiers.len() * cfg.seeds.len();
    let mut i = 0;
    for tier in &cfg.tiers {
        for task in &tasks {
            for (repeat, seed) in cfg.seeds.iter().enumerate() {
                i += 1;
                let rec = run_one(cfg, &env, &repos, task, tier, seed, repeat);
                if !cfg.quiet {
                    eprintln!(
                        "[{i}/{total}] {} {} seed={} agent={} -> {}{} ({:.1}s)",
                        task.spec.id,
                        tier.label,
                        seed,
                        cfg.agent.label(),
                        rec.verdict.as_str(),
                        rec.invalid_reason
                            .as_deref()
                            .map(|r| format!(" ({r})"))
                            .unwrap_or_default(),
                        rec.total_secs
                    );
                }
                records.push(rec);
                // Keep partial results on disk in case the run is interrupted.
                let partial = build_results(cfg, &tasks, &started_at, records.clone());
                write_json(&cfg.out_dir.join("results.json"), &partial)?;
            }
        }
    }
    let results = build_results(cfg, &tasks, &started_at, records);
    write_json(&cfg.out_dir.join("results.json"), &results)?;
    fs::write(
        cfg.out_dir.join("report.md"),
        crate::report::render_report(&results),
    )?;
    Ok(results)
}

fn build_results(
    cfg: &RunConfig,
    tasks: &[Task],
    started_at: &str,
    records: Vec<RunRecord>,
) -> ResultsFile {
    let verdicts: Vec<Verdict> = records.iter().map(|r| r.verdict).collect();
    let (invalid_ratio, void) = verdict::void_rule(&verdicts);
    let mut extra: Vec<String> = cfg.extra_env.iter().map(|(k, _)| k.clone()).collect();
    extra.sort();
    ResultsFile {
        schema_version: 1,
        info: EvalInfo {
            runner_version: env!("CARGO_PKG_VERSION").into(),
            agent: cfg.agent.label(),
            tiers: cfg.tiers.clone(),
            seeds: cfg.seeds.clone(),
            repeat: cfg.seeds.len(),
            tasks_dir: cfg.tasks_dir.display().to_string(),
            repos_file: cfg.repos_file.display().to_string(),
            tasks: tasks.iter().map(|t| t.spec.id.clone()).collect(),
            extra_env: extra,
            agent_timeout_secs: cfg.agent_timeout.map(|d| d.as_secs_f64()),
            check_timeout_secs: cfg.check_timeout.as_secs_f64(),
            started_at: started_at.into(),
            finished_at: util::utc_now(),
        },
        invalid_ratio,
        void,
        records,
    }
}

pub fn write_json<T: Serialize>(path: &Path, v: &T) -> Result<()> {
    let text = serde_json::to_string_pretty(v).map_err(|e| Error(e.to_string()))?;
    fs::write(path, text)?;
    Ok(())
}

pub fn read_results(path: &Path) -> Result<ResultsFile> {
    let file = if path.is_dir() {
        path.join("results.json")
    } else {
        path.to_path_buf()
    };
    let text = fs::read_to_string(&file).map_err(|e| Error(format!("{}: {e}", file.display())))?;
    serde_json::from_str(&text).map_err(|e| Error(format!("{}: {e}", file.display())))
}

/// Mutable state for one run; turned into a `RunRecord` at the end.
struct Run<'a> {
    cfg: &'a RunConfig,
    env: &'a ChildEnv,
    run_dir: PathBuf,
    log_n: usize,
}

impl Run<'_> {
    fn exec(
        &mut self,
        name: &str,
        argv: &[String],
        cwd: &Path,
        env: &ChildEnv,
        timeout: Duration,
    ) -> Result<CmdResult> {
        self.log_n += 1;
        let log = self.run_dir.join(format!("{:02}-{name}.log", self.log_n));
        let out = proc::run(&CmdRequest {
            argv,
            cwd,
            env,
            timeout,
            stdout_path: log.clone(),
            stderr_path: None,
        })?;
        Ok(CmdResult {
            argv: argv.to_vec(),
            exit_code: out.exit_code,
            timed_out: out.timed_out,
            secs: out.duration.as_secs_f64(),
            output_tail: util::file_tail(&log, 2000),
            log: log.display().to_string(),
        })
    }

    fn git(&mut self, name: &str, args: &[&str], cwd: &Path) -> Result<CmdResult> {
        let argv: Vec<String> = std::iter::once("git")
            .chain(args.iter().copied())
            .map(String::from)
            .collect();
        let env = self.env.clone();
        self.exec(name, &argv, cwd, &env, Duration::from_secs(600))
    }
}

fn s(p: &Path) -> String {
    p.to_string_lossy().into_owned()
}

#[allow(clippy::too_many_arguments)]
pub fn run_one(
    cfg: &RunConfig,
    env: &ChildEnv,
    repos: &Repos,
    task: &Task,
    tier: &Tier,
    seed: &str,
    repeat: usize,
) -> RunRecord {
    let start = Instant::now();
    let run_dir = cfg
        .out_dir
        .join("runs")
        .join(util::sanitize(&task.spec.id))
        .join(util::sanitize(&tier.label))
        .join(format!("{repeat}-{}", util::sanitize(seed)));
    let mut rec = RunRecord {
        task: task.spec.id.clone(),
        category: task.spec.category.as_str().into(),
        files_touched: task.spec.files_touched,
        split: task.spec.split.as_str().into(),
        tier: tier.label.clone(),
        window: tier.window,
        seed: seed.into(),
        repeat,
        agent: cfg.agent.label(),
        verdict: Verdict::Invalid,
        invalid_reason: None,
        agent_argv: None,
        agent_exit_code: None,
        agent_timed_out: false,
        agent_secs: None,
        total_secs: 0.0,
        setup: Vec::new(),
        judge: Vec::new(),
        check: Vec::new(),
        diff_file: None,
        diff_bytes: None,
        events_file: None,
        run_dir: s(&run_dir),
        worktree: String::new(),
        cleanup_ok: true,
        cleanup_error: None,
        metrics: Metrics::default(),
    };
    let _ = util::remove_dir_retry(&run_dir);
    if let Err(e) = fs::create_dir_all(&run_dir) {
        rec.invalid_reason = Some(format!("cannot create run dir: {e}"));
        rec.total_secs = start.elapsed().as_secs_f64();
        return rec;
    }
    let mut run = Run {
        cfg,
        env,
        run_dir: run_dir.clone(),
        log_n: 0,
    };
    let mut obs = Observed {
        judge_expected: task.spec.judge.len(),
        check_expected: task.spec.check.len(),
        ..Default::default()
    };

    let mut base: Option<PathBuf> = None;
    let mut repo_path: Option<PathBuf> = None;
    let result = pipeline(
        &mut run,
        &mut rec,
        &mut obs,
        repos,
        task,
        tier,
        seed,
        &mut base,
        &mut repo_path,
    );
    if let Err(e) = result {
        obs.infra_error = Some(e.0);
    }

    if let (Some(base), Some(repo)) = (&base, &repo_path) {
        let wt = base.join("wt");
        if let Err(e) = cleanup(&mut run, repo, base, &wt) {
            rec.cleanup_ok = false;
            rec.cleanup_error = Some(e.0);
        }
    }

    rec.verdict = verdict::decide(&obs);
    rec.invalid_reason = obs.infra_error;
    rec.total_secs = start.elapsed().as_secs_f64();
    rec
}

#[allow(clippy::too_many_arguments)]
fn pipeline(
    run: &mut Run<'_>,
    rec: &mut RunRecord,
    obs: &mut Observed,
    repos: &Repos,
    task: &Task,
    tier: &Tier,
    seed: &str,
    base_out: &mut Option<PathBuf>,
    repo_out: &mut Option<PathBuf>,
) -> Result<()> {
    let cfg = run.cfg;
    let repo = util::absolute(&repos.resolve(&task.spec.repo)?);

    let root = match &cfg.work_root {
        Some(r) => r.clone(),
        None => std::env::temp_dir().join("cl-eval"),
    };
    let base = unique_dir(&util::absolute(&root), &util::sanitize(&task.spec.id));
    for (what, p) in [
        ("source repo", &repo),
        ("tasks dir", &cfg.tasks_dir),
        ("output dir", &cfg.out_dir),
    ] {
        if util::path_is_within(&base, p) {
            return err(format!(
                "work dir {} must not be inside the {what} {}",
                base.display(),
                p.display()
            ));
        }
    }
    let wt = base.join("wt");
    let data_dir = base.join("data");
    fs::create_dir_all(&data_dir)?;
    *repo_out = Some(repo.clone());
    *base_out = Some(base.clone());
    rec.worktree = s(&wt);

    let add = run.git(
        "worktree-add",
        &[
            "-C",
            &s(&repo),
            "worktree",
            "add",
            "--detach",
            &s(&wt),
            &task.spec.commit,
        ],
        &base,
    )?;
    if !add.ok() {
        return err(format!(
            "git worktree add failed: {}",
            add.output_tail.trim()
        ));
    }

    for argv in &task.spec.setup {
        let r = run.exec("setup", argv, &wt, run.env, cfg.setup_timeout)?;
        let ok = r.ok();
        rec.setup.push(r);
        if !ok {
            return err(format!("setup failed: {argv:?}"));
        }
    }

    // The prompt lives outside the worktree so the agent never sees the task directory.
    let prompt_file = base.join("prompt.md");
    fs::copy(&task.prompt_file, &prompt_file)?;
    let ctx = AgentCtx {
        workdir: wt.clone(),
        prompt_file: prompt_file.clone(),
        data_dir: data_dir.clone(),
        seed: seed.into(),
        window: tier.window,
        tier: tier.label.clone(),
        patch_file: util::absolute(&task.patch_file),
        self_exe: cfg.self_exe.clone(),
    };
    let agent_timeout = cfg.agent_timeout.unwrap_or_else(|| task.spec.timeout());
    if let Some(argv) = agent::invocation(&cfg.agent, &ctx) {
        rec.agent_argv = Some(argv.clone());
        let agent_env = run.env.with(&[
            ("CL_EVAL_WORKDIR", s(&wt)),
            ("CL_EVAL_PROMPT_FILE", s(&prompt_file)),
            ("CL_EVAL_DATA_DIR", s(&data_dir)),
            ("CL_EVAL_SEED", seed.to_string()),
            ("CL_EVAL_WINDOW", tier.window.to_string()),
            ("CL_EVAL_TIER", tier.label.clone()),
            ("CL_EVAL_PERMISSION", "eval".to_string()),
            (
                "CL_EVAL_CHECK",
                serde_json::to_string(&task.spec.check).unwrap_or_default(),
            ),
        ]);
        let r = run
            .exec("agent", &argv, &wt, &agent_env, agent_timeout)
            .map_err(|e| Error(format!("agent could not start: {e}")))?;
        rec.agent_exit_code = r.exit_code;
        rec.agent_timed_out = r.timed_out;
        rec.agent_secs = Some(r.secs);
        obs.agent_timed_out = r.timed_out;
    } else {
        rec.agent_secs = Some(0.0);
        rec.agent_exit_code = Some(0);
    }

    capture_diff(run, rec, &wt, &task.spec.commit);

    if let Some(hidden) = &task.hidden_dir {
        util::copy_dir_all(hidden, &wt)
            .map_err(|e| Error(format!("copying hidden/ failed: {e}")))?;
    }
    for argv in &task.spec.judge {
        let r = run.exec("judge", argv, &wt, run.env, cfg.check_timeout)?;
        let ok = r.ok();
        obs.judge_ok.push(ok);
        rec.judge.push(r);
        if !ok {
            break;
        }
    }
    for argv in &task.spec.check {
        let r = run.exec("check", argv, &wt, run.env, cfg.check_timeout)?;
        let ok = r.ok();
        obs.check_ok.push(ok);
        rec.check.push(r);
        if !ok {
            break;
        }
    }

    if let Some(events) = find_file(&data_dir, "events.jsonl", 4) {
        let dest = run.run_dir.join("events.jsonl");
        if fs::copy(&events, &dest).is_ok() {
            let text = fs::read_to_string(&dest).unwrap_or_default();
            rec.metrics = Metrics::from_events(&text);
            rec.events_file = Some(s(&dest));
        }
        if let Some(state) = events
            .parent()
            .map(|p| p.join("state.json"))
            .filter(|p| p.is_file())
        {
            let _ = fs::copy(state, run.run_dir.join("state.json"));
        }
    }
    Ok(())
}

/// Save the agent's changes relative to `commit` (tracked + untracked, binary-safe).
fn capture_diff(run: &mut Run<'_>, rec: &mut RunRecord, wt: &Path, commit: &str) {
    let add = run.git("diff-add", &["add", "-A"], wt);
    if !matches!(&add, Ok(r) if r.ok()) {
        return;
    }
    let diff_path = run.run_dir.join("agent.diff");
    let argv: Vec<String> = ["git", "diff", "--cached", "--binary", commit]
        .iter()
        .map(|x| x.to_string())
        .collect();
    let err_path = run.run_dir.join("agent.diff.stderr.log");
    let res = proc::run(&CmdRequest {
        argv: &argv,
        cwd: wt,
        env: run.env,
        timeout: Duration::from_secs(600),
        stdout_path: diff_path.clone(),
        stderr_path: Some(err_path),
    });
    if matches!(res, Ok(ref o) if o.success()) {
        rec.diff_bytes = fs::metadata(&diff_path).map(|m| m.len()).ok();
        rec.diff_file = Some(s(&diff_path));
    }
}

fn cleanup(run: &mut Run<'_>, repo: &Path, base: &Path, wt: &Path) -> Result<()> {
    let repo_s = s(repo);
    let mut last = String::new();
    if wt.exists() {
        let mut removed = false;
        for attempt in 0..5 {
            match run.git(
                "worktree-remove",
                &["-C", &repo_s, "worktree", "remove", "--force", &s(wt)],
                repo,
            ) {
                Ok(r) if r.ok() => {
                    removed = true;
                    break;
                }
                Ok(r) => last = r.output_tail.trim().to_string(),
                Err(e) => last = e.0,
            }
            std::thread::sleep(Duration::from_millis(500 * (attempt + 1)));
        }
        if !removed {
            let _ = util::remove_dir_retry(wt);
        }
    }
    let _ = run.git(
        "worktree-prune",
        &["-C", &repo_s, "worktree", "prune"],
        repo,
    );
    let _ = util::remove_dir_retry(base);
    if wt.exists() {
        return err(format!(
            "worktree {} still exists after cleanup: {last}",
            wt.display()
        ));
    }
    if worktree_registered(run.env, repo, wt) {
        return err(format!(
            "worktree {} still registered in {}",
            wt.display(),
            repo.display()
        ));
    }
    Ok(())
}

/// Whether `git worktree list` still mentions `wt`.
pub fn worktree_registered(env: &ChildEnv, repo: &Path, wt: &Path) -> bool {
    let tmp = unique_dir(&std::env::temp_dir(), "cl-eval-wtlist");
    let argv: Vec<String> = ["git", "-C", &s(repo), "worktree", "list", "--porcelain"]
        .iter()
        .map(|x| x.to_string())
        .collect();
    let ok = proc::run(&CmdRequest {
        argv: &argv,
        cwd: repo,
        env,
        timeout: Duration::from_secs(60),
        stdout_path: tmp.clone(),
        stderr_path: None,
    });
    let text = fs::read_to_string(&tmp).unwrap_or_default();
    let _ = fs::remove_file(&tmp);
    if !matches!(ok, Ok(ref o) if o.success()) {
        return false;
    }
    let want = s(wt).replace('\\', "/").to_lowercase();
    text.lines()
        .filter_map(|l| l.strip_prefix("worktree "))
        .any(|p| p.replace('\\', "/").to_lowercase() == want)
}

fn find_file(dir: &Path, name: &str, depth: usize) -> Option<PathBuf> {
    let direct = dir.join(name);
    if direct.is_file() {
        return Some(direct);
    }
    if depth == 0 {
        return None;
    }
    let mut subdirs: Vec<PathBuf> = fs::read_dir(dir)
        .ok()?
        .filter_map(|e| e.ok())
        .map(|e| e.path())
        .filter(|p| p.is_dir())
        .collect();
    subdirs.sort();
    // Most recently modified session wins if several exist.
    subdirs.sort_by_key(|p| std::cmp::Reverse(fs::metadata(p).and_then(|m| m.modified()).ok()));
    subdirs.iter().find_map(|d| find_file(d, name, depth - 1))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tiers() {
        assert_eq!(Tier::parse("32k").unwrap().window, 32768);
        assert_eq!(Tier::parse("64K").unwrap().label, "64k");
        assert_eq!(Tier::parse("100000").unwrap().window, 100000);
        assert!(Tier::parse("big").is_err());
        assert_eq!(Tier::parse_list("32k,64k,128k").unwrap().len(), 3);
    }
}
