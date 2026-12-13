//! Project check commands and error extraction (0005 §9).
//!
//! The program runs configured build/test commands as argv (never through a shell
//! string) for step and overall verification (0003 §3.5/§3.6). From the output it
//! extracts "file:line + message" for cargo, Go, pytest, tsc, MSBuild, or a generic `path:line`
//! fallback; deduplicated, at most 10 (5 when T < 24k), listed first, followed by the
//! raw output cut by the shell rule.

use std::{
    sync::LazyLock,
    time::{Duration, Instant},
};

use cl_infra::process::{RunOptions, run_command};
use regex::Regex;
use tokio_util::sync::CancellationToken;

use crate::{
    ToolContext,
    result::{ErrorCode, ToolResult},
};

/// Default timeout of a check command (0008 §6).
pub const DEFAULT_CHECK_TIMEOUT: Duration = Duration::from_secs(600);
/// Characters kept per extracted message.
const MESSAGE_CHARS: usize = 300;

/// One extracted error.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct ExtractedError {
    /// `/`-separated, without a leading `./`.
    pub file: Option<String>,
    pub line: Option<usize>,
    pub message: String,
}

impl ExtractedError {
    /// `file:line: message` (parts that are missing are left out).
    pub fn render(&self) -> String {
        match (&self.file, self.line) {
            (Some(file), Some(line)) => format!("{file}:{line}: {}", self.message),
            (Some(file), None) => format!("{file}: {}", self.message),
            _ => self.message.clone(),
        }
    }
}

/// The result of one check run.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CheckOutcome {
    pub passed: bool,
    pub exit_code: Option<i32>,
    pub timed_out: bool,
    pub duration: Duration,
    pub errors: Vec<ExtractedError>,
    /// Named tests that libtest reported as passed (not ignored or merely matched).
    pub passed_tests: Vec<String>,
    /// Sum of "N passed" over libtest summaries (`cargo test` only; also with `-q`).
    pub passed_count: Option<usize>,
    pub assertion_failures: Vec<String>,
    /// Whole-line replacements rustc printed under `help:` of an error (0005 §9).
    pub suggestions: Vec<Suggestion>,
    /// The feedback text for the model: verdict, extracted errors, cut raw output.
    pub feedback: String,
    pub truncated: bool,
}

/// Errors kept: 5 when T < 24k, else 10.
pub fn max_errors(target: usize) -> usize {
    if target < 24_000 { 5 } else { 10 }
}

