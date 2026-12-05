//! `cove-lite`: run, resume, list, undo and drop tasks (0004 §7).

mod args;
mod project;
mod term;

use std::io::IsTerminal;
use std::path::PathBuf;

use args::{Opts, USAGE};
use cl_infra::{Workspace, paths};
use cl_model::{CancellationToken, Client, ClientConfig, SchemaMode};
use cl_safety::permission::Mode;
use cl_stage::{Agent, ClarifyPolicy, StageConfig, StageError, SummaryCall};
use cl_state::{
    DataDir, LockAttempt, Outcome, Project, RecoveryOutcome, Session, UndoScope, lock,
};
use term::TerminalUi;

const DEFAULT_BASE_URL: &str = "http://127.0.0.1:8080";
const API_KEY_VAR: &str = "COVE_LITE_API_KEY";
const EXIT_ERROR: i32 = 1;
const EXIT_INTERRUPTED: i32 = 130;

fn main() {
    let raw: Vec<std::ffi::OsString> = std::env::args_os().collect();
    if raw.get(1).is_some_and(|a| a == cl_infra::process::STDIO_HOST_FLAG) {
        let code = cl_infra::process::stdio_host().unwrap_or_else(|err| {
            eprintln!("cove-lite: {err}");
            EXIT_ERROR
        });
        std::process::exit(code);
    }
    let args: Vec<String> = raw
        .iter()
        .skip(1)
        .map(|a| a.to_string_lossy().into_owned())
        .collect();
    let code = match run_cli(&args) {
        Ok(code) => code,
        Err(err) => {
            eprintln!("cove-lite: error: {err}");
            EXIT_ERROR
        }
    };
    std::process::exit(code);
}

fn run_cli(args: &[String]) -> Result<i32, String> {
    let Some((command, rest)) = args.split_first() else {
        print!("{USAGE}");
        return Ok(0);
    };
    let opts = Opts::parse(rest)?;
    if opts.help || command == "help" || command == "--help" || command == "-h" {
        print!("{USAGE}");
        return Ok(0);
    }
    cl_infra::env::install_policy(cl_infra::EnvPolicy {
        api_key_vars: vec![API_KEY_VAR.to_owned()],
        ..cl_infra::EnvPolicy::default()
    });
    match command.as_str() {
        "run" => block_on(cmd_run(opts)),
        "resume" => block_on(cmd_resume(opts)),
        "sessions" => cmd_sessions(&opts),
        "undo" => cmd_undo(&opts),
        "drop" => cmd_drop(&opts),
        other => Err(format!("unknown command `{other}`\n\n{USAGE}")),
    }
}

fn block_on<F: Future<Output = Result<i32, String>>>(future: F) -> Result<i32, String> {
    tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?
        .block_on(future)
}

fn data_dir(opts: &Opts) -> Result<DataDir, String> {
    let root = opts
        .data_dir
        .clone()
        .or_else(|| std::env::var_os("COVE_LITE_DATA_DIR").map(PathBuf::from))
        .or_else(DataDir::default_location)
        .ok_or("no data directory: pass --data-dir")?;
    DataDir::open(root).map_err(|e| e.to_string())
}

fn workspace(opts: &Opts) -> Result<Workspace, String> {
    let dir = match &opts.workspace {
        Some(dir) => dir.clone(),
        None => std::env::current_dir().map_err(|e| e.to_string())?,
    };
    Workspace::open(&dir).map_err(|e| format!("workspace {}: {e}", dir.display()))
}

fn exit_code(outcome: Outcome) -> i32 {
    match outcome {
        Outcome::Passed => 0,
        Outcome::Unverified => 2,
        Outcome::Stopped => 3,
    }
}

/// Settings from the project file, overridden by the command line.
struct Settings {
    project: Project,
    base_url: String,
    window: Option<usize>,
    slot: Option<i64>,
    file_path: PathBuf,
    check_timeout: Option<u64>,
    schema_mode: SchemaMode,
}

