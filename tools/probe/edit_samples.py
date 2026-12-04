r"""Realistic edit samples for the D5 edit-protocol comparison.

Each sample: id, path, content (exact file text), request (natural language),
expect (list of substrings that must appear in the edited file),
forbid (list of substrings that must NOT appear after editing).
"""


def tabs(s):
    """Convert 4-space leading indentation to tabs (Go style)."""
    out = []
    for line in s.split("\n"):
        n = len(line) - len(line.lstrip(" "))
        out.append("\t" * (n // 4) + " " * (n % 4) + line.lstrip(" "))
    return "\n".join(out)


def crlf(s):
    return s.replace("\n", "\r\n")


SAMPLES = []


def S(id, path, content, request, expect, forbid=()):
    SAMPLES.append({"id": id, "path": path, "content": content, "request": request,
                    "expect": list(expect), "forbid": list(forbid)})


S("rs-config-field", "crates/cove-core/src/config.rs", r'''use serde::Deserialize;
use std::path::PathBuf;

#[derive(Debug, Clone, Deserialize)]
pub struct Config {
    pub name: String,
    pub base_url: String,
    pub data_dir: PathBuf,
}

impl Config {
    pub fn default_data_dir() -> PathBuf {
        PathBuf::from(r"C:\Users\Public\cove-lite\data")
    }

    pub fn validate(&self) -> anyhow::Result<()> {
        if self.name.is_empty() {
            anyhow::bail!("config: \"name\" must not be empty");
        }
        Ok(())
    }
}
''', "Add a new public field `timeout: Option<u64>` to the `Config` struct, right after `base_url`.",
  ["    pub base_url: String,\n    pub timeout: Option<u64>,\n    pub data_dir: PathBuf,"])

S("rs-raw-string-json", "crates/cove-core/src/fixtures.rs", r'''pub const SAMPLE_REPLY: &str = r#"{"action":"read","path":"src\\main.rs","start":1}"#;

pub const SAMPLE_EDIT: &str = r#"{
    "action": "edit",
    "path": "src/lib.rs",
    "search": "fn old()",
    "replace": "fn new()"
}"#;

pub fn sample_names() -> Vec<&'static str> {
    vec!["read", "edit"]
}
''', 'In `SAMPLE_REPLY`, change the value of "start" from 1 to 40.',
  [r'''r#"{"action":"read","path":"src\\main.rs","start":40}"#;'''], [r'''"start":1}"#'''])

S("rs-windows-path", "crates/cove-cli/src/paths.rs", r'''use std::path::Path;

pub fn default_shell() -> &'static str {
    if cfg!(windows) {
        "C:\\Windows\\System32\\cmd.exe"
    } else {
        "/bin/sh"
    }
}

pub fn is_system_dir(p: &Path) -> bool {
    let s = p.to_string_lossy().to_lowercase();
    s.starts_with("c:\\windows\\") || s.starts_with("/usr/")
}
''', r'On Windows, make `default_shell` return the PowerShell path "C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe" (as a normal escaped Rust string) instead of cmd.exe.',
  [r'''"C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe"'''], [r'''cmd.exe"'''])

S("rs-format-escape", "crates/cove-core/src/report.rs", r'''pub fn render_row(name: &str, ok: bool, ms: u128) -> String {
    let mark = if ok { "PASS" } else { "FAIL" };
    format!("| {} | {} | {} ms |\n", name, mark, ms)
}

pub fn render_header() -> String {
    String::from("| name | result | time |\n|---|---|---|\n")
}
''', 'In `render_row`, wrap the name in double quotes in the output, i.e. the format string should print \\"{}\\" for the name.',
  [r'''format!("| \"{}\" | {} | {} ms |\n", name, mark, ms)'''])

S("rs-match-arm", "crates/cove-core/src/action.rs", r'''#[derive(Debug)]
pub enum Action {
    Read { path: String },
    Search { pattern: String },
    StepDone,
}

pub fn describe(a: &Action) -> String {
    match a {
        Action::Read { path } => format!("read {}", path),
        Action::Search { pattern } => format!("search /{}/", pattern),
        Action::StepDone => "step_done".to_string(),
    }
}
''', 'Add a new variant `Note { text: String }` to the `Action` enum, right after the `Search` variant (the match arm will be added in a later edit).',
  ["Search { pattern: String },\n    Note { text: String },\n    StepDone,"])

S("rs-regex-backslash", "crates/cove-core/src/extract.rs", r'''use regex::Regex;

pub fn error_regex() -> Regex {
    // file:line:col: message
    Regex::new(r"^(?P<file>[^:\s]+):(?P<line>\d+):(?P<col>\d+): (?P<msg>.*)$").unwrap()
}

pub fn warning_prefix() -> &'static str {
    "warning: "
}
''', 'Make the column group optional in the regex in `error_regex`: change `:(?P<col>\\d+)` to `(?::(?P<col>\\d+))?`.',
  [r'''Regex::new(r"^(?P<file>[^:\s]+):(?P<line>\d+)(?::(?P<col>\d+))?: (?P<msg>.*)$")'''])

S("rs-crlf-const", "crates/cove-core/src/limits.rs", crlf(r'''//! Hard limits used by the stage machine.

pub const MAX_STEPS: usize = 8;
pub const MAX_ACTIONS_PER_STEP: usize = 12;
pub const MAX_RETRIES: usize = 2;

pub fn describe() -> String {
    format!("steps={} actions={} retries={}", MAX_STEPS, MAX_ACTIONS_PER_STEP, MAX_RETRIES)
}
'''), "Change MAX_ACTIONS_PER_STEP from 12 to 16.",
  ["pub const MAX_ACTIONS_PER_STEP: usize = 16;"], ["usize = 12;"])

S("rs-test-assert", "crates/cove-core/tests/budget.rs", r'''use cove_core::budget::{reply_reserve, safety_margin};

#[test]
fn reserve_32k() {
    assert_eq!(reply_reserve(32_768), 4_096);
}

#[test]
fn margin_32k() {
    assert_eq!(safety_margin(32_768), 2_048);
}
''', "Add a new test function `reserve_128k` after `reserve_32k` asserting `reply_reserve(131_072)` equals `12_288`.",
  ["fn reserve_128k()", "assert_eq!(reply_reserve(131_072), 12_288);", "fn margin_32k()"])

S("py-fstring-quotes", "tools/report.py", r'''import json


def fmt_row(name, ok, ms):
    mark = "PASS" if ok else "FAIL"
    return f"| {name} | {mark} | {ms} ms |"


def load(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)
''', "In fmt_row, show the name wrapped in single quotes, e.g. | 'build' | PASS | 12 ms |.",
  ["| '{name}' |"])

S("py-windows-path", "tools/paths.py", r'''import os

DEFAULT_MODEL_DIR = "D:\\models\\gguf"
LOG_DIR = r"C:\ProgramData\cove\logs"


def model_path(name):
    return os.path.join(DEFAULT_MODEL_DIR, name + ".gguf")
''', r'Change DEFAULT_MODEL_DIR to the raw string r"D:\software\models" (use a raw string literal).',
  [r'''DEFAULT_MODEL_DIR = r"D:\software\models"'''], [r'''"D:\\models\\gguf"'''])

S("py-regex", "tools/parse_errors.py", r'''import re

RUSTC = re.compile(r"^error(\[E\d{4}\])?: (?P<msg>.+)$")
LOCATION = re.compile(r"^\s+--> (?P<file>[^:]+):(?P<line>\d+):(?P<col>\d+)$")


def parse(lines):
    out = []
    for line in lines:
        m = RUSTC.match(line)
        if m:
            out.append({"msg": m.group("msg")})
    return out
''', 'Make RUSTC also match warnings: change the leading `error` in the RUSTC regex to `(?P<kind>error|warning)`.',
  [r'''RUSTC = re.compile(r"^(?P<kind>error|warning)(\[E\d{4}\])?: (?P<msg>.+)$")'''])

S("py-dict-json", "tools/fixtures.py", r'''SCHEMA = {
    "type": "object",
    "properties": {
        "action": {"type": "string", "enum": ["read", "search", "done"]},
        "path": {"type": "string"},
    },
    "required": ["action"],
}
''', 'Add "note" to the action enum in SCHEMA (after "search").',
  ['"enum": ["read", "search", "note", "done"]'])

S("py-crlf-func", "tools/util.py", crlf(r'''def clamp(x, lo, hi):
    """Clamp x into [lo, hi]."""
    if x < lo:
        return lo
    if x > hi:
        return hi
    return x


def pct(a, b):
    return 0.0 if b == 0 else 100.0 * a / b
'''), "Make pct round its result to 1 decimal place using round(..., 1).",
  [["round(100.0 * a / b, 1)", "round(0.0 if b == 0 else 100.0 * a / b, 1)"]])

S("py-docstring-backslash", "tools/win.py", r'''def quote_arg(arg):
    """Quote an argument for cmd.exe.

    Backslashes before a quote must be doubled: a\"b -> "a\\\"b".
    """
    if " " not in arg and '"' not in arg:
        return arg
    return '"' + arg.replace('"', '\\"') + '"'
''', "Also quote the argument when it contains a tab character: extend the first condition so that args containing '\\t' are quoted too.",
  [["'\\t' not in arg", '"\\t" not in arg']])

S("ts-template-literal", "web/src/format.ts", r'''export function label(name: string, count: number): string {
  return `${name} (${count})`;
}

export function escapeHtml(s: string): string {
  return s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}
''', 'In escapeHtml also escape double quotes: append `.replace(/"/g, "&quot;")` to the chain.',
  ['.replace(/>/g, "&gt;").replace(/"/g, "&quot;");'])

S("ts-interface", "web/src/types.ts", r'''export interface ActionReply {
  action: "read" | "search" | "edit";
  reason?: string;
  path?: string;
}

export const DEFAULT_REPLY: ActionReply = { action: "read", path: "src/main.rs" };
''', 'Add an optional field `verify?: "build" | `test:${string}`;` to ActionReply after `path?: string;`.',
  ['path?: string;\n  verify?: "build" | `test:${string}`;'])

S("ts-regex", "web/src/paths.ts", r'''const WIN_ABS = /^[a-zA-Z]:\\/;

export function isAbsolute(p: string): boolean {
  return p.startsWith("/") || WIN_ABS.test(p);
}

export function toPosix(p: string): string {
  return p.replace(/\\/g, "/");
}
''', 'Also treat UNC paths (starting with two backslashes) as absolute: in isAbsolute add `|| p.startsWith("\\\\\\\\")`.',
  ['p.startsWith("\\\\\\\\")'])

S("go-tabs-struct", "internal/config/config.go", tabs(r'''package config

import "time"

type Config struct {
    BaseURL string `json:"base_url"`
    Model   string `json:"model"`
}

func Default() Config {
    return Config{
        BaseURL: "http://127.0.0.1:8080",
        Model:   "qwen",
    }
}
'''), 'Add a field `Timeout time.Duration` with json tag `json:"timeout"` to Config after Model.',
  ['Timeout', 'time.Duration', '`json:"timeout"`'])

S("go-printf", "internal/report/report.go", tabs(r'''package report

import "fmt"

func Row(name string, ok bool) string {
    mark := "FAIL"
    if ok {
        mark = "PASS"
    }
    return fmt.Sprintf("%s\t%s\n", name, mark)
}
'''), 'Quote the name in Row using %q instead of %s for the name.',
  ['fmt.Sprintf("%q\\t%s\\n", name, mark)'])

S("go-windows-path", "internal/paths/paths.go", tabs(r'''package paths

const DefaultDataDir = `C:\ProgramData\cove`

func LogFile() string {
    return DefaultDataDir + "\\logs\\cove.log"
}
'''), r'Change the log file name from cove.log to agent.log in LogFile.',
  [r'''"\\logs\\agent.log"'''], ["cove.log"])

S("rs-multiline-fn", "crates/cove-core/src/budget.rs", r'''/// Reply reserve R = clamp(W / 8, 4k, 12k).
pub fn reply_reserve(window: usize) -> usize {
    (window / 8).clamp(4_096, 12_288)
}

/// Safety margin M = clamp(W / 16, 1k, 4k).
pub fn safety_margin(window: usize) -> usize {
    (window / 16).clamp(1_024, 4_096)
}

/// Usable input U = W - R - M.
pub fn usable_input(window: usize) -> usize {
    window - reply_reserve(window) - safety_margin(window)
}
''', "Make usable_input use saturating_sub for both subtractions so it never underflows.",
  ["saturating_sub(reply_reserve(window))", "saturating_sub(safety_margin(window))"])

S("rs-error-msg-quotes", "crates/cove-cli/src/main.rs", r'''fn main() -> anyhow::Result<()> {
    let args: Vec<String> = std::env::args().collect();
    if args.len() < 2 {
        eprintln!("usage: cove-lite <task>");
        std::process::exit(2);
    }
    let task = &args[1];
    println!("task: '{}'", task);
    Ok(())
}
''', 'Change the usage message to: usage: cove-lite "<task>" [--yes]   (keep it an eprintln!, escape the quotes properly).',
  [r'''eprintln!("usage: cove-lite \"<task>\" [--yes]");'''])

S("rs-toml-in-string", "crates/cove-core/src/defaults.rs", r'''pub const DEFAULT_CONFIG: &str = r#"
[model]
base_url = "http://127.0.0.1:8080"
temperature = 0.2

[paths]
data = 'C:\Users\Public\cove'
"#;
''', "In DEFAULT_CONFIG, change temperature from 0.2 to 0.6.",
  ["temperature = 0.6"], ["temperature = 0.2"])
