//! `shell` (0005 §8): a restricted command line. The permission decision comes first
//! (cl-safety, 0008 §2); the line runs in the workspace root under the interpreter its
//! dialect calls for, with the allowlisted environment (0008 §6), no stdin, a timeout,
//! and the whole process tree killed on timeout or cancellation. stdout and stderr are
//! merged, cut to L (head 1/3, tail 2/3) and followed by the exit code and duration.
//!
//! [`plan_shell`] judges the line and tells whether it is read-only, so the caller can
//! take the workspace snapshots of 0008 §4 around non-read-only runs before
//! [`ShellPlan::run`]; [`run_shell`] does both in one call.

use std::time::{Duration, Instant};

use cl_infra::process::{RunOptions, run_command};
use cl_safety::{
    classify::{self, Category},
    permission::{Action, Class, Decision, Permissions},
    shell::{self as dialects, Dialect},
};
use tokio_util::sync::CancellationToken;

use crate::{
    ToolContext,
    result::{ErrorCode, ToolResult},
};

/// Default timeout of a shell line.
pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(120);
/// Upper bound of the `timeout` argument.
pub const MAX_TIMEOUT: Duration = Duration::from_secs(600);

/// The program a line runs under.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Interpreter {
    /// `powershell -NoProfile -NonInteractive` (Windows default).
    PowerShell,
    /// `cmd /d /s /c` (Windows, when the line is cmd syntax).
    Cmd,
    /// `sh -c` (POSIX).
    Sh,
}

impl Interpreter {
    /// On Windows: cmd when [`dialects::detect`] says the line is cmd syntax, else
    /// PowerShell. Elsewhere: `sh`.
    pub fn for_command(command: &str) -> Self {
        if cfg!(windows) {
            match dialects::detect(command) {
                Some(Dialect::Cmd) => Self::Cmd,
                _ => Self::PowerShell,
            }
        } else {
            Self::Sh
        }
    }

    /// The dialect the line is judged in: the one of the shell that runs it.
    pub fn dialect(self) -> Dialect {
        match self {
            Self::PowerShell => Dialect::PowerShell,
            Self::Cmd => Dialect::Cmd,
            Self::Sh => Dialect::Posix,
        }
    }
}

/// A judged line, allowed to run.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ShellPlan {
    pub command: String,
    pub interpreter: Interpreter,
    pub timeout: Duration,
    pub category: Category,
    /// Read-only lines need no workspace snapshots (0008 §4).
    pub read_only: bool,
}

/// Why a line does not run now.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ShellBlocked {
    /// Refused (permission denied or invalid arguments); give the result to the model.
    Rejected(ToolResult),
    /// Needs the user's confirmation. After a yes, run `plan`; after a no, give the model
    /// [`denied_by_user`].
    AskNeeded {
        plan: ShellPlan,
        reason: String,
        class: Class,
        risk: Vec<String>,
    },
}

/// How a run ended.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ShellRun {
    pub result: ToolResult,
    /// `None` when killed (timeout, cancellation) or ended by a signal.
    pub exit_code: Option<i32>,
    pub timed_out: bool,
    pub cancelled: bool,
    pub duration: Duration,
    pub category: Category,
    pub read_only: bool,
}

impl ShellPlan {
    /// Classifies `command` without a permission decision (after the user approved it).
    /// `timeout_secs` defaults to 120 and is clamped to 1..=600.
    pub fn approved(command: &str, timeout_secs: Option<u64>) -> Self {
        let interpreter = Interpreter::for_command(command);
        let dialect = interpreter.dialect();
        let timeout = timeout_secs
            .map(|secs| Duration::from_secs(secs.clamp(1, MAX_TIMEOUT.as_secs())))
            .unwrap_or(DEFAULT_TIMEOUT);
        Self {
            command: command.to_owned(),
            interpreter,
            timeout,
            category: classify::classify(command, dialect),
            read_only: classify::read_only(command, dialect),
        }
    }