fn settings(opts: &Opts, data: &DataDir, ws: &Workspace) -> Result<Settings, String> {
    let key = paths::key(ws.root());
    let file_path = project::path(data.root(), &key);
    let mut file = project::load(&file_path)?;
    let (eval_build, eval_test) = match std::env::var("CL_EVAL_CHECK") {
        Ok(json) if !json.trim().is_empty() => args::eval_checks(&json)?,
        _ => (None, None),
    };
    let configured = opts.check_build.is_some()
        || opts.check_test.is_some()
        || file.check_build.is_some()
        || file.check_test.is_some();
    let (eval_build, eval_test) = if configured { (None, None) } else { (eval_build, eval_test) };
    let project = Project {
        check_build: opts.check_build.clone().or(file.check_build.clone()).or(eval_build),
        check_test: opts.check_test.clone().or(file.check_test.clone()).or(eval_test),
        conventions: opts
            .conventions
            .clone()
            .or(file.conventions.clone())
            .unwrap_or_default(),
    };
    let schema_mode = match opts.schema.as_deref().or(file.schema.as_deref()) {
        Some(raw) => SchemaMode::parse(raw).ok_or(format!("unknown --schema {raw} (flat|oneof)"))?,
        None => SchemaMode::default(),
    };
    let settings = Settings {
        base_url: opts
            .base_url
            .clone()
            .or(file.base_url.clone())
            .unwrap_or_else(|| DEFAULT_BASE_URL.to_owned()),
        window: opts.window.or(file.window),
        slot: opts.slot.or(file.slot).or(Some(0)).filter(|s| *s >= 0),
        check_timeout: file.check_timeout_secs,
        schema_mode,
        project,
        file_path: file_path.clone(),
    };
    if opts.save_config {
        file.workspace = Some(paths::display(ws.root()));
        file.check_build = settings.project.check_build.clone();
        file.check_test = settings.project.check_test.clone();
        file.conventions = Some(settings.project.conventions.clone()).filter(|c| !c.is_empty());
        file.base_url = Some(settings.base_url.clone());
        file.window = opts.window.or(file.window);
        file.slot = opts.slot.or(file.slot);
        file.schema = opts.schema.clone().or(file.schema.clone());
        project::save(&file_path, &file)?;
        println!("saved project config {}", file_path.display());
    }
    Ok(settings)
}

fn stage_config(opts: &Opts, settings: &Settings, window: usize) -> Result<StageConfig, String> {
    let mode = match opts
        .mode
        .clone()
        .or_else(|| std::env::var("CL_EVAL_PERMISSION").ok())
    {
        Some(raw) => Mode::parse(&raw).ok_or(format!("unknown --mode {raw}"))?,
        None => Mode::Ask,
    };
    let interactive =
        !opts.non_interactive && mode != Mode::Eval && std::io::stdin().is_terminal();
    let mut cfg = StageConfig {
        mode,
        interactive,
        window,
        id_slot: settings.slot,
        seed: opts.seed,
        check_timeout: settings.check_timeout.map(std::time::Duration::from_secs),
        schema_mode: settings.schema_mode,
        execute_actions: opts.execute_actions,
        ..StageConfig::default()
    };
    if let Some(t) = opts.temperature {
        cfg.temperature = t;
    }
    if let Some(raw) = &opts.clarify {
        cfg.clarify = match raw.as_str() {
            "auto" => ClarifyPolicy::Auto,
            "always" => ClarifyPolicy::Always,
            "never" => ClarifyPolicy::Never,
            _ => return Err(format!("unknown --clarify {raw}")),
        };
    }
    if let Some(raw) = &opts.summary {
        cfg.summary_call = match raw.as_str() {
            "auto" => SummaryCall::Auto,
            "on" => SummaryCall::On,
            "off" => SummaryCall::Off,
            _ => return Err(format!("unknown --summary {raw}")),
        };
    }
    if let Some(raw) = &opts.thinking {
        let value = match raw.as_str() {
            "auto" | "off" => Some(false),
            "on" => Some(true),
            _ => return Err(format!("unknown --thinking {raw}")),
        };
        cfg.thinking_locate = value;
        cfg.thinking_execute = value;
    }
    Ok(cfg)
}

