//! `edit` (0005 §5), planning only: finds `search` in the file, checks "read before
//! edit" against the [`ReadLedger`], and computes the new bytes in memory. The caller
//! writes them (cl-state prepare/apply/commit) and then calls [`on_applied`].
//!
//! Only UTF-8 files (with or without BOM) are edited. Matching runs on the LF view of the
//! file (what `read` shows); the new bytes keep the BOM and every untouched byte, and
//! the inserted text takes the line ending of the line it replaces.

use cl_infra::{ResolvedPath, text_encoding};

use crate::{
    ChangeOptions, ToolContext, content_hash,
    ledger::{EditCheck, ReadLedger},
    line_count,
    matching::{self, MatchError, Matched},
    result::{ErrorCode, ToolResult, git_internal, not_found, path_error},
};

pub use crate::ledger::Change as LineChange;

/// Changed regions shown in a successful result.
const SNIPPETS: usize = 3;
/// Context lines around each shown change.
const SNIPPET_CONTEXT: usize = 2;

/// Arguments of `edit`.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct EditArgs {
    pub path: String,
    pub search: String,
    pub replace: String,
    /// Replace every exact occurrence instead of requiring a unique one.
    pub all: bool,
    /// Pass-through `verify`/`finish` (validated by [`ChangeOptions::parse`]).
    pub options: ChangeOptions,
}

/// How `search` was found.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum MatchKind {
    Exact,
    /// Matched after collapsing whitespace; `reindented` when `replace` was re-indented
    /// into the file's indentation.
    WhitespaceInsensitive {
        reindented: bool,
    },
    /// Addressed by line numbers (`replace_lines` / `insert_lines`).
    Lines,
}

/// A computed edit, ready to be written.
#[derive(Clone, Debug)]
pub struct EditPlan {
    pub path: ResolvedPath,
    /// Workspace-relative, `/`-separated.
    pub rel: String,
    /// Hash of the file the plan was computed from (the checkpoint's `before_hash`).
    pub before_hash: String,
    /// Hash of `new_bytes` (the expected `after_hash`, known at `prepared`, 0004 §6).
    pub after_hash: String,
    pub new_bytes: Vec<u8>,
    pub match_kind: MatchKind,
    pub replacements: usize,
    /// Replaced regions in old and new line numbers, top to bottom.
    pub changes: Vec<LineChange>,
    /// New line count minus old line count.
    pub line_delta: isize,
    pub new_total_lines: usize,
    /// Whether `.gitignore` ignores the file (the caller asks per 0008 §1/§2).
    pub gitignored: bool,
    /// The success observation: the match description and each change with 2 lines of
    /// context.
    pub observation: String,
    pub truncated: bool,
    pub options: ChangeOptions,
    /// Matched only after undoing one escaping layer in `search`/`replace` (0005 §5
    /// level 3).
    pub unescaped: bool,
}

impl EditPlan {
    /// The result to give the model once the plan was written.
    pub fn applied_result(&self) -> ToolResult {
        ToolResult::ok(self.observation.clone())
            .with_mutated(true)
            .with_truncated(self.truncated)
    }
}

/// Refreshes the ledger after `plan` was written and the file now hashes to `new_hash`
/// (0003 §3.4 rule 3): the post-edit windows count as read, other regions shift. Only
/// the lines shown in the result keep usable line numbers.
pub fn on_applied(ledger: &mut ReadLedger, plan: &EditPlan, new_hash: &str) {
    ledger.on_edit(&plan.rel, &plan.changes, new_hash, plan.new_total_lines);
    for (first, last) in shown_windows(&plan.changes, plan.new_total_lines) {
        ledger.mark_numbered(&plan.rel, first, last);
    }
}

/// The new-line windows [`snippets`] shows.
fn shown_windows(changes: &[LineChange], total: usize) -> Vec<(usize, usize)> {
    changes
        .iter()
        .take(SNIPPETS)
        .map(|change| {
            let first = change.new_first.saturating_sub(SNIPPET_CONTEXT).max(1);
            let last = (change.new_last.max(change.new_first) + SNIPPET_CONTEXT).min(total);
            (first, last)
        })
        .collect()
}

/// `text` with one `\r` removed before each `\n`: the LF view the model works in.
pub(crate) fn to_lf(text: &str) -> String {
    text.replace("\r\n", "\n")
}

/// Text the model wrote (new code, not the file body) in the LF view: every line ending
/// becomes `\n`, including a stray `\r` (alone, or repeated before `\n`). Left in place,
/// such a `\r` would be written into a CRLF file as an isolated CR, which compilers
/// accept but which breaks line numbers and diffs.
pub(crate) fn model_text_to_lf(text: &str) -> String {
    if !text.contains('\r') {
        return text.to_owned();
    }
    let mut result = String::with_capacity(text.len());
    let mut characters = text.chars().peekable();
    while let Some(character) = characters.next() {
        if character != '\r' {
            result.push(character);
            continue;
        }
        // A run of `\r` with an optional `\n` right after it is one line ending.
        while characters.peek() == Some(&'\r') {
            characters.next();
        }
        if characters.peek() == Some(&'\n') {
            characters.next();
        }
        result.push('\n');
    }
    result
}

/// The byte offset in `original` of byte `lf_pos` of `to_lf(original)`; a `\n` that was
/// `\r\n` maps to its `\r`.
fn lf_to_original(original: &[u8], lf_pos: usize) -> usize {
    let (mut index, mut lf) = (0, 0);
    while lf < lf_pos && index < original.len() {
        if original[index] == b'\r' && original.get(index + 1) == Some(&b'\n') {
            index += 2;
        } else {
            index += 1;
        }
        lf += 1;
    }
    index
}

/// The ending of the line containing byte `at` of `original`; the file's dominant
/// ending for a last line without one.
fn ending_at(original: &str, at: usize) -> &'static str {
    match original[at..].find('\n') {
        Some(offset) if offset > 0 && original.as_bytes()[at + offset - 1] == b'\r' => "\r\n",
        Some(_) => "\n",
        None => {
            let crlf = original.matches("\r\n").count();
            if crlf * 2 > original.matches('\n').count() {
                "\r\n"
            } else {
                "\n"
            }
        }
    }
}

