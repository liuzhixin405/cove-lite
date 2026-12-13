//! `write` (0005 §6), planning only: new files only, content capped at R/2 tokens.
//! The caller creates missing parent directories and writes the bytes (cl-state), then
//! calls [`on_applied`].

use cl_infra::ResolvedPath;

use crate::{
    ChangeOptions, ToolContext, content_hash,
    edit::model_text_to_lf,
    ledger::ReadLedger,
    line_count,
    result::{ErrorCode, ToolResult, git_internal, path_error},
};

/// Arguments of `write`.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct WriteArgs {
    pub path: String,
    pub content: String,
    pub options: ChangeOptions,
}

/// A computed new file, ready to be written.
#[derive(Clone, Debug)]
pub struct WritePlan {
    pub path: ResolvedPath,
    /// Workspace-relative, `/`-separated.
    pub rel: String,
    pub new_bytes: Vec<u8>,
    /// Hash of `new_bytes` (the expected `after_hash`).
    pub after_hash: String,
    pub total_lines: usize,
    /// Whether `.gitignore` ignores the path (the caller asks per 0008 §1/§2).
    pub gitignored: bool,
    pub observation: String,
    pub options: ChangeOptions,
}

impl WritePlan {
    /// The result to give the model once the plan was written.
    pub fn applied_result(&self) -> ToolResult {
        ToolResult::ok(self.observation.clone()).with_mutated(true)
    }
}

/// After the file was written (hash `new_hash`): the whole new file counts as read,
/// so the model can `edit` it right away.
pub fn on_applied(ledger: &mut ReadLedger, plan: &WritePlan, new_hash: &str) {
    ledger.invalidate(&[plan.rel.as_str()]);
    ledger.record_read(&plan.rel, 1, plan.total_lines.max(1), new_hash);
}

/// Plans `args`. `Err` is the refusal to give the model.
pub fn plan_write(ctx: &ToolContext<'_>, args: &WriteArgs) -> Result<WritePlan, ToolResult> {
    let resolved = ctx
        .workspace
        .resolve(&args.path)
        .map_err(|err| path_error(err, &args.path))?;
    let rel = resolved.rel().to_owned();
    if rel.is_empty() {
        return Err(ToolResult::rejected(
            ErrorCode::InvalidArgs,
            "path 不能是工作区根目录",
            "",
        ));
    }
    if ctx.workspace.is_git_internal(&resolved) {
        return Err(git_internal(&rel));
    }
    if resolved.exists() {
        let what = if resolved.abs().is_dir() {
            "目录"
        } else {
            "文件"
        };
        return Err(ToolResult::rejected(
            ErrorCode::Exists,
            format!("{what}已存在：{rel}"),
            "write 只能新建文件，文件没有改动；修改已有文件请 read 要改的位置，再用 insert_lines / replace_lines（或 edit）只改那几行",
        ));
    }
    let cap = ctx.limits.reply_reserve / 2;
    let size = (ctx.cost)(&args.content);
    if size > cap {
        return Err(ToolResult::rejected(
            ErrorCode::TooLarge,
            format!("content 约 {size} token，超过上限 {cap} token"),
            "先写一个骨架（类型和函数签名），再用 edit 分段补充",
        ));
    }
    let content = with_consistent_line_endings(&args.content);
    let total_lines = line_count(&content);
    let new_bytes = content.into_bytes();
    let gitignored = crate::search::is_ignored(ctx.workspace.root(), resolved.abs());
    Ok(WritePlan {
        after_hash: content_hash(&new_bytes),
        observation: format!("已新建 {rel}（{total_lines} 行）"),
        path: resolved,
        rel,
        new_bytes,
        total_lines,
        gitignored,
        options: args.options.clone(),
    })
}

/// `content` with one line ending throughout: CRLF when the model wrote any CRLF, LF
/// otherwise. A stray `\r` (alone, or repeated before `\n`) becomes that line ending
/// instead of an isolated CR in the new file.
fn with_consistent_line_endings(content: &str) -> String {
    if !content.contains('\r') {
        return content.to_owned();
    }
    let lf = model_text_to_lf(content);
    if content.contains("\r\n") {
        lf.replace('\n', "\r\n")
    } else {
        lf
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{EditArgs, edit::plan_edit, testutil::Fixture};

    fn args(path: &str, content: &str) -> WriteArgs {
        WriteArgs {
            path: path.into(),
            content: content.into(),
            ..Default::default()
        }
    }

    #[test]
    fn plans_new_files_and_marks_them_read() {
        let fx = Fixture::new();
        let plan = plan_write(
            &fx.ctx(),
            &args("src/new/mod.rs", "pub fn a() {}\npub fn b() {}\n"),
        )
        .unwrap();
        assert_eq!(plan.rel, "src/new/mod.rs");
        assert!(!plan.path.abs().exists(), "plan must not write");
        assert_eq!(plan.observation, "已新建 src/new/mod.rs（2 行）");
        assert!(!plan.gitignored);
        let result = plan.applied_result();
        assert!(result.executed && result.workspace_mutated);
        fx.ws.write(&plan.path, &plan.new_bytes).unwrap();
        let mut ledger = ReadLedger::new();
        on_applied(&mut ledger, &plan, &plan.after_hash);
        let edit = EditArgs {
            path: "src/new/mod.rs".into(),
            search: "pub fn b() {}".into(),
            replace: "pub fn c() {}".into(),
            ..Default::default()
        };
        assert!(plan_edit(&fx.ctx(), &ledger, &edit).is_ok());
    }

    #[test]
    fn stray_carriage_returns_follow_the_content_line_ending() {
        let fx = Fixture::new();
        let crlf = plan_write(&fx.ctx(), &args("a.cs", "class A\r\n{\r\r\n}\r")).unwrap();
        assert_eq!(crlf.new_bytes, b"class A\r\n{\r\n}\r\n");
        assert_eq!(crlf.total_lines, 3);
        let lf = plan_write(&fx.ctx(), &args("b.cs", "class B\n{\r}\n")).unwrap();
        assert_eq!(lf.new_bytes, b"class B\n{\n}\n");
        let clean = plan_write(&fx.ctx(), &args("c.cs", "class C\r\n{\r\n}\r\n")).unwrap();
        assert_eq!(clean.new_bytes, b"class C\r\n{\r\n}\r\n");
    }

    #[test]
    fn rejects_existing_git_outside_and_too_large() {
        let fx = Fixture::new();
        fx.write("a.rs", "x");
        let err = plan_write(&fx.ctx(), &args("a.rs", "y")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::Exists));
        assert!(!err.executed && !err.workspace_mutated);
        assert!(err.next_hint.as_deref().unwrap().contains("edit"));
        let err = plan_write(&fx.ctx(), &args(".git/hooks/pre-commit", "y")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::GitInternal));
        let err = plan_write(&fx.ctx(), &args("../escape.rs", "y")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::OutsideWorkspace));
        let mut ctx = fx.ctx();
        ctx.limits.reply_reserve = 100;
        let err = plan_write(&ctx, &args("big.rs", &"x".repeat(51))).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::TooLarge));
        assert!(err.next_hint.as_deref().unwrap().contains("骨架"));
        assert!(plan_write(&ctx, &args("ok.rs", &"x".repeat(50))).is_ok());
    }
}