/// Connects to llama.cpp: `/props` confirms the server and gives n_ctx (0006 §2).
async fn connect(
    settings: &Settings,
    configured_window: Option<usize>,
) -> Result<(Client, usize), String> {
    let mut config = ClientConfig::new(settings.base_url.clone());
    config.api_key = std::env::var(API_KEY_VAR).ok().filter(|k| !k.is_empty());
    config.schema_mode = settings.schema_mode;
    let client = Client::new(config).map_err(|e| e.to_string())?;
    let props = client
        .props(&CancellationToken::new())
        .await
        .map_err(|e| format!("cannot reach the llama.cpp server at {}: {e}", settings.base_url))?;
    for warning in &props.warnings {
        println!("warning: {warning}");
    }
    let (window, source) =
        cl_budget::select_window(configured_window, Some(props.n_ctx), None);
    println!(
        "server {} ({}), n_ctx {}, slots {}; window {window} ({source:?}), id_slot {}",
        settings.base_url,
        props.model_alias.as_deref().unwrap_or("?"),
        props.n_ctx,
        props.total_slots.unwrap_or(1),
        settings
            .slot
            .map_or("any".to_owned(), |s| s.to_string())
    );
    Ok((client, window))
}

fn ctrl_c(cancel: &CancellationToken) {
    let cancel = cancel.clone();
    tokio::spawn(async move {
        if tokio::signal::ctrl_c().await.is_ok() {
            eprintln!("\ncove-lite: interrupted; cancelling the current call (Ctrl-C again to quit)");
            cancel.cancel();
            if tokio::signal::ctrl_c().await.is_ok() {
                std::process::exit(EXIT_INTERRUPTED);
            }
        }
    });
}

fn finish(result: Result<Outcome, StageError>, id: &str) -> Result<i32, String> {
    match result {
        Ok(outcome) => {
            let code = exit_code(outcome);
            println!("session {id}: {} (exit {code})", cl_stage::report::outcome_label(Some(outcome)));
            Ok(code)
        }
        Err(StageError::Interrupted) => {
            println!("session {id}: interrupted; continue with `cove-lite resume {id}`");
            Ok(EXIT_INTERRUPTED)
        }
        Err(StageError::Fatal(err)) => Err(format!(
            "{err}\nsession {id} is kept; continue with `cove-lite resume {id}`"
        )),
    }
}

async fn cmd_run(opts: Opts) -> Result<i32, String> {
    let request = match (&opts.prompt, &opts.prompt_file) {
        (Some(text), _) => text.clone(),
        (None, Some(file)) => std::fs::read_to_string(file)
            .map_err(|e| format!("--prompt-file {}: {e}", file.display()))?,
        (None, None) => return Err("run needs --prompt TEXT or --prompt-file FILE".into()),
    };
    if request.trim().is_empty() {
        return Err("the prompt is empty".into());
    }
    let data = data_dir(&opts)?;
    let ws = workspace(&opts)?;
    let settings = settings(&opts, &data, &ws)?;
    if settings.project.check_build.is_none() && settings.project.check_test.is_none() {
        println!(
            "warning: no check command configured (--check-build/--check-test or {}); the result can only be `unverified`",
            settings.file_path.display()
        );
    }
    let (client, window) = connect(&settings, settings.window).await?;
    let cfg = stage_config(&opts, &settings, window)?;
    let cancel = CancellationToken::new();
    ctrl_c(&cancel);
    let mut agent = Agent::start(
        &data,
        &ws,
        request.trim(),
        settings.project.clone(),
        client,
        TerminalUi { verbose: true },
        cfg.clone(),
        cancel,
    )
    .map_err(|e| e.to_string())?;
    let budget = *agent.budget();
    println!(
        "session {} in {}; mode {}{}; schema {}; W {} T {} R {} L {}; data {}",
        agent.session().id(),
        paths::display(ws.root()),
        cfg.mode.name(),
        if cfg.interactive { "" } else { ", non-interactive" },
        cfg.schema_mode.as_str(),
        budget.window,
        budget.target,
        budget.reply_reserve,
        budget.tool_limit,
        paths::display(data.root())
    );
    let id = agent.session().id().to_owned();
    let result = agent.run().await;
    finish(result, &id)
}

