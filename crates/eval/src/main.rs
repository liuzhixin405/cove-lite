//! `cl-eval` command line.

use std::path::PathBuf;
use std::process::ExitCode;
use std::time::Duration;

use cl_eval::agent::{AgentKind, CRASH_EXIT_CODE};
use cl_eval::runner::{self, RunConfig, Tier};
use cl_eval::task::Split;
use cl_eval::util::{self, Error, Result, err};
use cl_eval::{report, validate};

const USAGE: &str = "\
cl-eval: evaluation runner (docs/design-final/0007)

USAGE:
  cl-eval run --tasks <dir> --repos <repos.toml> --agent <kind> --out <dir>
              [--tiers 32k,64k] [--repeat N] [--seeds a,b,c] [--only id,id] [--split dev|holdout]
              [--env KEY=VALUE]... [--agent-timeout-secs N] [--check-timeout-secs N] [--work-root <dir>]
  cl-eval validate --tasks <dir> --repos <repos.toml> [--out <dir>] [--tier 32k] [--only id,id]
              [--env KEY=VALUE]... [--timeout-secs N] [--check-timeout-secs N] [--work-root <dir>]
  cl-eval compare <a> <b> [--tier-a 32k --tier-b 64k] [--out <file.md>]
  cl-eval report <results dir or results.json>