/// Plans `args`. `Err` is the refusal to give the model (nothing was changed).
pub fn plan_edit(
    ctx: &ToolContext<'_>,
    ledger: &ReadLedger,
    args: &EditArgs,
) -> Result<EditPlan, ToolResult> {
    let search = to_lf(&args.search);
    let replace = model_text_to_lf(&args.replace);
    if search.is_empty() {
        return Err(ToolResult::rejected(
            ErrorCode::InvalidArgs,
            "search 不能为空",
            "从 read 的结果里复制要改的原文",
        ));
    }
    if search == replace {
        return Err(ToolResult::rejected(
            ErrorCode::InvalidArgs,
            "replace 与 search 相同，没有改动",
            "",
        ));
    }
    let loaded = load(ctx, ledger, &args.path)?;
    let (bom, body) = loaded.split();
    let rel = loaded.rel.clone();
    let before_hash = loaded.before_hash.clone();
    let lf = to_lf(body);
    let (matched, replace, unescaped) = match matching::find(&lf, &search, &replace, args.all) {
        Ok(matched) => (matched, replace, false),
        Err(err @ MatchError::NoMatch { .. }) => match unescaped_match(&lf, &search, &replace) {
            Some((matched, replace)) => (matched, replace, true),
            None => return Err(match_error(&rel, &lf, &search, err)),
        },
        Err(err) => return Err(match_error(&rel, &lf, &search, err)),
    };
    // (LF start, LF end, LF inserted text), top to bottom.
    let (spans, match_kind): (Vec<(usize, usize, String)>, MatchKind) = match matched {
        Matched::Exact { spans } => (
            spans
                .into_iter()
                .map(|(s, e)| (s, e, replace.clone()))
                .collect(),
            MatchKind::Exact,
        ),
        Matched::Fuzzy {
            start,
            end,
            text,
            reindented,
            ..
        } => (
            vec![(start, end, text)],
            MatchKind::WhitespaceInsensitive { reindented },
        ),
    };
    let mut located = Vec::with_capacity(spans.len());
    for (start, end, text) in spans {
        let (old_first, old_last) = matching::line_range(&lf, start, end);
        match ledger.check_edit(&rel, old_first, old_last, &before_hash) {
            EditCheck::Ok => {}
            EditCheck::StaleRead => return Err(stale(&rel)),
            EditCheck::NotRead => {
                return Err(ToolResult::rejected(
                    ErrorCode::NotRead,
                    format!(
                        "{rel} 第 {} 行在本步骤内没有读过",
                        lines_label(old_first, old_last)
                    ),
                    format!(
                        "先用 read 读要改的位置（start={}）",
                        old_first.saturating_sub(5).max(1)
                    ),
                ));
            }
        }
        located.push(Span {
            start,
            end,
            text,
            old_first,
            old_last,
        });
    }
    build(ctx, &loaded, bom, body, &lf, located, match_kind, args.options.clone(), unescaped)
}

/// A file read for editing (UTF-8, not stale against the ledger).
struct Loaded {
    resolved: ResolvedPath,
    rel: String,
    bytes: Vec<u8>,
    before_hash: String,
    original: String,
}

impl Loaded {
    /// (BOM, body without it).
    fn split(&self) -> (&'static str, &str) {
        match self.original.strip_prefix(text_encoding::UTF8_BOM) {
            Some(body) => (text_encoding::UTF8_BOM, body),
            None => ("", self.original.as_str()),
        }
    }
}

fn load(ctx: &ToolContext<'_>, ledger: &ReadLedger, path: &str) -> Result<Loaded, ToolResult> {
    let resolved = ctx
        .workspace
        .resolve(path)
        .map_err(|err| path_error(err, path))?;
    let rel = resolved.rel().to_owned();
    if ctx.workspace.is_git_internal(&resolved) {
        return Err(git_internal(&rel));
    }
    if !resolved.exists() {
        return Err(not_found(path).with_hint("新建文件用 write"));
    }
    if resolved.abs().is_dir() {
        return Err(ToolResult::rejected(
            ErrorCode::IsDirectory,
            format!("{rel} 是目录"),
            "",
        ));
    }
    let bytes = std::fs::read(resolved.abs())
        .map_err(|err| ToolResult::rejected(ErrorCode::Io, format!("{rel}: {err}"), ""))?;
    let original = match text_encoding::sniff(&bytes) {
        text_encoding::TextKind::Utf8 => String::from_utf8_lossy(&bytes).into_owned(),
        text_encoding::TextKind::Binary => {
            return Err(ToolResult::rejected(
                ErrorCode::Binary,
                format!("{rel} 是二进制文件，edit 只改文本"),
                "",
            ));
        }
        _ => {
            return Err(ToolResult::rejected(
                ErrorCode::UnsupportedEncoding,
                format!("{rel} 不是 UTF-8 编码，edit 只修改 UTF-8 文件"),
                "先用 shell 把文件转成 UTF-8",
            ));
        }
    };
    let before_hash = content_hash(&bytes);
    if ledger.is_stale(&rel, &before_hash) {
        return Err(stale(&rel));
    }
    Ok(Loaded {
        resolved,
        rel,
        bytes,
        before_hash,
        original,
    })
}

/// One replacement on the LF view: bytes `start..end` become `text`, which covered old
/// lines `old_first..=old_last` (`old_last = old_first - 1` for a pure insertion).
struct Span {
    start: usize,
    end: usize,
    text: String,
    old_first: usize,
    old_last: usize,
}