/// Runs `argv` in the workspace root with the allowlisted environment and no stdin.
/// `Err` only when it could not run (missing program, cancelled).
pub async fn run_check(
    ctx: &ToolContext<'_>,
    argv: &[String],
    timeout: Option<Duration>,
    cancel: &CancellationToken,
) -> Result<CheckOutcome, ToolResult> {
    let Some((program, args)) = argv.split_first() else {
        return Err(ToolResult::rejected(
            ErrorCode::InvalidArgs,
            "检查命令为空",
            "",
        ));
    };
    let root = ctx.workspace.root();
    // Resolve through PATH and PATHEXT so `npm` (npm.cmd) works on Windows too.
    let resolved = which::which_in(
        program,
        std::env::var_os("PATH"),
        cl_infra::paths::plain(root),
    )
    .unwrap_or_else(|_| program.into());
    let mut command = tokio::process::Command::new(resolved);
    command.args(args).current_dir(cl_infra::paths::plain(root));
    let timeout = timeout.unwrap_or(DEFAULT_CHECK_TIMEOUT);
    let started = Instant::now();
    let output = match run_command(
        command,
        RunOptions::new(timeout).script(argv.join(" ")),
        cancel.clone(),
    )
    .await
    {
        Ok(output) => output,
        Err(cl_infra::Error::Cancelled) => {
            return Err(ToolResult::failed(ErrorCode::Cancelled, "检查已取消", ""));
        }
        Err(err) => {
            return Err(ToolResult::failed(
                ErrorCode::Io,
                format!("无法运行检查命令 {}：{err}", argv.join(" ")),
                "检查项目配置里的检查命令",
            ));
        }
    };
    let duration = started.elapsed();
    let mut raw = output.stdout.trim_end().to_owned();
    if !output.stderr.trim().is_empty() {
        if !raw.is_empty() {
            raw.push('\n');
        }
        raw.push_str(output.stderr.trim_end());
    }
    let passed = output.code == Some(0) && !output.timed_out;
    let errors = if passed {
        Vec::new()
    } else {
        extract_errors(&raw, max_errors(ctx.limits.target))
    };
    let shown = argv.join(" ");
    let verdict = if passed {
        format!("检查通过：{shown}（耗时 {:.1}s）", duration.as_secs_f64())
    } else if output.timed_out {
        format!("检查超时（{} 秒）被终止：{shown}", timeout.as_secs())
    } else {
        let code = output.code.map_or("无".to_owned(), |code| code.to_string());
        format!(
            "检查失败：{shown}（退出码 {code}，耗时 {:.1}s）",
            duration.as_secs_f64()
        )
    };
    let (feedback, truncated) = if passed {
        (verdict, false)
    } else {
        render_failure(ctx, &verdict, &errors, &raw)
    };
    Ok(CheckOutcome {
        passed,
        exit_code: output.code,
        timed_out: output.timed_out,
        duration,
        errors,
        passed_tests: if crate::is_cargo_test(argv) {
            output.stdout.lines().filter_map(|line| {
                line.trim().strip_prefix("test ")?.strip_suffix(" ... ok").map(str::to_owned)
            }).collect()
        } else {
            Vec::new()
        },
        passed_count: crate::is_cargo_test(argv).then(|| {
            output.stdout.lines().filter_map(|line| {
                let rest = line.trim().strip_prefix("test result: ")?;
                let before = rest.split(" passed").next()?;
                before.rsplit(' ').next()?.parse::<usize>().ok()
            }).sum()
        }),
        assertion_failures: if crate::is_cargo_test(argv) && !output.timed_out && output.code == Some(101) {
            assertion_failures(&output.stdout)
        } else {
            Vec::new()
        },
        suggestions: if passed { Vec::new() } else { rust_suggestions(&raw) },
        feedback,
        truncated: truncated || output.truncated,
    })
}

/// One line rustc suggests replacing: `old` → `new` at `file:line` (as printed, with
/// the code's own indentation).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Suggestion {
    pub file: String,
    pub line: usize,
    pub old: String,
    pub new: String,
}

static SUGGEST_MINUS: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\s*(\d+) - (.*)$").unwrap());
static SUGGEST_PLUS: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\s*(\d+) \+ (.*)$").unwrap());
static SUGGEST_CODE: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\s*(\d+) \| (.*)$").unwrap());
static SUGGEST_MARK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\s*\| ( *)(\++)\s*$").unwrap());

/// Single-line suggestions under `help:` of rustc errors: the `NNN - old` / `NNN + new`
/// form, and the `NNN | new` line underlined only by `+++` (text inserted, e.g. `mut`).
/// Multi-line or ambiguous suggestions are skipped.
pub fn rust_suggestions(output: &str) -> Vec<Suggestion> {
    let text = ANSI.replace_all(output, "");
    let lines: Vec<&str> = text.lines().map(|l| l.trim_end_matches('\r')).collect();
    let mut out: Vec<Suggestion> = Vec::new();
    let (mut file, mut in_error) = (None::<String>, false);
    let mut i = 0;
    while i < lines.len() {
        let line = lines[i];
        if line.starts_with("error") {
            in_error = true;
        } else if line.starts_with("warning") {
            in_error = false;
        }
        if let Some(arrow) = RUST_ARROW.captures(line) {
            file = Some(clean_path(&arrow[1]));
        }
        let help = line.trim_start().starts_with("help:");
        if !(help && in_error) || file.is_none() {
            i += 1;
            continue;
        }
        // The help block: until a blank line or the next top-level diagnostic.
        let mut block = Vec::new();
        let mut j = i + 1;
        while j < lines.len() && !lines[j].trim().is_empty() && !lines[j].starts_with("error") && !lines[j].starts_with("warning") && !lines[j].trim_start().starts_with("help:") {
            block.push(lines[j]);
            j += 1;
        }
        let minus: Vec<_> = block.iter().filter_map(|l| SUGGEST_MINUS.captures(l)).collect();
        let plus: Vec<_> = block.iter().filter_map(|l| SUGGEST_PLUS.captures(l)).collect();
        let file_now = file.clone().unwrap_or_default();
        if minus.len() == 1 && plus.len() == 1 && minus[0][1] == plus[0][1] {
            out.push(Suggestion {
                file: file_now,
                line: minus[0][1].parse().unwrap_or(0),
                old: minus[0][2].to_owned(),
                new: plus[0][2].to_owned(),
            });
        } else if minus.is_empty() && plus.is_empty() {
            let codes: Vec<usize> = (0..block.len()).filter(|&k| SUGGEST_CODE.is_match(block[k])).collect();
            if let [k] = codes[..]
                && let Some(mark) = block.get(k + 1).and_then(|l| SUGGEST_MARK.captures(l))
                && let Some(code) = SUGGEST_CODE.captures(block[k])
            {
                let new = code[2].to_owned();
                let (col, mut len) = (mark[1].len(), mark[2].len());
                // `+++` underlines `mut` of an inserted `mut `: take the space too.
                if new.as_bytes().get(col + len) == Some(&b' ') && (col == 0 || new.as_bytes().get(col - 1) == Some(&b' ')) {
                    len += 1;
                }
                if col + len <= new.len() && new.is_char_boundary(col) && new.is_char_boundary(col + len) {
                    out.push(Suggestion {
                        file: file_now,
                        line: code[1].parse().unwrap_or(0),
                        old: format!("{}{}", &new[..col], &new[col + len..]),
                        new,
                    });
                }
            }
        }
        i = j;
    }
    out.retain(|s| s.line > 0 && s.old != s.new);
    out.dedup_by(|a, b| a.file == b.file && a.line == b.line);
    out
}