AGENT KINDS:
  empty | reference | timeout | crash
  command:<template>   argv template; placeholders {workdir} {prompt_file} {data_dir} {seed} {window} {tier}
                       e.g. command:cove-lite run --workdir {workdir} --prompt-file {prompt_file} --data-dir {data_dir}
                       or   command:[\"cove-lite\",\"run\",\"--workdir\",\"{workdir}\"]
  The agent also receives CL_EVAL_WORKDIR, CL_EVAL_PROMPT_FILE, CL_EVAL_DATA_DIR, CL_EVAL_SEED,
  CL_EVAL_WINDOW, CL_EVAL_TIER, CL_EVAL_PERMISSION=eval and CL_EVAL_CHECK (the task's
  agent-visible `check` commands as a JSON list of argv lists). Write events.jsonl under the
  data dir.

SEEDS:
  --seeds a,b,c gives one run per seed; --repeat N without --seeds uses seeds 1..N.
";

struct Args {
    rest: Vec<String>,
}

impl Args {
    fn take_value(&mut self, name: &str) -> Result<Option<String>> {
        let Some(i) = self.rest.iter().position(|a| a == name) else {
            return Ok(None);
        };
        if i + 1 >= self.rest.len() {
            return err(format!("{name} needs a value"));
        }
        let v = self.rest.remove(i + 1);
        self.rest.remove(i);
        Ok(Some(v))
    }

    fn take_all(&mut self, name: &str) -> Result<Vec<String>> {
        let mut out = Vec::new();
        while let Some(v) = self.take_value(name)? {
            out.push(v);
        }
        Ok(out)
    }

    fn require(&mut self, name: &str) -> Result<String> {
        self.take_value(name)?
            .ok_or_else(|| Error(format!("missing {name}")))
    }

    fn take_flag(&mut self, name: &str) -> bool {
        match self.rest.iter().position(|a| a == name) {
            Some(i) => {
                self.rest.remove(i);
                true
            }
            None => false,
        }
    }

    fn finish(self) -> Result<Vec<String>> {
        if let Some(a) = self.rest.iter().find(|a| a.starts_with("--")) {
            return err(format!("unknown option {a}"));
        }
        Ok(self.rest)
    }
}

fn list(s: &str) -> Vec<String> {
    s.split(',')
        .map(|x| x.trim().to_string())
        .filter(|x| !x.is_empty())
        .collect()
}

fn secs(s: Option<String>, name: &str) -> Result<Option<Duration>> {
    s.map(|v| {
        v.parse::<f64>()
            .ok()
            .filter(|x| *x > 0.0)
            .map(Duration::from_secs_f64)
            .ok_or_else(|| Error(format!("{name}: invalid seconds `{v}`")))
    })
    .transpose()
}

/// Options shared by `run` and `validate`.
fn common(a: &mut Args, agent: AgentKind, out: PathBuf) -> Result<RunConfig> {
    let tasks = util::absolute(&PathBuf::from(a.require("--tasks")?));
    let repos = util::absolute(&PathBuf::from(a.require("--repos")?));
    let mut cfg = RunConfig::new(tasks, repos, util::absolute(&out), agent);
    for kv in a.take_all("--env")? {
        let Some((k, v)) = kv.split_once('=') else {
            return err(format!("--env expects KEY=VALUE, got `{kv}`"));
        };
        if cl_eval::proc::is_sensitive(k) {
            return err(format!(
                "--env {k}: sensitive variable names are never passed to children"
            ));
        }
        cfg.extra_env.push((k.to_string(), v.to_string()));
    }
    if let Some(o) = a.take_value("--only")? {
        cfg.only = Some(list(&o));
    }
    if let Some(s) = a.take_value("--split")? {
        cfg.split = Some(Split::parse(&s)?);
    }
    if let Some(d) = secs(
        a.take_value("--check-timeout-secs")?,
        "--check-timeout-secs",
    )? {
        cfg.check_timeout = d;
    }
    if let Some(w) = a.take_value("--work-root")? {
        cfg.work_root = Some(util::absolute(&PathBuf::from(w)));
    }
    cfg.quiet = a.take_flag("--quiet");
    Ok(cfg)
}

fn cmd_run(mut a: Args) -> Result<ExitCode> {
    let agent = AgentKind::parse(&a.require("--agent")?)?;
    let out = PathBuf::from(a.require("--out")?);
    let mut cfg = common(&mut a, agent, out)?;
    cfg.tiers = Tier::parse_list(&a.take_value("--tiers")?.unwrap_or_else(|| "32k".into()))?;
    let repeat = a
        .take_value("--repeat")?
        .map(|r| {
            r.parse::<usize>()
                .map_err(|_| Error(format!("invalid --repeat `{r}`")))
        })
        .transpose()?;
    let seeds = a.take_value("--seeds")?.map(|s| list(&s));
    cfg.seeds = match (seeds, repeat) {
        (Some(s), Some(n)) if s.len() != n => {
            return err(format!("--repeat {n} but {} seeds given", s.len()));
        }
        (Some(s), _) if s.is_empty() => return err("--seeds is empty"),
        (Some(s), _) => s,
        (None, n) => (1..=n.unwrap_or(1).max(1)).map(|i| i.to_string()).collect(),
    };
    cfg.agent_timeout = secs(
        a.take_value("--agent-timeout-secs")?,
        "--agent-timeout-secs",
    )?;
    let extra = a.finish()?;
    if !extra.is_empty() {
        return err(format!("unexpected arguments: {extra:?}"));
    }
    let res = runner::run_eval(&cfg)?;
    println!("{}", cfg.out_dir.join("report.md").display());
    let pass = res
        .records
        .iter()
        .filter(|r| r.verdict == cl_eval::verdict::Verdict::Pass)
        .count();
    println!(
        "{} runs, {pass} passed, invalid {:.1}%{}",
        res.records.len(),
        res.invalid_ratio * 100.0,
        if res.void { " — VOID" } else { "" }
    );
    Ok(if res.void {
        ExitCode::from(2)
    } else {
        ExitCode::SUCCESS
    })
}

fn cmd_validate(mut a: Args) -> Result<ExitCode> {
    let out = match a.take_value("--out")? {
        Some(o) => PathBuf::from(o),
        None => std::env::temp_dir().join(format!(
            "cl-eval-validate-{}",
            util::utc_now().replace(':', "")
        )),
    };
    let mut cfg = common(&mut a, AgentKind::Empty, out)?;
    cfg.tiers = vec![Tier::parse(
        &a.take_value("--tier")?.unwrap_or_else(|| "32k".into()),
    )?];
    let limit =
        secs(a.take_value("--timeout-secs")?, "--timeout-secs")?.unwrap_or(Duration::from_secs(5));
    let extra = a.finish()?;
    if !extra.is_empty() {
        return err(format!("unexpected arguments: {extra:?}"));
    }
    let outcome = validate::validate(&cfg, limit)?;
    println!("{}", outcome.table);
    println!("artifacts: {}", cfg.out_dir.display());
    Ok(if outcome.ok {
        ExitCode::SUCCESS
    } else {
        ExitCode::from(1)
    })
}

fn cmd_compare(mut a: Args) -> Result<ExitCode> {
    let tier_a = a.take_value("--tier-a")?;
    let tier_b = a.take_value("--tier-b")?;
    let out = a.take_value("--out")?;
    let pos = a.finish()?;
    let [pa, pb] = pos.as_slice() else {
        return err("compare needs exactly two result paths");
    };
    let ra = runner::read_results(&PathBuf::from(pa))?;
    let rb = runner::read_results(&PathBuf::from(pb))?;
    let tiers = match (&tier_a, &tier_b) {
        (Some(x), Some(y)) => Some((x.as_str(), y.as_str())),
        (None, None) => None,
        _ => return err("--tier-a and --tier-b must be given together"),
    };
    let md = report::render_compare(&ra, &rb, pa, pb, tiers);
    if let Some(o) = out {
        std::fs::write(&o, &md)?;
    }
    println!("{md}");
    Ok(ExitCode::SUCCESS)
}

fn cmd_report(a: Args) -> Result<ExitCode> {
    let pos = a.finish()?;
    let [p] = pos.as_slice() else {
        return err("report needs one results path");
    };
    let path = PathBuf::from(p);
    let res = runner::read_results(&path)?;
    let md = report::render_report(&res);
    let dir = if path.is_dir() {
        path
    } else {
        path.parent().map(PathBuf::from).unwrap_or_default()
    };
    std::fs::write(dir.join("report.md"), &md)?;
    println!("{md}");
    Ok(ExitCode::SUCCESS)
}

/// Hidden helper used by the `timeout` fake agent: sleep, optionally keeping a grandchild alive
/// (so a missing tree kill shows up as a worktree that cannot be removed).
fn cmd_sleep(a: Args) -> Result<ExitCode> {
    let mut a = a;
    let spawn = a.take_flag("--spawn-child");
    let pos = a.finish()?;
    let secs: u64 = pos.first().and_then(|s| s.parse().ok()).unwrap_or(3600);
    if spawn {
        let exe = std::env::current_exe()?;
        std::process::Command::new(exe)
            .args(["__sleep", &secs.to_string()])
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()?;
    }
    std::thread::sleep(Duration::from_secs(secs));
    Ok(ExitCode::SUCCESS)
}

fn main() -> ExitCode {
    let mut argv: Vec<String> = std::env::args().skip(1).collect();
    if argv.is_empty() || argv[0] == "-h" || argv[0] == "--help" || argv[0] == "help" {
        print!("{USAGE}");
        return ExitCode::SUCCESS;
    }
    let sub = argv.remove(0);
    let args = Args { rest: argv };
    let result = match sub.as_str() {
        "run" => cmd_run(args),
        "validate" => cmd_validate(args),
        "compare" => cmd_compare(args),
        "report" => cmd_report(args),
        "__sleep" => cmd_sleep(args),
        "__crash" => {
            eprintln!("cl-eval crash agent: exiting with {CRASH_EXIT_CODE}");
            return ExitCode::from(CRASH_EXIT_CODE as u8);
        }
        _ => err(format!("unknown command `{sub}`\n\n{USAGE}")),
    };
    match result {
        Ok(c) => c,
        Err(e) => {
            eprintln!("error: {e}");
            ExitCode::from(2)
        }
    }
}