#[allow(clippy::too_many_arguments)]
fn build(
    ctx: &ToolContext<'_>,
    loaded: &Loaded,
    bom: &str,
    body: &str,
    lf: &str,
    spans: Vec<Span>,
    match_kind: MatchKind,
    options: ChangeOptions,
    unescaped: bool,
) -> Result<EditPlan, ToolResult> {
    let rel = loaded.rel.clone();
    let mut changes = Vec::with_capacity(spans.len());
    let mut delta: isize = 0;
    for span in &spans {
        let new_first = (span.old_first as isize + delta) as usize;
        delta += span.text.matches('\n').count() as isize
            - lf[span.start..span.end].matches('\n').count() as isize;
        let new_last = (span.old_last as isize + delta).max(new_first as isize - 1) as usize;
        changes.push(LineChange {
            old_first: span.old_first,
            old_last: span.old_last,
            new_first,
            new_last,
        });
    }
    // The new LF text (for the observation) and the new original bytes.
    let mut new_lf = String::with_capacity(lf.len());
    let mut new_body = String::with_capacity(body.len());
    let (mut lf_at, mut orig_at) = (0, 0);
    for Span {
        start, end, text, ..
    } in &spans
    {
        new_lf.push_str(&lf[lf_at..*start]);
        new_lf.push_str(text);
        lf_at = *end;
        let (o_start, o_end) = (
            lf_to_original(body.as_bytes(), *start),
            lf_to_original(body.as_bytes(), *end),
        );
        new_body.push_str(&body[orig_at..o_start]);
        match ending_at(body, o_start) {
            "\r\n" => new_body.push_str(&text.replace('\n', "\r\n")),
            _ => new_body.push_str(text),
        }
        orig_at = o_end;
    }
    new_lf.push_str(&lf[lf_at..]);
    new_body.push_str(&body[orig_at..]);
    let new_bytes = format!("{bom}{new_body}").into_bytes();
    if new_bytes == loaded.bytes {
        return Err(ToolResult::rejected(
            ErrorCode::InvalidArgs,
            "改动后的内容与原文件相同",
            "",
        ));
    }
    let new_total_lines = line_count(&new_lf);
    let line_delta = new_total_lines as isize - line_count(lf) as isize;
    let replacements = spans.len();
    let mut description = describe(match_kind, &changes, replacements);
    if unescaped {
        description.push_str("（search 和 replace 中多写的转义已按多余转义还原）");
    }
    let mut observation = format!("已修改 {rel}：{description}\n");
    observation.push_str(&snippets(&new_lf, &changes));
    let (observation, truncated) = cap(ctx, observation);
    let gitignored = crate::search::is_ignored(ctx.workspace.root(), loaded.resolved.abs());
    Ok(EditPlan {
        path: loaded.resolved.clone(),
        rel,
        before_hash: loaded.before_hash.clone(),
        after_hash: content_hash(&new_bytes),
        new_bytes,
        match_kind,
        replacements,
        changes,
        line_delta,
        new_total_lines,
        gitignored,
        observation,
        truncated,
        options,
        unescaped,
    })
}

/// Arguments of `replace_lines` / `insert_lines`: line numbers from the latest `read`
/// (or target region, or edit result) of the current file content.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct LineEditArgs {
    pub path: String,
    pub target: LineTarget,
    /// The new lines (no trailing newline needed); empty deletes for `Replace`.
    pub text: String,
    pub options: ChangeOptions,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LineTarget {
    /// Replace lines `start..=end`.
    Replace { start: usize, end: usize },
    /// Insert after line `after`.
    InsertAfter { after: usize },
}

impl Default for LineTarget {
    fn default() -> Self {
        Self::InsertAfter { after: 1 }
    }
}

/// Plans a line-number edit. Every addressed line must have been shown with its number
/// for the current content, so a stale or never-seen number is refused, not guessed.
pub fn plan_lines(
    ctx: &ToolContext<'_>,
    ledger: &ReadLedger,
    args: &LineEditArgs,
) -> Result<EditPlan, ToolResult> {
    let loaded = load(ctx, ledger, &args.path)?;
    let (bom, body) = loaded.split();
    let rel = loaded.rel.clone();
    let lf = to_lf(body);
    let total = line_count(&lf);
    let text = model_text_to_lf(&args.text);
    let (first, last, insert) = match args.target {
        LineTarget::Replace { start, end } => (start, end, false),
        LineTarget::InsertAfter { after } => (after, after, true),
    };
    if first == 0 || last < first || last > total {
        return Err(ToolResult::rejected(
            ErrorCode::InvalidArgs,
            format!("{rel} 共 {total} 行，第 {} 行不存在或范围无效", lines_label(first, last)),
            "用 read 重读，按读到的行号重试",
        ));
    }
    if insert && text.trim().is_empty() {
        return Err(ToolResult::rejected(ErrorCode::InvalidArgs, "text 不能为空", ""));
    }
    match ledger.check_lines(&rel, first, last, &loaded.before_hash) {
        EditCheck::Ok => {}
        EditCheck::StaleRead => return Err(stale(&rel)),
        EditCheck::NotRead => {
            return Err(ToolResult::rejected(
                ErrorCode::NotRead,
                format!(
                    "{rel} 第 {} 行的当前行号没有显示过（没读过，或文件改动后行号已变），未修改文件",
                    lines_label(first, last)
                ),
                format!(
                    "先 read（start={}），用读到的行号重试",
                    first.saturating_sub(5).max(1)
                ),
            ));
        }
    }
    // Byte offset of the start of each line, plus the end of the text.
    let mut offsets = vec![0];
    offsets.extend(lf.match_indices('\n').map(|(i, _)| i + 1));
    if offsets.last() != Some(&lf.len()) {
        offsets.push(lf.len());
    }
    let line_end = |n: usize| offsets[n.min(offsets.len() - 1)];
    let mut new_text = text.trim_end_matches('\n').to_owned();
    let mut removed: Vec<String> = Vec::new();
    let span = if insert {
        let at = line_end(first);
        if !lf[..at].ends_with('\n') {
            new_text.insert(0, '\n');
        } else {
            new_text.push('\n');
        }
        Span {
            start: at,
            end: at,
            text: new_text,
            old_first: first + 1,
            old_last: first,
        }
    } else {
        let (start, end) = (offsets[first - 1], line_end(last));
        if !new_text.is_empty() && lf[start..end].ends_with('\n') {
            new_text.push('\n');
        }
        // A line counts as removed only when its leading key (a field name, `fn f`,
        // `let x` …) starts no line of the new text: changed lines are not reported.
        let key = |l: &str| -> String {
            let end = l.find([':', '(', '=', '{', '<', ';', ',']).unwrap_or(l.len());
            l[..end].trim().to_owned()
        };
        let kept: Vec<String> = new_text.lines().map(|l| l.trim().to_owned()).collect();
        removed = lf[start..end]
            .lines()
            .map(str::trim)
            .filter(|l| {
                let k = key(l);
                k.chars().any(char::is_alphanumeric)
                    && !kept.iter().any(|n| {
                        n.strip_prefix(k.as_str())
                            .is_some_and(|rest| !rest.starts_with(|c: char| c.is_alphanumeric() || c == '_'))
                    })
            })
            .map(str::to_owned)
            .collect();
        Span {
            start,
            end,
            text: new_text,
            old_first: first,
            old_last: last,
        }
    };
    let mut plan = build(ctx, &loaded, bom, body, &lf, vec![span], MatchKind::Lines, args.options.clone(), false)?;
    if !removed.is_empty() {
        // Deleting lines by accident (a field inside the range) is easy to miss.
        let shown: Vec<String> = removed.iter().take(5).map(|l| format!("  - {l}")).collect();
        let more = if removed.len() > 5 { format!("\n  …另有 {} 行", removed.len() - 5) } else { String::new() };
        plan.observation.push_str(&format!(
            "\n注意：以下原有的行已不在新内容中（已删除）：\n{}{more}\n如果不是有意删除，请把它们加回来。",
            shown.join("\n")
        ));
    }
    Ok(plan)
}

