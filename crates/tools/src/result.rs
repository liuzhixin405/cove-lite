//! The unified tool result (0005 §1): structured fields every tool returns, plus the
//! short observation text given to the model.

use serde::{Deserialize, Serialize};

/// A precise, retryable error kind (0005 §1).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ErrorCode {
    /// The file changed since it was read in this step (0003 §3.4).
    StaleRead,
    /// The edited region was not read in this step and was not injected.
    NotRead,
    NotFound,
    /// `search` matched more than once (and `all` was not set).
    AmbiguousMatch,
    /// `search` matched nowhere; candidates are in the observation.
    NoMatch,
    /// A whitespace-insensitive match was found but `replace` cannot be re-indented safely.
    UnsafeIndent,
    PermissionDenied,
    UnsupportedEncoding,
    OutsideWorkspace,
    GitInternal,
    /// `write` target exists.
    Exists,
    Binary,
    /// `write` content over the size cap.
    TooLarge,
    /// The path is a directory where a file was expected.
    IsDirectory,
    Timeout,
    Cancelled,
    /// Arguments failed validation (empty `search`, `finish` without `verify`, bad regex…).
    InvalidArgs,
    /// Any other I/O or process failure.
    Io,
}

impl ErrorCode {
    /// The snake_case name shown to the model.
    pub fn as_str(self) -> &'static str {
        match self {
            Self::StaleRead => "stale_read",
            Self::NotRead => "not_read",
            Self::NotFound => "not_found",
            Self::AmbiguousMatch => "ambiguous_match",
            Self::NoMatch => "no_match",
            Self::UnsafeIndent => "unsafe_indent",
            Self::PermissionDenied => "permission_denied",
            Self::UnsupportedEncoding => "unsupported_encoding",
            Self::OutsideWorkspace => "outside_workspace",
            Self::GitInternal => "git_internal",
            Self::Exists => "exists",
            Self::Binary => "binary",
            Self::TooLarge => "too_large",
            Self::IsDirectory => "is_directory",
            Self::Timeout => "timeout",
            Self::Cancelled => "cancelled",
            Self::InvalidArgs => "invalid_args",
            Self::Io => "io",
        }
    }
}

impl std::fmt::Display for ErrorCode {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.as_str())
    }
}

/// What a tool returns (0005 §1). `observation` is the rendered text for the model;
/// the other fields are for the program (stage machine, event log, evaluation).
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct ToolResult {
    /// Whether the tool actually ran (`false` when validation refused it).
    pub executed: bool,
    /// Whether the workspace was changed.
    pub workspace_mutated: bool,
    /// Whether the output was cut to the cap.
    pub truncated: bool,
    pub error_code: Option<ErrorCode>,
    pub error_detail: Option<String>,
    pub next_hint: Option<String>,
    pub observation: String,
}

impl ToolResult {
    /// A successful, non-mutating result.
    pub fn ok(observation: impl Into<String>) -> Self {
        Self {
            executed: true,
            workspace_mutated: false,
            truncated: false,
            error_code: None,
            error_detail: None,
            next_hint: None,
            observation: observation.into(),
        }
    }

    /// Refused before running (`executed = false`).
    pub fn rejected(code: ErrorCode, detail: impl Into<String>, hint: impl Into<String>) -> Self {
        Self::error(false, code, detail.into(), hint.into())
    }

    /// Ran but failed (`executed = true`), e.g. a timeout.
    pub fn failed(code: ErrorCode, detail: impl Into<String>, hint: impl Into<String>) -> Self {
        Self::error(true, code, detail.into(), hint.into())
    }

    fn error(executed: bool, code: ErrorCode, detail: String, hint: String) -> Self {
        let mut observation = format!("[错误 {code}] {detail}");
        if !hint.is_empty() {
            observation.push_str(&format!("\n提示：{hint}"));
        }
        Self {
            executed,
            workspace_mutated: false,
            truncated: false,
            error_code: Some(code),
            error_detail: Some(detail),
            next_hint: (!hint.is_empty()).then_some(hint),
            observation,
        }
    }

    pub fn with_truncated(mut self, truncated: bool) -> Self {
        self.truncated = truncated;
        self
    }

    pub fn with_hint(mut self, hint: impl Into<String>) -> Self {
        self.next_hint = Some(hint.into());
        self
    }

    pub fn with_mutated(mut self, mutated: bool) -> Self {
        self.workspace_mutated = mutated;
        self
    }

    pub fn is_error(&self) -> bool {
        self.error_code.is_some()
    }
}

/// Maps a workspace path error to a refused result.
pub(crate) fn path_error(err: cl_infra::PathError, user_path: &str) -> ToolResult {
    use cl_infra::PathError;
    match err {
        PathError::OutsideWorkspace { .. } => ToolResult::rejected(
            ErrorCode::OutsideWorkspace,
            format!("路径不在工作区内：{user_path}"),
            "使用工作区内的相对路径",
        ),
        PathError::GitInternal { .. } => git_internal(user_path),
        PathError::Io { source, .. } if source.kind() == std::io::ErrorKind::NotFound => {
            not_found(user_path)
        }
        PathError::Io { source, .. } => {
            ToolResult::rejected(ErrorCode::Io, format!("{user_path}: {source}"), "")
        }
    }
}

pub(crate) fn git_internal(path: &str) -> ToolResult {
    ToolResult::rejected(
        ErrorCode::GitInternal,
        format!("不允许修改 .git 目录下的文件：{path}"),
        "需要 git 操作时通过 shell 运行",
    )
}

pub(crate) fn not_found(path: &str) -> ToolResult {
    ToolResult::rejected(
        ErrorCode::NotFound,
        format!("文件不存在：{path}"),
        "用 search 的 files_only 查找正确的路径",
    )
}