fn assertion_failures(stdout: &str) -> Vec<String> {
    let mut failures = Vec::new();
    let mut current = None;
    for line in stdout.lines().map(str::trim) {
        if let Some(name) = line.strip_prefix("---- ").and_then(|s| s.strip_suffix(" stdout ----")) {
            current = Some(name);
        } else if line == "failures:" || line.starts_with("test result:") {
            current = None;
        } else if (line.starts_with("assertion failed:") || line.starts_with("assertion `left ")
            || line.starts_with("assertion `right ")) && let Some(name) = current.take()
            && stdout.lines().any(|line| line.trim().strip_prefix("test ").and_then(|s| s.strip_suffix(" ... FAILED")) == Some(name))
        {
            failures.push(name.to_owned());
        }
    }
    failures
}

/// Verdict, numbered errors, then the raw output cut to what is left of L.
pub fn render_failure(
    ctx: &ToolContext<'_>,
    verdict: &str,
    errors: &[ExtractedError],
    raw: &str,
) -> (String, bool) {
    let mut head = format!("{verdict}\n");
    if !errors.is_empty() {
        head.push_str(&format!("错误（{} 条）：\n", errors.len()));
        for (index, error) in errors.iter().enumerate() {
            head.push_str(&format!("{}. {}\n", index + 1, error.render()));
        }
    }
    if raw.trim().is_empty() {
        return (head.trim_end().to_owned(), false);
    }
    let label = "输出：\n";
    let left = ctx
        .limits
        .tool_limit
        .saturating_sub((ctx.cost)(&head) + (ctx.cost)(label) + 8);
    let cut = cl_budget::truncate_shell(raw, left, ctx.cost);
    (
        format!(
            "{head}{}{}",
            if cut.truncated {
                "输出（已截取）：\n"
            } else {
                label
            },
            cut.text.trim_end()
        ),
        cut.truncated,
    )
}

const FILE: &str = r"(?:[A-Za-z]:[\\/])?[\w.\-/\\@+]+\.[A-Za-z][A-Za-z0-9]*";