/// `text` with `\"` → `"`, `\\` → `\` and a literal `\n` → newline, in one left-to-right
/// pass; `None` when there is nothing to undo.
fn unescape(text: &str) -> Option<String> {
    let mut out = String::with_capacity(text.len());
    let mut chars = text.chars().peekable();
    let mut changed = false;
    while let Some(c) = chars.next() {
        if c == '\\'
            && let Some(&next) = chars.peek()
            && matches!(next, '"' | '\\' | 'n')
        {
            chars.next();
            out.push(if next == 'n' { '\n' } else { next });
            changed = true;
        } else {
            out.push(c);
        }
    }
    changed.then_some(out)
}

/// Whether `text` holds one of the sequences [`unescape`] undoes.
fn has_escapes(text: &str) -> bool {
    text.contains("\\\"") || text.contains("\\\\") || text.contains("\\n")
}

/// Level 3 (0005 §5): `search` with one escaping layer too many (written as JSON twice).
/// Applies only to a unique match whose file text holds no such escape itself; the same
/// unescaping is applied to `replace`.
fn unescaped_match(lf: &str, search: &str, replace: &str) -> Option<(Matched, String)> {
    let search = unescape(search)?;
    if search.trim().is_empty() {
        return None;
    }
    let replace = unescape(replace).unwrap_or_else(|| replace.to_owned());
    let matched = matching::find(lf, &search, &replace, false).ok()?;
    let (start, end) = match &matched {
        Matched::Exact { spans } if spans.len() == 1 => spans[0],
        Matched::Fuzzy { start, end, .. } => (*start, *end),
        Matched::Exact { .. } => return None,
    };
    (!has_escapes(&lf[start..end])).then_some((matched, replace))
}

pub(crate) fn cap(ctx: &ToolContext<'_>, text: String) -> (String, bool) {
    let cut = cl_budget::truncate_shell(&text, ctx.limits.tool_limit, ctx.cost);
    (cut.text.trim_end().to_owned(), cut.truncated)
}

fn stale(rel: &str) -> ToolResult {
    ToolResult::rejected(
        ErrorCode::StaleRead,
        format!("{rel} 在读取之后已被修改（shell 或外部改动），已读内容已过期"),
        "文件已变化，请先用 read 重读要改的位置",
    )
}

fn lines_label(first: usize, last: usize) -> String {
    if last > first {
        format!("{first}-{last}")
    } else {
        first.to_string()
    }
}

/// A candidate's similarity in whole percent, rounded down; 100 only for identical
/// text, so a near miss never reads as a full match (0005 §5).
fn percent(score: f64, window: &[&str], search: &str) -> u32 {
    let identical = window.iter().copied().eq(search.lines());
    if identical {
        100
    } else {
        ((score * 100.0).floor() as u32).min(99)
    }
}

/// The first line where `search` and the candidate window differ: (offset in the
/// window, the search line, the file line). Lines differing beyond whitespace come
/// first, so an indentation difference does not hide the real one.
fn first_diff<'a>(window: &[&'a str], search: &'a str) -> Option<(usize, &'a str, &'a str)> {
    let pairs: Vec<(usize, &str, &str)> = search
        .lines()
        .zip(window.iter().copied())
        .enumerate()
        .map(|(k, (ours, theirs))| (k, ours, theirs))
        .collect();
    let squash = |s: &str| s.split_whitespace().collect::<Vec<_>>().join(" ");
    pairs
        .iter()
        .find(|(_, a, b)| squash(a) != squash(b))
        .or_else(|| pairs.iter().find(|(_, a, b)| a != b))
        .copied()
}

fn describe(kind: MatchKind, changes: &[LineChange], replacements: usize) -> String {
    let ranges: Vec<String> = changes
        .iter()
        .take(10)
        .map(|c| lines_label(c.new_first, c.new_last.max(c.new_first)))
        .collect();
    let mut where_ = ranges.join("、");
    if changes.len() > 10 {
        where_.push('…');
    }
    match kind {
        MatchKind::Exact if replacements > 1 => {
            format!("精确匹配并替换了 {replacements} 处（改后第 {where_} 行）")
        }
        MatchKind::Exact => format!("在第 {where_} 行精确匹配"),
        MatchKind::WhitespaceInsensitive { reindented: true } => {
            format!("在第 {where_} 行忽略空白差异匹配，已按文件缩进调整")
        }
        MatchKind::WhitespaceInsensitive { reindented: false } => {
            format!("在第 {where_} 行忽略空白差异匹配")
        }
        MatchKind::Lines => format!("改后第 {where_} 行"),
    }
}

/// Up to [`SNIPPETS`] changed regions of `new_lf`, each with two lines of context,
/// numbered like `read` output.
fn snippets(new_lf: &str, changes: &[LineChange]) -> String {
    let lines: Vec<&str> = new_lf.lines().collect();
    let mut out = String::new();
    for (index, change) in changes.iter().take(SNIPPETS).enumerate() {
        let first = change.new_first.saturating_sub(SNIPPET_CONTEXT).max(1);
        let last = (change.new_last.max(change.new_first) + SNIPPET_CONTEXT).min(lines.len());
        if index > 0 {
            out.push_str("---\n");
        }
        for number in first..=last {
            out.push_str(&format!(
                "{number}: {}\n",
                cl_infra::text::clip_counted(lines[number - 1], crate::read::LINE_CHARS)
            ));
        }
    }
    if changes.len() > SNIPPETS {
        out.push_str(&format!(
            "…另有 {} 处改动未显示\n",
            changes.len() - SNIPPETS
        ));
    }
    out
}