    /// Runs the line in the workspace root.
    pub async fn run(&self, ctx: &ToolContext<'_>, cancel: &CancellationToken) -> ShellRun {
        let started = Instant::now();
        let command = self.build(ctx.workspace.root());
        let options = RunOptions::new(self.timeout).script(self.command.clone());
        let outcome = run_command(command, options, cancel.clone()).await;
        let duration = started.elapsed();
        let done = |result: ToolResult, exit_code, timed_out, cancelled| ShellRun {
            result: result.with_mutated(!self.read_only),
            exit_code,
            timed_out,
            cancelled,
            duration,
            category: self.category,
            read_only: self.read_only,
        };
        let output = match outcome {
            Ok(output) => output,
            Err(cl_infra::Error::Cancelled) => {
                return done(
                    ToolResult::failed(
                        ErrorCode::Cancelled,
                        format!("命令已取消，进程树已结束（耗时 {}）", seconds(duration)),
                        "",
                    ),
                    None,
                    false,
                    true,
                );
            }
            Err(err) => {
                let result = ToolResult::failed(ErrorCode::Io, format!("无法运行命令：{err}"), "");
                return ShellRun {
                    result,
                    exit_code: None,
                    timed_out: false,
                    cancelled: false,
                    duration,
                    category: self.category,
                    read_only: self.read_only,
                };
            }
        };
        let mut text = output.stdout.trim_end().to_owned();
        let stderr = output.stderr.trim_end();
        if !stderr.is_empty() {
            if !text.is_empty() {
                text.push('\n');
            }
            text.push_str(stderr);
        }
        let footer = if output.timed_out {
            format!(
                "[已超时终止（{} 秒），耗时 {}]",
                self.timeout.as_secs(),
                seconds(duration)
            )
        } else {
            match output.code {
                Some(code) => format!("[退出码 {code}，耗时 {}]", seconds(duration)),
                None => format!("[进程被信号终止，耗时 {}]", seconds(duration)),
            }
        };
        let cost = ctx.cost;
        let budget = ctx.limits.tool_limit.saturating_sub(cost(&footer) + 1);
        let cut = cl_budget::truncate_shell(&text, budget, cost);
        let body = cut.text.trim_end();
        let observation = if body.is_empty() {
            format!("（无输出）\n{footer}")
        } else {
            format!("{body}\n{footer}")
        };
        let truncated = cut.truncated || output.truncated;
        let result = if output.timed_out {
            let mut result = ToolResult::failed(
                ErrorCode::Timeout,
                format!("命令超过 {} 秒，已超时终止", self.timeout.as_secs()),
                "缩小命令的范围，或加大 timeout（最多 600 秒）",
            );
            result.observation = observation;
            result.truncated = truncated;
            result
        } else {
            ToolResult::ok(observation).with_truncated(truncated)
        };
        done(result, output.code, output.timed_out, false)
    }

    fn build(&self, root: &std::path::Path) -> tokio::process::Command {
        let mut command = match self.interpreter {
            Interpreter::PowerShell => {
                let script = format!(
                    "$ProgressPreference='SilentlyContinue'; [Console]::OutputEncoding=[System.Text.Encoding]::UTF8; $global:LASTEXITCODE=0\n{}\n$cl_ok=$?; if (-not $cl_ok) {{ if ($LASTEXITCODE) {{ exit $LASTEXITCODE }} else {{ exit 1 }} }} else {{ exit $LASTEXITCODE }}",
                    self.command
                );
                let mut command = tokio::process::Command::new("powershell.exe");
                command.args([
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-EncodedCommand",
                    &encode_powershell(&script),
                ]);
                command
            }
            Interpreter::Cmd => {
                let mut command = tokio::process::Command::new("cmd.exe");
                #[cfg(windows)]
                command.raw_arg(format!("/d /s /c \"{}\"", self.command));
                #[cfg(not(windows))]
                command.args(["/d", "/s", "/c", &self.command]);
                command
            }
            Interpreter::Sh => {
                let mut command = tokio::process::Command::new("sh");
                command.args(["-c", &self.command]);
                command
            }
        };
        command.current_dir(cl_infra::paths::plain(root));
        command
    }
}