static ANSI: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\x1b\[[0-9;?]*[A-Za-z]").unwrap());
static RUST_HEAD: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^(error(?:\[E\d+\])?): (.+)$").unwrap());
static RUST_ARROW: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(&format!(r"^\s*--> ({FILE}):(\d+)(?::\d+)?")).unwrap());
/// `file:line[:col]: message` (cargo short, Go, gcc-like, pytest's short traceback).
static COLON: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(&format!(r"^\s*({FILE}):(\d+)(?::\d+)?:\s*(.+)$")).unwrap());
static TSC_PAREN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(&format!(r"^\s*({FILE})\((\d+),\d+\): (error TS\d+: .+)$")).unwrap()
});
/// MSBuild and the compilers it runs (`csc`, `vbc`, `fsc`):
/// `file(line[,column[,end line,end column]]): error CODE: message [project]`.
/// The project in brackets is left out of the message; warnings do not match.
static MSBUILD: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(&format!(
        r"^\s*({FILE})\((\d+)(?:,\d+){{0,3}}\): (error [A-Z]+\d+: .+?)(?: \[[^\[\]]+\])?$"
    ))
    .unwrap()
});
static TSC_DASH: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(&format!(r"^\s*({FILE}):(\d+):\d+ - (error TS\d+: .+)$")).unwrap());
static PYTEST_FAILED: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^(?:FAILED|ERROR) (\S+?\.py)(?:::(\S+))?(?: - (.+))?$").unwrap());
static PY_FRAME: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r#"^\s*File "([^"]+)", line (\d+)"#).unwrap());
static GENERIC: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(&format!(r"({FILE}):(\d+)")).unwrap());

fn clean_path(path: &str) -> String {
    let path = path.replace('\\', "/");
    path.strip_prefix("./").unwrap_or(&path).to_owned()
}

fn message(text: &str) -> String {
    cl_infra::text::clip_chars(text.trim(), MESSAGE_CHARS)
}

/// `note: …` / `help: …` as a line of its own, `= note: …`, or a label after the
/// carets (`^^^ help: …`).
static RUST_SUB: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^(?:\s*=\s*|\s*\|[\s|]*[\^\-~]+\s+|)(note|help): (.+)$").unwrap()
});

/// The first `note:` and the first `help:` line of the rustc diagnostic whose body is
/// `body` (up to the next top-level `error`/`warning`), 0005 §9. A `note:` heading its
/// own snippet gets that snippet's location.
fn rust_note_and_help(body: &[&str]) -> Vec<String> {
    let mut note: Option<String> = None;
    let mut help: Option<String> = None;
    for (k, line) in body.iter().enumerate() {
        if line.starts_with("error") || line.starts_with("warning") {
            break;
        }
        let Some(caps) = RUST_SUB.captures(line) else {
            continue;
        };
        let slot = if &caps[1] == "note" { &mut note } else { &mut help };
        if slot.is_some() {
            continue;
        }
        let mut text = format!("{}: {}", &caps[1], cl_infra::text::clip_chars(caps[2].trim(), 200));
        if !line.starts_with(char::is_whitespace)
            && let Some(arrow) = body.get(k + 1).and_then(|next| RUST_ARROW.captures(next))
        {
            text.push_str(&format!(" ({}:{})", clean_path(&arrow[1]), &arrow[2]));
        }
        *slot = Some(text);
        if note.is_some() && help.is_some() {
            break;
        }
    }
    note.into_iter().chain(help).collect()
}