fn match_error(rel: &str, lf: &str, search: &str, err: MatchError) -> ToolResult {
    match err {
        MatchError::Ambiguous { ranges, fuzzy } => {
            let listed: Vec<String> = ranges
                .iter()
                .take(20)
                .map(|&(a, b)| lines_label(a, b))
                .collect();
            let more = if ranges.len() > 20 { "…" } else { "" };
            let detail = format!(
                "search 在 {rel} 中{}匹配了 {} 处：第 {}{more} 行",
                if fuzzy { "忽略空白差异后" } else { "" },
                ranges.len(),
                listed.join("、")
            );
            let hint = if fuzzy {
                "扩大 search 的范围，使它唯一".to_owned()
            } else {
                "扩大 search 的范围，使它唯一，或者设 all = true".to_owned()
            };
            ToolResult::rejected(ErrorCode::AmbiguousMatch, detail, hint)
        }
        MatchError::Unsafe { first, last } => ToolResult::rejected(
            ErrorCode::UnsafeIndent,
            format!(
                "search 只在忽略空白差异后匹配到第 {first}-{last} 行，但那里的缩进（tab 与空格混用或层级不一致）无法安全对应，未修改文件"
            ),
            format!("重读第 {first}-{last} 行，用原文重试"),
        ),
        MatchError::NoMatch { candidates } => {
            let mut detail = format!("search 在 {rel} 中没有匹配，这次修改没有生效，文件保持原样");
            if candidates.is_empty() {
                detail.push_str("，也没有相近的位置");
            } else {
                detail.push_str("，最接近的位置：");
                let lines: Vec<&str> = lf.lines().collect();
                for (index, candidate) in candidates.iter().enumerate() {
                    let window = &lines[candidate.first - 1..candidate.last];
                    detail.push_str(&format!(
                        "\n第 {} 行（相似度 {}%）：",
                        lines_label(candidate.first, candidate.last),
                        percent(candidate.score, window, search)
                    ));
                    let mut shown = 0;
                    for number in candidate.first..=candidate.last {
                        let line = cl_infra::text::clip_counted(lines[number - 1], 200);
                        detail.push_str(&format!("\n{number}: {line}"));
                        shown += line.len();
                        if shown > 800 && number < candidate.last {
                            detail.push_str("\n…");
                            break;
                        }
                    }
                    if index == 0
                        && let Some((k, ours, theirs)) = first_diff(window, search)
                    {
                        let (a, b) = (ours.trim_start(), theirs.trim_start());
                        let col = a.chars().zip(b.chars()).take_while(|(x, y)| x == y).count() + 1;
                        let at = if a == b {
                            "只有缩进不同".to_owned()
                        } else {
                            format!("去掉缩进后第 {col} 个字符起")
                        };
                        detail.push_str(&format!(
                            "\n第一处不同：第 {} 行（{at}）\n  search 中：{}\n  文件原文：{}",
                            candidate.first + k,
                            cl_infra::text::clip_counted(ours, 200),
                            cl_infra::text::clip_counted(theirs, 200),
                        ));
                    }
                }
            }
            let hint = if candidates.is_empty() {
                "search 必须是文件里现有的原文，不能凭记忆写。先用 search/read 找到并读出要改的位置，再按读到的行号用 replace_lines 或 insert_lines 修改"
            } else {
                "read 上面的候选位置后，按读到的行号改用 replace_lines 或 insert_lines；或只复制一小段唯一原文作为 search 重试，不要重写整段"
            };
            ToolResult::rejected(ErrorCode::NoMatch, detail, hint)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        read::{ReadArgs, read},
        testutil::Fixture,
    };

    fn args(path: &str, search: &str, replace: &str) -> EditArgs {
        EditArgs {
            path: path.into(),
            search: search.into(),
            replace: replace.into(),
            ..Default::default()
        }
    }

    fn read_all(fx: &Fixture, ledger: &mut ReadLedger, path: &str) {
        let result = read(
            &fx.ctx(),
            ledger,
            &ReadArgs {
                path: path.into(),
                ..Default::default()
            },
        );
        assert!(!result.is_error(), "{}", result.observation);
    }

    /// Plans, writes and refreshes the ledger as the stage machine would.
    fn apply(
        fx: &Fixture,
        ledger: &mut ReadLedger,
        args: &EditArgs,
    ) -> Result<EditPlan, ToolResult> {
        let plan = plan_edit(&fx.ctx(), ledger, args)?;
        std::fs::write(plan.path.abs(), &plan.new_bytes).unwrap();
        on_applied(ledger, &plan, &content_hash(&plan.new_bytes));
        Ok(plan)
    }

    #[test]
    fn exact_match_plans_without_writing() {
        let fx = Fixture::new();
        fx.write("a.rs", "fn a() {}\nfn b() {}\nfn c() {}\n");
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "a.rs");
        let plan = plan_edit(
            &fx.ctx(),
            &ledger,
            &args("a.rs", "fn b() {}", "fn b() {\n    1\n}"),
        )
        .unwrap();
        assert_eq!(
            fx.read("a.rs"),
            b"fn a() {}\nfn b() {}\nfn c() {}\n",
            "plan must not write"
        );
        assert_eq!(
            plan.new_bytes,
            b"fn a() {}\nfn b() {\n    1\n}\nfn c() {}\n"
        );
        assert_eq!(plan.match_kind, MatchKind::Exact);
        assert_eq!(plan.line_delta, 2);
        assert_eq!(
            plan.changes,
            [LineChange {
                old_first: 2,
                old_last: 2,
                new_first: 2,
                new_last: 4
            }]
        );
        assert_eq!(plan.after_hash, content_hash(&plan.new_bytes));
        assert_eq!(
            plan.observation,
            "已修改 a.rs：在第 2-4 行精确匹配\n1: fn a() {}\n2: fn b() {\n3:     1\n4: }\n5: fn c() {}"
        );
        let result = plan.applied_result();
        assert!(result.executed && result.workspace_mutated && !result.truncated);
        assert_eq!(result.error_code, None);
    }

    #[test]
    fn whitespace_insensitive_match_reindents() {
        let fx = Fixture::new();
        fx.write("m.go", "func main() {\n\tif x {\n\t\tdo()\n\t}\n}\n");
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "m.go");
        let plan = plan_edit(
            &fx.ctx(),
            &ledger,
            &args(
                "m.go",
                "if x {\n    do()\n}",
                "if y {\n    do()\n    more()\n}",
            ),
        )
        .unwrap();
        assert_eq!(
            String::from_utf8(plan.new_bytes.clone()).unwrap(),
            "func main() {\n\tif y {\n\t\tdo()\n\t\tmore()\n\t}\n}\n"
        );
        assert_eq!(
            plan.match_kind,
            MatchKind::WhitespaceInsensitive { reindented: true }
        );
        assert!(
            plan.observation
                .contains("在第 2-5 行忽略空白差异匹配，已按文件缩进调整"),
            "{}",
            plan.observation
        );

        // Mixed tabs and spaces in the matched block: refused.
        fx.write("x.go", "\tif x {\n    do()\n\t}\n");
        read_all(&fx, &mut ledger, "x.go");
        let err = plan_edit(
            &fx.ctx(),
            &ledger,
            &args("x.go", "if x {\ndo()\n}", "if y {\n  a()\n}"),
        )
        .unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::UnsafeIndent));
        assert!(!err.executed && !err.workspace_mutated);
    }

    #[test]
    fn ambiguous_lists_locations_unless_all() {
        let fx = Fixture::new();
        fx.write("a.txt", "x = 1\ny\nx = 1\n");
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "a.txt");
        let err = plan_edit(&fx.ctx(), &ledger, &args("a.txt", "x = 1", "x = 2")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::AmbiguousMatch));
        assert!(
            err.observation.contains("匹配了 2 处：第 1、3 行"),
            "{}",
            err.observation
        );
        assert!(err.next_hint.as_deref().unwrap().contains("all = true"));
        let mut all = args("a.txt", "x = 1", "x = 2");
        all.all = true;
        let plan = plan_edit(&fx.ctx(), &ledger, &all).unwrap();
        assert_eq!(plan.new_bytes, b"x = 2\ny\nx = 2\n");
        assert_eq!(plan.replacements, 2);
        assert!(plan.observation.contains("替换了 2 处"));
    }

    #[test]
    fn no_match_gives_candidates_with_original_text() {
        let fx = Fixture::new();
        fx.write("a.rs", "fn alpha(one: u32, two: u32) {}\nfn beta() {}\n");
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "a.rs");
        let err = plan_edit(
            &fx.ctx(),
            &ledger,
            &args("a.rs", "fn alpha(one: u32, three: u32) {}", "x"),
        )
        .unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NoMatch));
        assert!(
            err.observation
                .contains("第 1 行（相似度 71%）：\n1: fn alpha(one: u32, two: u32) {}"),
            "{}",
            err.observation
        );
        let hint = err.next_hint.as_deref().unwrap();
        assert!(hint.contains("read 上面的候选位置") && hint.contains("replace_lines"));
        assert!(err.observation.contains("这次修改没有生效"));
    }

    #[test]
    fn no_match_floors_similarity_and_shows_the_first_differing_line() {
        let fx = Fixture::new();
        // D4: an escaped quote inside a Rust raw string, in a long search, read as 100%.
        let mut file = String::new();
        for i in 1..=59 {
            file.push_str(&format!("    let v{i} = compute(a, b, c, d, e, f, g, h, i{i});\r\n"));
        }
        // A legitimate escape in the window keeps level 3 (unescaping) from applying.
        file.push_str("    let t = \"a\\\"b\";\r\n");
        file.push_str("    let s = r#\"say \"hi\" now\"#;\r\n");
        fx.write("r.rs", &file);
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "r.rs");
        let search = file.replace("\r\n", "\n").replace("\"hi\"", "\\\"hi\\\"");
        let err = plan_edit(&fx.ctx(), &ledger, &args("r.rs", &search, "x")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NoMatch));
        let obs = &err.observation;
        assert!(obs.contains("第 1-61 行（相似度 99%）"), "{obs}");
        assert!(!obs.contains("100%"), "{obs}");
        assert!(
            obs.contains(
                "第一处不同：第 61 行（去掉缩进后第 16 个字符起）\n  search 中：    let s = r#\"say \\\"hi\\\" now\"#;\n  文件原文：    let s = r#\"say \"hi\" now\"#;"
            ),
            "{obs}"
        );
        assert!(!obs.contains('\r'), "{obs:?}");
    }

    /// Test module of `classify.rs` around the raw string the model escaped in D4
    /// (30B@32k classify-rewrite-tests, action 12).
    const CLASSIFY_TAIL: &str = "        assert_eq!(posix(\"curl -o x https://example.com\"), Category::Unknown);\r\n        assert_eq!(\r\n            posix(r#\"certutil -hashfile \"model.gguf\" SHA256\"#),\r\n            Category::Safe\r\n        );\r\n        assert_eq!(posix(\"python -m pytest -q\"), Category::Build);\r\n    }\r\n";

    #[test]
    fn escaped_quotes_in_a_raw_string_match_after_unescaping() {
        let fx = Fixture::new();
        fx.write("c.rs", CLASSIFY_TAIL);
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "c.rs");
        let search = "        assert_eq!(\n            posix(r#\"certutil -hashfile \\\"model.gguf\\\" SHA256\"#),\n            Category::Safe\n        );";
        let replace = "        assert_eq!(\n            posix(r#\"certutil -hashfile \\\"model.gguf\\\" MD5\"#),\n            Category::Safe\n        );\n        assert_eq!(posix(\"a\\\\b\"), Category::Unknown);";
        let plan = plan_edit(&fx.ctx(), &ledger, &args("c.rs", search, replace)).unwrap();
        assert!(plan.unescaped);
        assert_eq!(plan.match_kind, MatchKind::Exact);
        assert_eq!(
            String::from_utf8(plan.new_bytes.clone()).unwrap(),
            CLASSIFY_TAIL.replace(
                "SHA256\"#),\r\n            Category::Safe\r\n        );\r\n",
                "MD5\"#),\r\n            Category::Safe\r\n        );\r\n        assert_eq!(posix(\"a\\b\"), Category::Unknown);\r\n"
            ),
            "CRLF kept and replace unescaped the same way"
        );
        assert!(plan.observation.contains("已按多余转义还原"), "{}", plan.observation);
    }

    #[test]
    fn unescaping_is_not_applied_where_the_file_has_escapes_or_twice() {
        let fx = Fixture::new();
        // The same D4 search also carried normal strings with real `\"` escapes: after
        // unescaping, those no longer match, so the edit is a plain no_match.
        let file = format!(
            "        let cases = [\r\n            \"grep -rn \\\"Time\\\" a.cs | head -20\",\r\n        ];\r\n{CLASSIFY_TAIL}"
        );
        fx.write("c.rs", &file);
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "c.rs");
        let search = "            \"grep -rn \\\"Time\\\" a.cs | head -20\",\n        ];\n        assert_eq!(posix(\"curl -o x https://example.com\"), Category::Unknown);\n        assert_eq!(\n            posix(r#\"certutil -hashfile \\\"model.gguf\\\" SHA256\"#),";
        let err = plan_edit(&fx.ctx(), &ledger, &args("c.rs", search, "x")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NoMatch));

        // A file whose matched text has escapes of its own is never unescaped further.
        fx.write("q.rs", "let a = r#\"say \"hi\"\"#;\nlet b = \"say \\\"hi\\\"\";\n");
        read_all(&fx, &mut ledger, "q.rs");
        let err = plan_edit(
            &fx.ctx(),
            &ledger,
            &args("q.rs", "let b = \"say \\\\\"hi\\\\\"\";", "let b = 1;"),
        )
        .unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NoMatch), "{}", err.observation);
        // An exact match with real escapes keeps them in replace.
        let plan = plan_edit(
            &fx.ctx(),
            &ledger,
            &args("q.rs", "let b = \"say \\\"hi\\\"\";", "let b = \"say \\\"bye\\\"\";"),
        )
        .unwrap();
        assert!(!plan.unescaped);
        assert_eq!(
            plan.new_bytes,
            b"let a = r#\"say \"hi\"\"#;\nlet b = \"say \\\"bye\\\"\";\n"
        );

        // Ambiguous after unescaping: not applied.
        fx.write("d.rs", "let a = r#\"x \"y\" z\"#;\nlet b = r#\"x \"y\" z\"#;\n");
        read_all(&fx, &mut ledger, "d.rs");
        let err = plan_edit(
            &fx.ctx(),
            &ledger,
            &args("d.rs", "r#\"x \\\"y\\\" z\"#", "r#\"w\"#"),
        )
        .unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NoMatch), "{}", err.observation);
        assert_eq!(fx.read("d.rs"), b"let a = r#\"x \"y\" z\"#;\nlet b = r#\"x \"y\" z\"#;\n");
    }

    fn lines(path: &str, target: LineTarget, text: &str) -> LineEditArgs {
        LineEditArgs {
            path: path.into(),
            target,
            text: text.into(),
            ..Default::default()
        }
    }

    fn apply_lines(
        fx: &Fixture,
        ledger: &mut ReadLedger,
        args: &LineEditArgs,
    ) -> Result<EditPlan, ToolResult> {
        let plan = plan_lines(&fx.ctx(), ledger, args)?;
        std::fs::write(plan.path.abs(), &plan.new_bytes).unwrap();
        on_applied(ledger, &plan, &content_hash(&plan.new_bytes));
        Ok(plan)
    }

    #[test]
    fn line_edits_insert_replace_and_delete_keep_crlf() {
        use LineTarget::{InsertAfter, Replace};
        let fx = Fixture::new();
        fx.write("s.rs", "struct S {\r\n    a: u32,\r\n}\r\nfn f() {}\r\n");
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "s.rs");
        apply_lines(&fx, &mut ledger, &lines("s.rs", InsertAfter { after: 2 }, "    b: u32,"))
            .unwrap();
        assert_eq!(
            fx.read("s.rs"),
            b"struct S {\r\n    a: u32,\r\n    b: u32,\r\n}\r\nfn f() {}\r\n"
        );
        // The result showed lines 1-5 with their new numbers.
        let plan = apply_lines(
            &fx,
            &mut ledger,
            &lines("s.rs", Replace { start: 5, end: 5 }, "fn f() -> u32 {\n    1\n}\n"),
        )
        .unwrap();
        assert_eq!(plan.match_kind, MatchKind::Lines);
        let deleted = apply_lines(&fx, &mut ledger, &lines("s.rs", Replace { start: 3, end: 3 }, ""))
            .unwrap();
        assert!(deleted.observation.contains("  - b: u32,"), "{}", deleted.observation);
        assert!(!plan.observation.contains("已删除"), "a changed signature is not a deletion: {}", plan.observation);
        assert_eq!(
            fx.read("s.rs"),
            b"struct S {\r\n    a: u32,\r\n}\r\nfn f() -> u32 {\r\n    1\r\n}\r\n"
        );
    }

    #[test]
    fn line_edits_need_numbers_shown_for_the_current_content() {
        use LineTarget::Replace;
        let fx = Fixture::new();
        let body: String = (1..=60).map(|i| format!("line{i}\n")).collect();
        fx.write("n.txt", &body);
        let mut ledger = ReadLedger::new();
        let unseen = plan_lines(&fx.ctx(), &ledger, &lines("n.txt", Replace { start: 10, end: 10 }, "x"))
            .unwrap_err();
        assert_eq!(unseen.error_code, Some(ErrorCode::NotRead));
        let shown = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "n.txt".into(),
                start: Some(1),
                lines: Some(40),
            },
        );
        assert!(!shown.is_error());
        let partly = plan_lines(&fx.ctx(), &ledger, &lines("n.txt", Replace { start: 39, end: 41 }, "x"))
            .unwrap_err();
        assert_eq!(partly.error_code, Some(ErrorCode::NotRead), "every addressed line must have been shown");
        apply_lines(&fx, &mut ledger, &lines("n.txt", Replace { start: 30, end: 30 }, "a\nb")).unwrap();
        // Lines above the edit keep their numbers; the ones below it moved, so the numbers
        // read before the edit are not trusted there (the shown result is).
        assert!(plan_lines(&fx.ctx(), &ledger, &lines("n.txt", Replace { start: 10, end: 10 }, "x")).is_ok());
        let stale = plan_lines(&fx.ctx(), &ledger, &lines("n.txt", Replace { start: 36, end: 36 }, "x"))
            .unwrap_err();
        assert_eq!(stale.error_code, Some(ErrorCode::NotRead), "{}", stale.observation);
        apply_lines(&fx, &mut ledger, &lines("n.txt", Replace { start: 33, end: 33 }, "c")).unwrap();
        let text = String::from_utf8(fx.read("n.txt")).unwrap();
        assert!(text.contains("line29\na\nb\nline31\nc\nline33\n"), "{text}");
        let out = plan_lines(&fx.ctx(), &ledger, &lines("n.txt", Replace { start: 99, end: 99 }, "x"))
            .unwrap_err();
        assert_eq!(out.error_code, Some(ErrorCode::InvalidArgs));
        // A search edit of a region read before is still allowed.
        assert!(plan_edit(&fx.ctx(), &ledger, &args("n.txt", "line10\n", "ten\n")).is_ok());
    }

    #[test]
    fn first_difference_prefers_text_over_indentation() {
        let window = ["  fn a() {", "      x();", "  }"];
        let search = "fn a() {\n    y();\n}";
        assert_eq!(first_diff(&window, search), Some((1, "    y();", "      x();")));
        assert_eq!(percent(1.0, &window, search), 99);
        assert_eq!(percent(1.0, &window, "  fn a() {\n      x();\n  }"), 100);
        assert_eq!(percent(0.716, &window, search), 71);
    }

    #[test]
    fn stray_carriage_returns_in_new_text_do_not_reach_a_crlf_file() {
        use LineTarget::InsertAfter;
        // The model ended lines with `\r\r\n` and once with a lone `\r`: the CRLF file
        // must get plain CRLF lines, never an isolated CR (demo card L-14).
        let fx = Fixture::new();
        fx.write("w.cs", "class A\r\n{\r\n    int x;\r\n}\r\n");
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "w.cs");
        let plan = plan_edit(
            &fx.ctx(),
            &ledger,
            &args(
                "w.cs",
                "    int x;\n",
                "    int x;\r\r\n    int y;\r    int z;\n",
            ),
        )
        .unwrap();
        assert_eq!(
            String::from_utf8(plan.new_bytes.clone()).unwrap(),
            "class A\r\n{\r\n    int x;\r\n    int y;\r\n    int z;\r\n}\r\n"
        );
        std::fs::write(plan.path.abs(), &plan.new_bytes).unwrap();
        read_all(&fx, &mut ledger, "w.cs");
        apply_lines(
            &fx,
            &mut ledger,
            &lines(
                "w.cs",
                InsertAfter { after: 5 },
                "    int w;\r\r\n    int v;",
            ),
        )
        .unwrap();
        assert_eq!(
            fx.read("w.cs"),
            b"class A\r\n{\r\n    int x;\r\n    int y;\r\n    int z;\r\n    int w;\r\n    int v;\r\n}\r\n"
        );
    }

    #[test]
    fn crlf_and_bom_are_preserved() {
        let fx = Fixture::new();
        fx.write("w.cs", "\u{feff}class A\r\n{\r\n    int x;\r\n}\r\n");
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "w.cs");
        let plan = plan_edit(
            &fx.ctx(),
            &ledger,
            &args("w.cs", "{\n    int x;\n", "{\n    int x;\n    int y;\n"),
        )
        .unwrap();
        assert_eq!(
            String::from_utf8(plan.new_bytes).unwrap(),
            "\u{feff}class A\r\n{\r\n    int x;\r\n    int y;\r\n}\r\n"
        );
        // Whitespace-insensitive on CRLF too; mixed endings elsewhere stay untouched.
        fx.write("m.txt", "a  =  1\r\nb = 2\nc = 3\r\n");
        read_all(&fx, &mut ledger, "m.txt");
        let plan = plan_edit(&fx.ctx(), &ledger, &args("m.txt", "a = 1", "a = 3")).unwrap();
        assert_eq!(plan.new_bytes, b"a = 3\r\nb = 2\nc = 3\r\n");
    }

    #[test]
    fn non_utf8_and_git_and_missing_are_rejected() {
        let fx = Fixture::new();
        fx.write("g.txt", b"caf\xe9\n");
        let mut ledger = ReadLedger::new();
        let err = plan_edit(&fx.ctx(), &ledger, &args("g.txt", "caf", "x")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::UnsupportedEncoding));
        fx.write(".git/config", "[core]\n");
        read_all(&fx, &mut ledger, ".git/config");
        let err = plan_edit(&fx.ctx(), &ledger, &args(".git/config", "[core]", "x")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::GitInternal));
        let err = plan_edit(&fx.ctx(), &ledger, &args("none.rs", "a", "b")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NotFound));
    }

    #[test]
    fn read_before_edit_and_stale_read() {
        let fx = Fixture::new();
        let text: String = (1..=200).map(|i| format!("line {i}\n")).collect();
        fx.write("a.txt", &text);
        let mut ledger = ReadLedger::new();
        let err = plan_edit(&fx.ctx(), &ledger, &args("a.txt", "line 150\n", "x\n")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NotRead));
        // Lines 1-100 read; 150 still not.
        read_all(&fx, &mut ledger, "a.txt");
        let err = plan_edit(&fx.ctx(), &ledger, &args("a.txt", "line 150\n", "x\n")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NotRead));
        assert!(err.observation.contains("第 150 行在本步骤内没有读过"));
        assert!(plan_edit(&fx.ctx(), &ledger, &args("a.txt", "line 50\n", "x\n")).is_ok());
        // Changed outside the agent after the read.
        fx.write("a.txt", text.replace("line 199", "line 199!"));
        let err = plan_edit(&fx.ctx(), &ledger, &args("a.txt", "line 50\n", "x\n")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::StaleRead));
        assert_eq!(
            err.next_hint.as_deref(),
            Some("文件已变化，请先用 read 重读要改的位置")
        );
        // Shell invalidation drops the record: not read any more.
        ledger.invalidate(&["a.txt"]);
        let err = plan_edit(&fx.ctx(), &ledger, &args("a.txt", "line 50\n", "x\n")).unwrap_err();
        assert_eq!(err.error_code, Some(ErrorCode::NotRead));
    }

    #[test]
    fn consecutive_edits_need_no_reread_and_regions_shift() {
        let fx = Fixture::new();
        let text: String = (1..=300).map(|i| format!("line {i}\n")).collect();
        fx.write("a.txt", &text);
        let mut ledger = ReadLedger::new();
        read_all(&fx, &mut ledger, "a.txt"); // 1-100
        let result = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "a.txt".into(),
                start: Some(250),
                lines: Some(10),
            },
        );
        assert!(!result.is_error());
        // Insert 3 lines at line 10.
        apply(
            &fx,
            &mut ledger,
            &args("a.txt", "line 10\n", "line 10\nn1\nn2\nn3\n"),
        )
        .unwrap();
        // Same file again, inside the post-edit window: no read needed.
        apply(&fx, &mut ledger, &args("a.txt", "line 12\n", "line 12!\n")).unwrap();
        // The region read at 250-259 moved to 253-262.
        assert!(
            ledger.regions("a.txt").contains(&(253, 262)),
            "{:?}",
            ledger.regions("a.txt")
        );
        let plan = apply(
            &fx,
            &mut ledger,
            &args("a.txt", "line 255\n", "line 255!\n"),
        )
        .unwrap();
        assert_eq!(plan.changes[0].new_first, 258);
        let content = String::from_utf8(fx.read("a.txt")).unwrap();
        assert!(content.contains("line 10\nn1\nn2\nn3\nline 11\nline 12!\n"));
        assert!(content.contains("line 255!\n"));
    }
}