/// Judges `command` with `permissions` (0008 §2/§3). `Ok` when it may run now.
pub fn plan_shell(
    command: &str,
    timeout_secs: Option<u64>,
    permissions: &Permissions,
) -> Result<ShellPlan, ShellBlocked> {
    if command.trim().is_empty() {
        return Err(ShellBlocked::Rejected(ToolResult::rejected(
            ErrorCode::InvalidArgs,
            "command 不能为空",
            "",
        )));
    }
    let plan = ShellPlan::approved(command, timeout_secs);
    let action = Action::Shell {
        command,
        dialect: plan.interpreter.dialect(),
    };
    match permissions.decide(&action) {
        Decision::Allow => Ok(plan),
        Decision::Deny { reason } => Err(ShellBlocked::Rejected(denied(reason))),
        Decision::Ask {
            reason,
            class,
            risk,
        } => Err(ShellBlocked::AskNeeded {
            plan,
            reason,
            class,
            risk,
        }),
    }
}

/// [`plan_shell`] then [`ShellPlan::run`]. Callers that snapshot the workspace around
/// non-read-only lines use the two steps instead.
pub async fn run_shell(
    ctx: &ToolContext<'_>,
    command: &str,
    timeout_secs: Option<u64>,
    cancel: &CancellationToken,
    permissions: &Permissions,
) -> Result<ShellRun, ShellBlocked> {
    let plan = plan_shell(command, timeout_secs, permissions)?;
    Ok(plan.run(ctx, cancel).await)
}

/// The result when the user said no to a confirmation.
pub fn denied_by_user(command: &str) -> ToolResult {
    denied(format!("[已拒绝：用户不允许运行 {}]", command.trim()))
}

fn denied(reason: String) -> ToolResult {
    let mut result = ToolResult::rejected(
        ErrorCode::PermissionDenied,
        reason.clone(),
        "换用只读命令，或用 edit/write 修改文件；构建和测试用 verify",
    );
    result.observation = reason;
    result
}

fn seconds(duration: Duration) -> String {
    format!("{:.1}s", duration.as_secs_f64())
}

/// `-EncodedCommand` takes base64 of UTF-16LE: no quoting rules to get wrong.
fn encode_powershell(script: &str) -> String {
    let bytes: Vec<u8> = script.encode_utf16().flat_map(u16::to_le_bytes).collect();
    base64(&bytes)
}

