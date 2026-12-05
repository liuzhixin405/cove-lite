//! Workspace tools for cove-lite (design 0005): `read`, `search`, `edit`, `write`,
//! `shell`, check-command error extraction ([`verify`]) and the regex repository map
//! ([`repomap`]).
//!
//! Every tool returns a [`ToolResult`] (0005 §1). The mutating tools (`edit`, `write`)
//! only *plan*: they compute the new file bytes in memory and return a plan; the caller
//! (the stage machine) writes it through cl-state's prepare/apply/commit sequence
//! (0004 §6) and then calls [`edit::on_applied`] / [`write::on_applied`] to refresh the
//! [`ReadLedger`].

pub mod edit;
pub mod ledger;
pub mod read;
pub mod repomap;
pub mod result;
pub mod search;
pub mod shell;
pub mod verify;
pub mod write;

mod matching;

pub use cl_budget::text::CostFn;
pub use edit::{
    EditArgs, EditPlan, LineChange, LineEditArgs, LineTarget, MatchKind, plan_edit, plan_lines,
};
pub use ledger::{EditCheck, ReadLedger};
pub use read::{ReadArgs, read, read_with_outline};
pub use repomap::RepoMap;
pub use result::{ErrorCode, ToolResult};
pub use search::{SearchArgs, SearchEngine, search, search_with};
pub use shell::{ShellBlocked, ShellPlan, ShellRun, plan_shell, run_shell};
pub use verify::{CheckOutcome, ExtractedError, Suggestion, extract_errors, run_check};
pub use write::{WriteArgs, WritePlan, plan_write};

use cl_infra::Workspace;
use sha2::{Digest, Sha256};

/// Per-call size parameters derived from the budget (0002 §1, §6).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ToolLimits {
    /// L: cap of one tool result, in tokens.
    pub tool_limit: usize,
    /// Default `read` line count of the tier.
    pub read_lines: usize,
    /// Search matches shown before falling back to per-file counts.
    pub search_max_hits: usize,
    /// R: reply reserve; `write` content is capped at R/2.
    pub reply_reserve: usize,
    /// T: target occupancy; error extraction keeps 5 errors below 24k, else 10.
    pub target: usize,
}

impl ToolLimits {
    pub fn from_budget(budget: &cl_budget::Budget) -> Self {
        Self {
            tool_limit: budget.tool_limit,
            read_lines: budget.params.read_lines,
            search_max_hits: budget.params.search_max_hits,
            reply_reserve: budget.reply_reserve,
            target: budget.target,
        }
    }
}

impl Default for ToolLimits {
    /// The 32k tier (0002 §6).
    fn default() -> Self {
        Self::from_budget(&cl_budget::Budget::new(
            cl_budget::formula::DEFAULT_WINDOW,
            &cl_budget::BudgetParams::default(),
        ))
    }
}

/// What every tool call needs: the workspace, the limits and the token cost function
/// used for truncation (e.g. `&|s| estimator.estimate(s)`).
#[derive(Clone, Copy)]
pub struct ToolContext<'a> {
    pub workspace: &'a Workspace,
    pub limits: ToolLimits,
    pub cost: CostFn<'a>,
}

/// The content hash used by the read ledger and plans: lowercase hex SHA-256 of the
/// raw file bytes.
pub fn content_hash(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    let mut out = String::with_capacity(64);
    for byte in digest {
        out.push_str(&format!("{byte:02x}"));
    }
    out
}

/// What a step check runs: `"build"` or `"test:<filter>"` (0003 §2).
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum VerifyKind {
    Build,
    /// Test with a filter appended to the configured test argv (may be empty).
    Test(String),
}

impl VerifyKind {
    /// Parses `"build"` or `"test:<filter>"`; `Err` is model-facing.
    pub fn parse(raw: &str) -> Result<Self, String> {
        let raw = raw.trim();
        if raw == "build" {
            return Ok(Self::Build);
        }
        if let Some(filter) = raw.strip_prefix("test:") {
            return Ok(Self::Test(filter.trim().to_owned()));
        }
        if raw == "test" {
            return Ok(Self::Test(String::new()));
        }
        Err(format!(
            "verify 只能是 \"build\" 或 \"test:<过滤条件>\"，收到 {raw:?}"
        ))
    }

    /// The argv to run: the configured build argv, or the configured test argv with the
    /// filter appended as one argument (never through a shell string, 0003 §3.4). A
    /// filter that is already one of the configured arguments (a pre-filtered test
    /// command such as `cargo test --lib config::trust` with `test:config::trust`) is
    /// not appended again. For `cargo test` the filter goes after `--` (libtest's own
    /// filter): `cargo test` takes only one positional TESTNAME, so appending a second
    /// one to a pre-filtered command is a usage error, while libtest ORs its filters.
    pub fn argv(&self, build: &[String], test: &[String]) -> Vec<String> {
        match self {
            Self::Build => build.to_vec(),
            Self::Test(filter) => {
                let mut argv = test.to_vec();
                if filter.is_empty() || test.iter().skip(1).any(|a| a == filter) {
                    return argv;
                }
                if is_cargo_test(test) && !test.iter().any(|a| a == "--") {
                    argv.push("--".to_owned());
                }
                argv.push(filter.clone());
                argv
            }
        }
    }
}