async fn cmd_resume(opts: Opts) -> Result<i32, String> {
    let data = data_dir(&opts)?;
    let id = opts.positional.first().cloned();
    let ws = match &id {
        Some(id) => Session::open(&data, id)
            .map_err(|e| e.to_string())?
            .workspace()
            .clone(),
        None => workspace(&opts)?,
    };
    let settings = settings(&opts, &data, &ws)?;
    let project = (opts.check_build.is_some()
        || opts.check_test.is_some()
        || opts.conventions.is_some())
    .then(|| settings.project.clone());
    let (client, window) = connect(&settings, settings.window).await?;
    let cfg = stage_config(&opts, &settings, window)?;
    let cancel = CancellationToken::new();
    ctrl_c(&cancel);
    let mut agent = Agent::resume(
        &data,
        &ws,
        id.as_deref(),
        opts.note.as_deref(),
        project,
        client,
        TerminalUi { verbose: true },
        cfg,
        cancel,
    )
    .map_err(|e| e.to_string())?;
    let id = agent.session().id().to_owned();
    let result = agent.run().await;
    finish(result, &id)
}

fn cmd_sessions(opts: &Opts) -> Result<i32, String> {
    let data = data_dir(opts)?;
    let ws = workspace(opts)?;
    let list = cl_state::list_sessions(&data, &paths::key(ws.root())).map_err(|e| e.to_string())?;
    if list.is_empty() {
        println!("no sessions for {}", paths::display(ws.root()));
        return Ok(0);
    }
    println!(
        "{:<22} {:<20} {:<11} {:<5} {:<10} request",
        "id", "created (UTC)", "stage", "steps", "outcome"
    );
    for s in list {
        let outcome = match s.outcome {
            Some(Outcome::Passed) => "passed",
            Some(Outcome::Unverified) => "unverified",
            Some(Outcome::Stopped) => "stopped",
            None => "-",
        };
        println!(
            "{:<22} {:<20} {:<11} {:<5} {:<10} {}",
            s.id,
            s.created.get(..19).unwrap_or(&s.created).replace('T', " "),
            s.stage.as_str(),
            s.progress,
            outcome,
            s.request
        );
    }
    Ok(0)
}

/// Opens session `id` (or the newest of the workspace) under the workspace lock.
fn locked_session(
    data: &DataDir,
    opts: &Opts,
) -> Result<(Session, cl_state::WorkspaceLock), String> {
    let id = match opts.positional.first() {
        Some(id) => id.clone(),
        None => {
            let ws = workspace(opts)?;
            cl_state::list_sessions(data, &paths::key(ws.root()))
                .map_err(|e| e.to_string())?
                .into_iter()
                .next()
                .map(|s| s.id)
                .ok_or("no session for this workspace")?
        }
    };
    let session = Session::open(data, &id).map_err(|e| e.to_string())?;
    let key = paths::key(session.workspace().root());
    let lock = match lock::acquire(data, &key, &id).map_err(|e| e.to_string())? {
        LockAttempt::Acquired(lock) => lock,
        LockAttempt::Busy(holder) => {
            return Err(format!(
                "workspace is locked by session {} (pid {})",
                holder.session, holder.pid
            ));
        }
        LockAttempt::Stale(stale) => stale.recover_and_take_over(data).map_err(|e| e.to_string())?.0,
    };
    // Reopen: a stale-lock recovery may have changed this session's state.
    let session = Session::open(data, &id).map_err(|e| e.to_string())?;
    Ok((session, lock))
}