fn base64(bytes: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b = [
            chunk[0],
            *chunk.get(1).unwrap_or(&0),
            *chunk.get(2).unwrap_or(&0),
        ];
        let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
        for i in 0..4 {
            if i <= chunk.len() {
                out.push(TABLE[(n >> (18 - 6 * i) & 63) as usize] as char);
            } else {
                out.push('=');
            }
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::testutil::Fixture;
    use cl_safety::permission::Mode;

    fn non_interactive() -> Permissions {
        Permissions::new(Mode::Ask, false)
    }

    fn sleep_line() -> &'static str {
        if cfg!(windows) {
            "Start-Sleep -Seconds 30"
        } else {
            "sleep 30"
        }
    }

    #[test]
    fn base64_matches_known_values() {
        assert_eq!(base64(b"Man"), "TWFu");
        assert_eq!(base64(b"Ma"), "TWE=");
        assert_eq!(base64(b"M"), "TQ==");
    }

    #[tokio::test]
    async fn runs_in_the_workspace_with_exit_code_and_duration() {
        let fx = Fixture::new();
        fx.write("marker.txt", "x");
        let line = if cfg!(windows) {
            "Get-ChildItem -Name"
        } else {
            "ls"
        };
        let run = run_shell(
            &fx.ctx(),
            line,
            None,
            &CancellationToken::new(),
            &non_interactive(),
        )
        .await
        .unwrap();
        assert!(run.read_only, "{:?}", run.category);
        assert!(run.result.executed && !run.result.workspace_mutated);
        assert!(
            run.result.observation.contains("marker.txt"),
            "{}",
            run.result.observation
        );
        assert!(
            run.result.observation.contains("[退出码 0，耗时 "),
            "{}",
            run.result.observation
        );
        assert_eq!(run.exit_code, Some(0));

        let failing = if cfg!(windows) {
            "cmd /c exit 3"
        } else {
            "exit 3"
        };
        let run = ShellPlan::approved(failing, None)
            .run(&fx.ctx(), &CancellationToken::new())
            .await;
        assert_eq!(run.exit_code, Some(3), "{}", run.result.observation);
        assert!(run.result.observation.contains("[退出码 3"));
        assert!(
            run.result.workspace_mutated,
            "not read-only: may have changed files"
        );
    }

    #[tokio::test]
    async fn denied_in_non_interactive_mode_and_asks_when_interactive() {
        let Err(ShellBlocked::Rejected(result)) =
            plan_shell("git push origin main", None, &non_interactive())
        else {
            panic!("git push must be refused");
        };
        assert_eq!(result.error_code, Some(ErrorCode::PermissionDenied));
        assert!(!result.executed);
        assert!(
            result.observation.starts_with("[已拒绝：")
                && result.observation.contains("非交互模式"),
            "{}",
            result.observation
        );
        let blocked = plan_shell(
            "git push origin main",
            Some(5),
            &Permissions::new(Mode::Ask, true),
        )
        .unwrap_err();
        let ShellBlocked::AskNeeded { plan, .. } = blocked else {
            panic!("interactive ask expected");
        };
        assert!(!plan.read_only);
        assert_eq!(plan.timeout, Duration::from_secs(5));
        assert_eq!(ShellPlan::approved("x", Some(9999)).timeout, MAX_TIMEOUT);
        assert_eq!(ShellPlan::approved("x", None).timeout, DEFAULT_TIMEOUT);
    }

    #[tokio::test]
    async fn timeout_kills_the_command() {
        let fx = Fixture::new();
        let started = Instant::now();
        let run = ShellPlan::approved(sleep_line(), Some(1))
            .run(&fx.ctx(), &CancellationToken::new())
            .await;
        assert!(run.timed_out);
        assert_eq!(run.result.error_code, Some(ErrorCode::Timeout));
        assert!(run.result.executed);
        assert!(
            run.result.observation.contains("[已超时终止（1 秒）"),
            "{}",
            run.result.observation
        );
        assert!(started.elapsed() < Duration::from_secs(15));
    }

    #[tokio::test]
    async fn cancellation_kills_the_command() {
        let fx = Fixture::new();
        let cancel = CancellationToken::new();
        let trigger = cancel.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(300)).await;
            trigger.cancel();
        });
        let started = Instant::now();
        let run = ShellPlan::approved(sleep_line(), None)
            .run(&fx.ctx(), &cancel)
            .await;
        assert!(run.cancelled);
        assert_eq!(run.result.error_code, Some(ErrorCode::Cancelled));
        assert!(started.elapsed() < Duration::from_secs(15));
    }

    #[tokio::test]
    async fn environment_is_the_allowlist() {
        // SAFETY: test-only variables with unique names; nothing reads them concurrently.
        unsafe {
            std::env::set_var("CL_TOOLS_PLAIN_VAR", "leak1");
            std::env::set_var("CL_TOOLS_API_TOKEN", "leak2");
        }
        let fx = Fixture::new();
        let line = if cfg!(windows) {
            "Write-Output \"A=$env:CL_TOOLS_PLAIN_VAR B=$env:CL_TOOLS_API_TOKEN P=$([int]($env:PATH.Length -gt 0))\""
        } else {
            "echo \"A=$CL_TOOLS_PLAIN_VAR B=$CL_TOOLS_API_TOKEN P=${PATH:+1}\""
        };
        let run = ShellPlan::approved(line, None)
            .run(&fx.ctx(), &CancellationToken::new())
            .await;
        assert!(
            run.result.observation.contains("A= B= P=1"),
            "{}",
            run.result.observation
        );
    }

    #[tokio::test]
    async fn long_output_keeps_head_and_tail() {
        let fx = Fixture::new();
        let line = if cfg!(windows) {
            "1..2000 | ForEach-Object { \"line $_\" }"
        } else {
            "seq 1 2000 | sed 's/^/line /'"
        };
        let mut ctx = fx.ctx();
        ctx.limits.tool_limit = 400;
        let run = ShellPlan::approved(line, None)
            .run(&ctx, &CancellationToken::new())
            .await;
        let text = &run.result.observation;
        assert!(run.result.truncated);
        assert!(text.chars().count() <= 400, "{}", text.chars().count());
        assert!(text.starts_with("line 1\n"), "{text}");
        assert!(text.contains("[省略了"));
        assert!(text.contains("line 2000\n[退出码 0"), "{text}");
    }
}