pub fn is_cargo_test(argv: &[String]) -> bool {
    let program = argv.first().map(|p| {
        std::path::Path::new(p)
            .file_stem()
            .map(|s| s.to_string_lossy().to_ascii_lowercase())
            .unwrap_or_default()
    });
    program.as_deref() == Some("cargo") && argv.get(1).is_some_and(|a| a == "test")
}

/// The optional pass-through verification fields of `edit`/`write` (0003 §2).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ChangeOptions {
    pub verify: Option<VerifyKind>,
    /// Only valid together with `verify`.
    pub finish: bool,
}

impl ChangeOptions {
    /// Validates the raw fields: `verify` format, and `finish` only with `verify`.
    pub fn parse(verify: Option<&str>, finish: Option<bool>) -> Result<Self, ToolResult> {
        let verify = match verify.map(str::trim).filter(|raw| !raw.is_empty()) {
            Some(raw) => Some(VerifyKind::parse(raw).map_err(|detail| {
                ToolResult::rejected(
                    ErrorCode::InvalidArgs,
                    detail,
                    "用 \"build\" 或 \"test:<过滤条件>\"",
                )
            })?),
            None => None,
        };
        let finish = finish.unwrap_or(false);
        if finish && verify.is_none() {
            return Err(ToolResult::rejected(
                ErrorCode::InvalidArgs,
                "finish 只在带 verify 时有效",
                "加上 verify，或去掉 finish",
            ));
        }
        Ok(Self { verify, finish })
    }
}

/// Count of lines as `read` numbers them (a trailing newline does not start a line).
pub(crate) fn line_count(text: &str) -> usize {
    if text.is_empty() {
        0
    } else {
        text.matches('\n').count() + usize::from(!text.ends_with('\n'))
    }
}

#[cfg(test)]
pub(crate) mod testutil {
    use super::*;

    pub fn chars(s: &str) -> usize {
        s.chars().count()
    }

    pub struct Fixture {
        pub dir: tempfile::TempDir,
        pub ws: Workspace,
    }

    impl Fixture {
        pub fn new() -> Self {
            let dir = tempfile::tempdir().unwrap();
            let ws = Workspace::open(dir.path()).unwrap();
            Self { dir, ws }
        }

        pub fn write(&self, rel: &str, bytes: impl AsRef<[u8]>) {
            let path = self.dir.path().join(rel);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, bytes).unwrap();
        }

        pub fn read(&self, rel: &str) -> Vec<u8> {
            std::fs::read(self.dir.path().join(rel)).unwrap()
        }

        pub fn ctx(&self) -> ToolContext<'_> {
            ToolContext {
                workspace: &self.ws,
                limits: ToolLimits::default(),
                cost: &chars,
            }
        }
    }

    #[test]
    fn change_options_validate_verify_and_finish() {
        assert_eq!(
            ChangeOptions::parse(Some("test:parse"), Some(true)).unwrap(),
            ChangeOptions {
                verify: Some(VerifyKind::Test("parse".into())),
                finish: true
            }
        );
        let err = ChangeOptions::parse(None, Some(true)).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::InvalidArgs));
        assert!(!err.executed);
        assert!(ChangeOptions::parse(Some("lint"), None).is_err());
        assert_eq!(
            VerifyKind::Test("a b".into()).argv(&[], &["cargo".into(), "test".into()]),
            ["cargo", "test", "--", "a b"]
        );
        assert_eq!(
            VerifyKind::Test("a b".into()).argv(&[], &["pytest".into()]),
            ["pytest", "a b"]
        );
        // A filter the configured test command already carries is not appended twice.
        let filtered: Vec<String> = ["cargo", "test", "--lib", "config::trust"]
            .map(str::to_owned)
            .to_vec();
        assert_eq!(VerifyKind::Test("config::trust".into()).argv(&[], &filtered), filtered);
        // cargo test takes one TESTNAME: another filter goes to libtest after `--`.
        assert_eq!(
            VerifyKind::Test("untrusted".into()).argv(&[], &filtered),
            ["cargo", "test", "--lib", "config::trust", "--", "untrusted"]
        );
        let with_sep: Vec<String> = ["cargo.exe", "test", "--", "--nocapture"].map(str::to_owned).to_vec();
        assert_eq!(
            VerifyKind::Test("x".into()).argv(&[], &with_sep),
            ["cargo.exe", "test", "--", "--nocapture", "x"]
        );
    }
}