/// Extracts at most `max` deduplicated errors from check output (ANSI colors removed).
pub fn extract_errors(output: &str, max: usize) -> Vec<ExtractedError> {
    let text = ANSI.replace_all(output, "");
    let lines: Vec<&str> = text
        .lines()
        .map(|line| line.trim_end_matches('\r'))
        .collect();
    let mut found: Vec<ExtractedError> = Vec::new();
    let push = |found: &mut Vec<ExtractedError>, error: ExtractedError| {
        if !found.contains(&error) {
            found.push(error);
        }
    };
    let mut traceback: Option<(String, usize)> = None;
    let mut in_traceback = false;
    for (index, line) in lines.iter().enumerate() {
        if let Some(caps) = RUST_HEAD.captures(line) {
            let arrow = lines
                .iter()
                .skip(index + 1)
                .take(4)
                .find_map(|next| RUST_ARROW.captures(next));
            if let Some(arrow) = arrow {
                let mut text = message(&format!("{}: {}", &caps[1], &caps[2]));
                for extra in rust_note_and_help(&lines[index + 1..]) {
                    text.push_str("\n  ");
                    text.push_str(&extra);
                }
                push(
                    &mut found,
                    ExtractedError {
                        file: Some(clean_path(&arrow[1])),
                        line: arrow[2].parse().ok(),
                        message: text,
                    },
                );
            }
            continue;
        }
        if let Some(caps) = TSC_PAREN
            .captures(line)
            .or_else(|| TSC_DASH.captures(line))
            .or_else(|| MSBUILD.captures(line))
        {
            push(
                &mut found,
                ExtractedError {
                    file: Some(clean_path(&caps[1])),
                    line: caps[2].parse().ok(),
                    message: message(&caps[3]),
                },
            );
            continue;
        }
        if let Some(caps) = PYTEST_FAILED.captures(line) {
            let test = caps.get(2).map_or("", |m| m.as_str());
            let detail = caps.get(3).map_or("", |m| m.as_str());
            let text = match (test.is_empty(), detail.is_empty()) {
                (false, false) => format!("{test} - {detail}"),
                (false, true) => test.to_owned(),
                (true, _) => detail.to_owned(),
            };
            push(
                &mut found,
                ExtractedError {
                    file: Some(clean_path(&caps[1])),
                    line: None,
                    message: message(if text.is_empty() { "failed" } else { &text }),
                },
            );
            continue;
        }
        if line.starts_with("Traceback (most recent call last)") {
            in_traceback = true;
            traceback = None;
            continue;
        }
        if in_traceback {
            if let Some(caps) = PY_FRAME.captures(line) {
                traceback = Some((clean_path(&caps[1]), caps[2].parse().unwrap_or(0)));
                continue;
            }
            if !line.starts_with(char::is_whitespace) && !line.is_empty() {
                in_traceback = false;
                if let Some((file, number)) = traceback.take() {
                    push(
                        &mut found,
                        ExtractedError {
                            file: Some(file),
                            line: Some(number),
                            message: message(line),
                        },
                    );
                }
            }
            continue;
        }
        if let Some(caps) = COLON.captures(line) {
            let text = caps[3].trim();
            if text.starts_with("warning") || text.starts_with("note:") {
                continue;
            }
            push(
                &mut found,
                ExtractedError {
                    file: Some(clean_path(&caps[1])),
                    line: caps[2].parse().ok(),
                    message: message(text),
                },
            );
        }
    }
    if found.is_empty() {
        for (index, line) in lines.iter().enumerate() {
            let Some(caps) = GENERIC.captures(line) else {
                continue;
            };
            let context: Vec<&str> = lines[index..(index + 3).min(lines.len())]
                .iter()
                .map(|line| line.trim())
                .filter(|line| !line.is_empty())
                .collect();
            push(
                &mut found,
                ExtractedError {
                    file: Some(clean_path(&caps[1])),
                    line: caps[2].parse().ok(),
                    message: message(&context.join(" | ")),
                },
            );
        }
    }
    found.truncate(max);
    found
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::testutil::Fixture;

    fn rendered(output: &str) -> Vec<String> {
        extract_errors(output, 10)
            .iter()
            .map(ExtractedError::render)
            .collect()
    }

    #[test]
    fn cargo_long_and_short_formats() {
        let long = "   Compiling demo v0.1.0\n\x1b[1merror[E0425]\x1b[0m: cannot find value `x` in this scope\n --> src\\main.rs:3:13\n  |\n3 |     let y = x;\n  |             ^ not found\n\nwarning: unused variable\n --> src/lib.rs:1:5\nerror: aborting due to 1 previous error\nerror: could not compile `demo`\n";
        assert_eq!(
            rendered(long),
            ["src/main.rs:3: error[E0425]: cannot find value `x` in this scope"]
        );
        let short = "src/main.rs:3:13: error[E0425]: cannot find value `x` in this scope\nsrc/lib.rs:1:5: warning: unused variable\nsrc/main.rs:3:13: error[E0425]: cannot find value `x` in this scope\n";
        assert_eq!(
            rendered(short),
            ["src/main.rs:3: error[E0425]: cannot find value `x` in this scope"]
        );
    }

    #[test]
    fn go_pytest_tsc_and_generic() {
        let go = "# demo\n./main.go:10:5: undefined: foo\n--- FAIL: TestAdd (0.00s)\n    add_test.go:12: expected 3, got 4\nFAIL\n";
        assert_eq!(
            rendered(go),
            [
                "main.go:10: undefined: foo",
                "add_test.go:12: expected 3, got 4"
            ]
        );

        let pytest = "tests/test_calc.py:14: AssertionError\n=== short test summary info ===\nFAILED tests/test_calc.py::test_add - assert 3 == 4\n";
        assert_eq!(
            rendered(pytest),
            [
                "tests/test_calc.py:14: AssertionError",
                "tests/test_calc.py: test_add - assert 3 == 4"
            ]
        );
        let traceback = "Traceback (most recent call last):\n  File \"app/main.py\", line 3, in <module>\n    run()\n  File \"app/run.py\", line 7, in run\n    1/0\nZeroDivisionError: division by zero\n";
        assert_eq!(
            rendered(traceback),
            ["app/run.py:7: ZeroDivisionError: division by zero"]
        );

        let tsc = "src/app.ts(10,5): error TS2322: Type 'string' is not assignable to type 'number'.\nsrc/b.ts:3:1 - error TS2304: Cannot find name 'foo'.\n";
        assert_eq!(
            rendered(tsc),
            [
                "src/app.ts:10: error TS2322: Type 'string' is not assignable to type 'number'.",
                "src/b.ts:3: error TS2304: Cannot find name 'foo'."
            ]
        );

        let generic = "Something broke in lib/util.rb line\nat lib/util.rb:42 in `call'\n  detail one\n  detail two\n";
        assert_eq!(
            rendered(generic),
            ["lib/util.rb:42: at lib/util.rb:42 in `call' | detail one | detail two"]
        );
    }

    #[test]
    fn msbuild_errors_are_parsed_and_the_project_suffix_dropped() {
        // `dotnet build` prints each error twice (inline and in the summary) with the
        // project in brackets; the category stays English when messages are localized.
        let msbuild = "  AgentDemo.Core -> D:\\demo\\bin\\AgentDemo.Core.dll\r\nD:\\demo\\src\\Program.cs(12,5): error CS1002: ; expected [D:\\demo\\src\\App.csproj]\r\nD:\\demo\\src\\Program.cs(14,9): warning CS8602: Dereference of a possibly null reference. [D:\\demo\\src\\App.csproj]\r\nsrc\\Tool.cs(3,1,3,8): error CS0246: 未能找到类型或命名空间名“Foo” [D:\\demo\\src\\App.csproj]\r\n\r\nBuild FAILED.\r\n\r\nD:\\demo\\src\\Program.cs(12,5): error CS1002: ; expected [D:\\demo\\src\\App.csproj]\r\n";
        assert_eq!(
            rendered(msbuild),
            [
                "D:/demo/src/Program.cs:12: error CS1002: ; expected",
                "src/Tool.cs:3: error CS0246: 未能找到类型或命名空间名“Foo”"
            ]
        );
    }

    #[test]
    fn rustc_single_line_suggestions_are_parsed() {
        // Both from the line-edits reruns (E0308 char literal, E0596 missing `mut`).
        let out = "error[E0308]: mismatched types\n   --> src\\safety\\permission\\safety.rs:557:33\n    |\n557 |             .trim_matches(['\"', \"'\", '\\u{2018}'])\n    |                                 ^^^ expected `char`, found `&str`\n    |\nhelp: if you meant to write a `char` literal, use single quotes\n    |\n557 -             .trim_matches(['\"', \"'\", '\\u{2018}'])\n557 +             .trim_matches(['\"', '\\'', '\\u{2018}'])\n    |\n\nerror[E0596]: cannot borrow `state` as mutable, as it is not declared as mutable\n   --> src\\model\\routing.rs:367:21\n    |\n367 |                     state.next_task_model = None;\n    |                     ^^^^^ cannot borrow as mutable\n    |\nhelp: consider changing this to be mutable\n    |\n360 |         let mut state = self.state();\n    |             +++\n\nwarning: unused variable: `x`\n  --> src/a.rs:1:5\nhelp: if this is intentional, prefix it with an underscore\n  |\n1 -     let x = 1;\n1 +     let _x = 1;\n";
        let s = rust_suggestions(out);
        assert_eq!(s.len(), 2, "{s:?}");
        assert_eq!(s[0].file, "src/safety/permission/safety.rs");
        assert_eq!((s[0].line, s[0].new.as_str()), (557, "            .trim_matches(['\"', '\\'', '\\u{2018}'])"));
        assert_eq!(s[1].file, "src/model/routing.rs");
        assert_eq!((s[1].line, s[1].old.as_str(), s[1].new.as_str()), (360, "        let state = self.state();", "        let mut state = self.state();"));
    }

    #[test]
    fn rust_errors_carry_their_first_note_and_help() {
        // D4/54k: E0762 from critical-paths (05-judge.log), E0061 whose cause (a test fn
        // shadowing the tested one) was only in the note, from classify-rewrite-tests.
        let output = "   Compiling cove v0.3.3 (C:\\x\\wt)
error[E0762]: unterminated character literal
   --> src\\safety\\permission\\safety.rs:612:50
    |
612 |     let trimmed = path.trim_start_matches(&['/', '\\']);
    |                                                  ^^^^^^

error[E0423]: expected value, found struct `Settings`
  --> src\\config\\mod.rs:88:17
   |
40 | pub struct Settings {
   | ------------------- `Settings` defined here
...
88 |         let s = Settings;
   |                 ^^^^^^^^ help: use struct literal syntax instead: `Settings { show_reasoning: val }`
   |
   = note: a unit struct of this name exists elsewhere

error[E0061]: this function takes 0 arguments but 2 arguments were supplied
    --> src\\safety\\permission\\classify.rs:1080:9
     |
1080 |         may_rewrite_sources(command, Dialect::Posix)
     |         ^^^^^^^^^^^^^^^^^^^ -------  -------------- unexpected argument #2 of type `Dialect`
     |
note: function defined here
    --> src\\safety\\permission\\classify.rs:1077:8
     |
1077 |     fn may_rewrite_sources() {
     |        ^^^^^^^^^^^^^^^^^^^
help: remove the extra arguments
     |
1080 -         may_rewrite_sources(command, Dialect::Posix)
1080 +         may_rewrite_sources()
     |
note: a second note is not kept

For more information about this error, try `rustc --explain E0061`.
error: could not compile `cove` (lib) due to 3 previous errors
";
        assert_eq!(
            rendered(output),
            [
                "src/safety/permission/safety.rs:612: error[E0762]: unterminated character literal",
                "src/config/mod.rs:88: error[E0423]: expected value, found struct `Settings`\n  note: a unit struct of this name exists elsewhere\n  help: use struct literal syntax instead: `Settings { show_reasoning: val }`",
                "src/safety/permission/classify.rs:1080: error[E0061]: this function takes 0 arguments but 2 arguments were supplied\n  note: function defined here (src/safety/permission/classify.rs:1077)\n  help: remove the extra arguments",
            ]
        );
    }

    #[test]
    fn caps_at_max() {
        let many: String = (1..=20).map(|i| format!("a.go:{i}:1: bad {i}\n")).collect();
        assert_eq!(extract_errors(&many, max_errors(17_000)).len(), 5);
        assert_eq!(extract_errors(&many, max_errors(34_000)).len(), 10);
    }

    #[tokio::test]
    async fn runs_argv_and_lists_errors_before_raw_output() {
        let fx = Fixture::new();
        let argv: Vec<String> = if cfg!(windows) {
            vec![
                "cmd".into(),
                "/c".into(),
                "echo src/a.rs:3:1: error: boom& exit 2".into(),
            ]
        } else {
            vec![
                "sh".into(),
                "-c".into(),
                "echo 'src/a.rs:3:1: error: boom'; exit 2".into(),
            ]
        };
        let outcome = run_check(&fx.ctx(), &argv, None, &CancellationToken::new())
            .await
            .unwrap();
        assert!(!outcome.passed);
        assert_eq!(outcome.exit_code, Some(2));
        assert_eq!(outcome.errors.len(), 1);
        assert!(
            outcome.feedback.contains("检查失败："),
            "{}",
            outcome.feedback
        );
        assert!(
            outcome
                .feedback
                .contains("错误（1 条）：\n1. src/a.rs:3: error: boom\n输出：\n"),
            "{}",
            outcome.feedback
        );

        let ok: Vec<String> = if cfg!(windows) {
            vec!["cmd".into(), "/c".into(), "exit 0".into()]
        } else {
            vec!["true".into()]
        };
        let outcome = run_check(&fx.ctx(), &ok, None, &CancellationToken::new())
            .await
            .unwrap();
        assert!(outcome.passed && outcome.errors.is_empty());
        assert!(outcome.feedback.starts_with("检查通过："));
    }
}