fn cmd_undo(opts: &Opts) -> Result<i32, String> {
    let data = data_dir(opts)?;
    let (mut session, _lock) = locked_session(&data, opts)?;
    if session.state().current_op.is_some() {
        let recovery = session.recover().map_err(|e| e.to_string())?;
        match recovery.outcome {
            RecoveryOutcome::Applied { .. } | RecoveryOutcome::ShellUncertain { .. } => {
                session.commit().map_err(|e| e.to_string())?;
            }
            RecoveryOutcome::Conflict { files, .. } => {
                return Err(format!(
                    "an interrupted operation conflicts with outside changes: {}",
                    files.iter().map(|f| f.file.as_str()).collect::<Vec<_>>().join(", ")
                ));
            }
            _ => {}
        }
    }
    let scope = match opts.step {
        Some(step) => UndoScope::Step(step),
        None => UndoScope::Task,
    };
    let report = session
        .undo(scope, opts.restore_shell_from_head)
        .map_err(|e| e.to_string())?;
    let id = session.id().to_owned();
    if !report.conflicts.is_empty() {
        println!("undo refused: files changed outside the task (nothing was changed):");
        for c in &report.conflicts {
            println!("  {}", c.file);
        }
        return Ok(EXIT_ERROR);
    }
    println!("undo of session {id}:");
    for f in &report.restored {
        println!("  restored {f}");
    }
    for f in &report.deleted {
        println!("  deleted  {f} (created by the task)");
    }
    for d in &report.removed_dirs {
        println!("  removed  {d}/");
    }
    for f in &report.shell_restored {
        println!("  restored {f} from HEAD (shell change)");
    }
    if !report.shell_leftovers.is_empty() || report.shell_effects_unknown {
        println!(
            "note: the task ran non-read-only shell commands; undo only guarantees edit/write changes. Left as is:"
        );
        for l in &report.shell_leftovers {
            println!(
                "  {} ({:?}{})",
                l.file,
                l.effect,
                if l.restorable {
                    "; restorable with --restore-shell-from-head"
                } else {
                    ""
                }
            );
        }
        if report.shell_effects_unknown {
            println!("  (effects unknown: not a git workspace)");
        }
    }
    if let Some(baseline) = &report.baseline {
        if baseline.touched_differs.is_empty() {
            println!("baseline check: every touched file is back to its state before the task");
        } else {
            println!(
                "baseline check: not back to the task start: {}",
                baseline.touched_differs.join(", ")
            );
        }
        if !baseline.preexisting_changed.is_empty() {
            println!(
                "files dirty before the task that differ now: {}",
                baseline.preexisting_changed.join(", ")
            );
        }
    }
    Ok(0)
}

fn cmd_drop(opts: &Opts) -> Result<i32, String> {
    let data = data_dir(opts)?;
    let id = opts.positional.first().ok_or("drop needs a session id")?;
    let info = cl_state::drop_info(&data, id).map_err(|e| e.to_string())?;
    if info.in_use {
        return Err(format!("session {id} is in use"));
    }
    if info.has_undoable_changes && !opts.yes {
        let ok = std::io::stdin().is_terminal() && {
            print!(
                "session {id} has changes that can no longer be undone after dropping it. Drop? [y/N] "
            );
            let _ = std::io::Write::flush(&mut std::io::stdout());
            let mut line = String::new();
            std::io::BufRead::read_line(&mut std::io::stdin().lock(), &mut line).is_ok()
                && matches!(line.trim(), "y" | "Y" | "yes")
        };
        if !ok {
            println!("not dropped (pass --yes to drop without asking)");
            return Ok(EXIT_ERROR);
        }
    }
    cl_state::drop_session(&data, id).map_err(|e| e.to_string())?;
    println!("dropped session {id}");
    Ok(0)
}
