// Copied from cove src/tools/search.rs @ c1af460. Removed: `glob` (the `files_only`
// mode replaces it), context lines, `include_ignored`, the overlay `Shadow` layers, the
// protected-directory filters, the time budget and cove's English result rendering
// (`grep_result`, `nothing`, `joined`). Changed: results are collected as
// `cl_budget::SearchHit`s and rendered by `cl_budget::format_search` (0005 §3); ripgrep
// runs with `--null` and the allowlisted environment (0008 §6).

//! `search` (0005 §3): ripgrep when installed, else a built-in walk; both honor
//! `.gitignore`. Output is grouped by file, at most 5 lines per file; too many matches
//! give only per-file counts and a hint to narrow the query.

use std::{
    path::{Path, PathBuf},
    process::Stdio,
    sync::OnceLock,
};

use cl_budget::{SearchHit, SearchLimits, format_search};
use tokio_util::sync::CancellationToken;

use crate::{
    ToolContext,
    result::{ErrorCode, ToolResult, not_found, path_error},
};

/// Matches shown per file (0005 §3).
pub const PER_FILE: usize = 5;
/// Matches collected at most; beyond this the counts are lower bounds.
const COLLECT_LIMIT: usize = 5_000;
/// Entries one walk visits before it stops.
const SCAN_LIMIT: usize = 50_000;
const FILE_LIMIT: u64 = 8 * 1024 * 1024;
/// Characters of a matching line shown.
const LINE_CHARS: usize = 200;

/// Arguments of `search`.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct SearchArgs {
    /// Regular expression (Rust `regex` syntax, which ripgrep shares).
    pub pattern: String,
    /// File or directory to search (workspace-relative); default the whole workspace.
    pub path: Option<String>,
    /// Glob on file paths: without `/` it matches the file name, with one the path
    /// relative to `path`.
    pub glob: Option<String>,
    /// List matching files only.
    pub files_only: bool,
}

/// Which implementation runs the search.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SearchEngine {
    /// ripgrep when found on `PATH`, else built in.
    Auto,
    Ripgrep,
    Builtin,
}

/// `ripgrep` on PATH, looked up once.
pub fn ripgrep() -> Option<&'static Path> {
    static RG: OnceLock<Option<PathBuf>> = OnceLock::new();
    RG.get_or_init(|| which::which("rg").ok()).as_deref()
}

/// [`search_with`] using [`SearchEngine::Auto`].
pub async fn search(
    ctx: &ToolContext<'_>,
    args: &SearchArgs,
    cancel: &CancellationToken,
) -> ToolResult {
    search_with(ctx, args, SearchEngine::Auto, cancel).await
}

/// Runs `search` with the chosen engine and renders the grouped result.
pub async fn search_with(
    ctx: &ToolContext<'_>,
    args: &SearchArgs,
    engine: SearchEngine,
    cancel: &CancellationToken,
) -> ToolResult {
    if args.pattern.is_empty() {
        return ToolResult::rejected(ErrorCode::InvalidArgs, "pattern 不能为空", "");
    }
    let regex = match regex::RegexBuilder::new(&args.pattern)
        .size_limit(1024 * 1024)
        .build()
    {
        Ok(regex) => regex,
        Err(err) => {
            return ToolResult::rejected(
                ErrorCode::InvalidArgs,
                format!(
                    "pattern 不是合法的正则表达式：{}",
                    cl_infra::text::short(&err.to_string(), 300)
                ),
                "特殊字符（如 ( [ . *）要用 \\ 转义",
            );
        }
    };
    let glob = match args
        .glob
        .as_deref()
        .map(str::trim)
        .filter(|g| !g.is_empty())
    {
        Some(glob) => match PathPattern::new(glob) {
            Ok(pattern) => Some((glob.to_owned(), pattern)),
            Err(detail) => return ToolResult::rejected(ErrorCode::InvalidArgs, detail, ""),
        },
        None => None,
    };
    let root = ctx.workspace.root();
    let base = match args
        .path
        .as_deref()
        .map(str::trim)
        .filter(|p| !p.is_empty() && *p != ".")
    {
        Some(path) => match ctx.workspace.resolve(path) {
            Ok(resolved) if resolved.exists() => resolved,
            Ok(_) => return not_found(path),
            Err(err) => return path_error(err, path),
        },
        None => match ctx.workspace.resolve(".") {
            Ok(resolved) => resolved,
            Err(err) => return path_error(err, "."),
        },
    };
    let rg = match engine {
        SearchEngine::Builtin => None,
        SearchEngine::Auto => ripgrep(),
        SearchEngine::Ripgrep => match ripgrep() {
            Some(rg) => Some(rg),
            None => return ToolResult::failed(ErrorCode::NotFound, "没有找到 ripgrep（rg）", ""),
        },
    };
    let target = if base.rel().is_empty() {
        ".".to_owned()
    } else {
        base.rel().to_owned()
    };
    let collect = |files_only: bool| {
        let (target, glob) = (&target, &glob);
        let (regex, base) = (&regex, &base);
        async move {
            match rg {
                Some(rg) => {
                    ripgrep_search(
                        rg,
                        root,
                        target,
                        &args.pattern,
                        glob.as_ref().map(|g| g.0.as_str()),
                        files_only,
                        cancel,
                    )
                    .await
                }
                None => builtin_search(
                    root,
                    base.abs(),
                    regex,
                    glob.as_ref().map(|g| &g.1),
                    files_only,
                    cancel,
                ),
            }
        }
    };
    let mut found = collect(args.files_only).await;
    let mut files_only = args.files_only;
    // 0005 §3: with at most 3 files, show their lines anyway (saves a second search).
    if let Ok(listed) = &found
        && files_only
        && !listed.incomplete
        && listed.hits.len() <= FILES_ONLY_LINES_MAX
    {
        found = collect(false).await;
        files_only = false;
    }
    let found = match found {
        Ok(found) => found,
        Err(Failure::Cancelled) => {
            return ToolResult::failed(ErrorCode::Cancelled, "搜索已取消", "");
        }
        Err(Failure::Other(detail)) => return ToolResult::failed(ErrorCode::Io, detail, ""),
    };
    render(ctx, files_only, found)
}

/// `files_only` results with at most this many files show the matching lines too.
const FILES_ONLY_LINES_MAX: usize = 3;

/// Collected matches (`line == 0` for `files_only` entries).
#[derive(Debug, Default)]
pub(crate) struct Found {
    pub hits: Vec<SearchHit>,
    /// Collection stopped early; counts are lower bounds.
    pub incomplete: bool,
}

pub(crate) enum Failure {
    Cancelled,
    Other(String),
}

fn render(ctx: &ToolContext<'_>, files_only: bool, found: Found) -> ToolResult {
    let Found { hits, incomplete } = found;
    if hits.is_empty() {
        let mut result = ToolResult::ok("没有匹配");
        result.next_hint =
            Some("换个写法，或者去掉 path/glob 的限制（被 .gitignore 忽略的文件不搜索）".into());
        return result;
    }
    let cost = ctx.cost;
    let limit = ctx.limits.tool_limit;
    let mut too_many = false;
    let (mut text, mut truncated) = if files_only {
        let max = ctx.limits.search_max_hits;
        let mut text = format!("共 {} 个文件\n", hits.len());
        let mut shown = 0;
        for hit in &hits {
            let line = format!("{}\n", hit.path);
            if shown >= max || cost(&text) + cost(&line) > limit.saturating_sub(40) {
                break;
            }
            text.push_str(&line);
            shown += 1;
        }
        if shown < hits.len() {
            too_many = true;
            text.push_str(&format!(
                "…还有 {} 个文件\n{}\n",
                hits.len() - shown,
                cl_budget::truncate::SEARCH_TOO_MANY
            ));
        }
        (text, shown < hits.len())
    } else {
        let limits = SearchLimits {
            per_file: PER_FILE,
            max_hits: ctx.limits.search_max_hits,
            limit,
        };
        let cut = format_search(&hits, &limits, cost);
        too_many = cut.truncated;
        (cut.text, cut.truncated)
    };
    if incomplete {
        text.push_str(&format!(
            "[匹配超过 {COLLECT_LIMIT} 处，搜索已提前停止，数量是下限]\n"
        ));
        truncated = true;
        too_many = true;
    }
    let mut result = ToolResult::ok(text.trim_end()).with_truncated(truncated);
    if too_many {
        result.next_hint = Some(cl_budget::truncate::SEARCH_TOO_MANY.to_owned());
    }
    result
}

/// `search` through ripgrep, streaming its output (`--max-count` limits each file, not
/// the total, so a broad pattern could otherwise collect millions of lines).
async fn ripgrep_search(
    rg: &Path,
    root: &Path,
    target: &str,
    pattern: &str,
    glob: Option<&str>,
    files_only: bool,
    cancel: &CancellationToken,
) -> Result<Found, Failure> {
    use tokio::io::{AsyncBufReadExt, AsyncReadExt};
    let mut command = tokio::process::Command::new(rg);
    command.args([
        "--null",
        "-n",
        "--no-heading",
        "--with-filename",
        "--color=never",
        "--hidden",
        "--no-require-git",
        "--max-columns=500",
        "--max-columns-preview",
        "--glob=!.git",
    ]);
    if let Some(glob) = glob {
        command.arg(format!("--glob={glob}"));
    }
    if files_only {
        command.arg("-l");
    }
    command
        .args(["-e", pattern, "--", target])
        .current_dir(cl_infra::paths::plain(root))
        .env_clear()
        .envs(cl_infra::env::child_env())
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .kill_on_drop(true);
    let mut child = command
        .spawn()
        .map_err(|err| Failure::Other(format!("无法启动 rg：{err}")))?;
    let stdout = child
        .stdout
        .take()
        .ok_or_else(|| Failure::Other("rg stdout".into()))?;
    let mut stderr = child
        .stderr
        .take()
        .ok_or_else(|| Failure::Other("rg stderr".into()))?;
    let stderr_task = tokio::spawn(async move {
        let mut bytes = Vec::new();
        let _ = (&mut stderr).take(64 * 1024).read_to_end(&mut bytes).await;
        bytes
    });
    // With `-l --null` each path ends with NUL instead of a newline.
    let separator = if files_only { b'\0' } else { b'\n' };
    let mut lines = tokio::io::BufReader::new(stdout).split(separator);
    let mut found = Found::default();
    let status = loop {
        let line = tokio::select! {
            _ = cancel.cancelled() => {
                let _ = child.kill().await;
                return Err(Failure::Cancelled);
            }
            line = lines.next_segment() => line.map_err(|err| Failure::Other(err.to_string()))?,
        };
        match line {
            Some(line) => {
                if let Some(hit) = parse_rg_line(&line, files_only) {
                    found.hits.push(hit);
                }
                if found.hits.len() >= COLLECT_LIMIT {
                    found.incomplete = true;
                    let _ = child.kill().await;
                    break None;
                }
            }
            None => {
                break Some(
                    child
                        .wait()
                        .await
                        .map_err(|err| Failure::Other(err.to_string()))?,
                );
            }
        }
    };
    let stderr = stderr_task.await.unwrap_or_default();
    match status.and_then(|status| status.code()) {
        Some(0) | Some(1) | None => {}
        // Exit 2 with matches: some files were unreadable; the matches still answer.
        _ if !found.hits.is_empty() => {}
        _ => {
            return Err(Failure::Other(format!(
                "rg: {}",
                cl_infra::text::short(String::from_utf8_lossy(&stderr).trim(), 500)
            )));
        }
    }
    Ok(found)
}

/// `path\0line:text`, or with `-l` a bare path (the NUL was the separator).
fn parse_rg_line(raw: &[u8], files_only: bool) -> Option<SearchHit> {
    let raw = raw.strip_suffix(b"\r").unwrap_or(raw);
    let raw = raw.strip_prefix(b"\n").unwrap_or(raw);
    let (path, rest) = match raw.iter().position(|b| *b == 0) {
        Some(nul) => (&raw[..nul], &raw[nul + 1..]),
        None => (raw, &[][..]),
    };
    let path = normalize_path(&String::from_utf8_lossy(path));
    if path.is_empty() {
        return None;
    }
    if files_only {
        return Some(SearchHit {
            path,
            line: 0,
            text: String::new(),
        });
    }
    let (text, _) = cl_infra::text_encoding::decode_output_line(rest);
    let (number, text) = text.split_once(':')?;
    Some(SearchHit {
        path,
        line: number.parse().ok()?,
        text: clip_line(text),
    })
}

/// `./src\a.rs` -> `src/a.rs`.
fn normalize_path(path: &str) -> String {
    let path = path.replace('\\', "/");
    path.strip_prefix("./").unwrap_or(&path).to_owned()
}

fn clip_line(line: &str) -> String {
    cl_infra::text::clip_counted(line.trim_end_matches('\r').trim(), LINE_CHARS).into_owned()
}

/// Paths are shown relative to the workspace with forward slashes, as read/edit accept them.
fn display(root: &Path, path: &Path) -> String {
    match path.strip_prefix(root) {
        Ok(relative) => {
            let text = relative.to_string_lossy().replace('\\', "/");
            if text.is_empty() { ".".into() } else { text }
        }
        Err(_) => cl_infra::paths::display(path).replace('\\', "/"),
    }
}

/// Matches `pattern`: without `/` against the basename, otherwise against
/// the whole relative path with `**` crossing directories.
pub struct PathPattern {
    matcher: globset::GlobMatcher,
    basename: bool,
}

impl PathPattern {
    pub fn new(pattern: &str) -> Result<Self, String> {
        let pattern = pattern.trim().replace('\\', "/");
        let pattern = pattern.strip_prefix("./").unwrap_or(&pattern).to_owned();
        if pattern.is_empty() {
            return Err("glob 不能为空".into());
        }
        let matcher = globset::GlobBuilder::new(&pattern)
            .literal_separator(true)
            .backslash_escape(false)
            .build()
            .map_err(|err| format!("glob 不合法：{err}"))?
            .compile_matcher();
        Ok(Self {
            matcher,
            basename: !pattern.contains('/'),
        })
    }

    pub fn matches(&self, relative: &str) -> bool {
        if self.basename {
            let name = relative.rsplit('/').next().unwrap_or(relative);
            self.matcher.is_match(name)
        } else {
            self.matcher.is_match(relative)
        }
    }
}

/// Whether ignore files would leave out `path`, a file below `root` that need not exist
/// on disk: `.ignore` and `.gitignore` of its directories (nearest first), then
/// `.git/info/exclude`. Global excludes are not read.
pub fn is_ignored(root: &Path, path: &Path) -> bool {
    use ignore::{Match, gitignore::GitignoreBuilder};
    let Some(parent) = path.parent() else {
        return false;
    };
    let matched = |dir: &Path, files: &[PathBuf]| -> Option<bool> {
        let mut builder = GitignoreBuilder::new(dir);
        let mut any = false;
        for file in files.iter().filter(|file| file.is_file()) {
            builder.add(file);
            any = true;
        }
        let matcher = builder.build().ok().filter(|_| any)?;
        match matcher.matched_path_or_any_parents(path, false) {
            Match::Ignore(_) => Some(true),
            Match::Whitelist(_) => Some(false),
            Match::None => None,
        }
    };
    for dir in parent.ancestors().take_while(|dir| dir.starts_with(root)) {
        // Later files win within one directory: `.ignore` over `.gitignore`.
        if let Some(ignored) = matched(dir, &[dir.join(".gitignore"), dir.join(".ignore")]) {
            return ignored;
        }
    }
    matched(root, &[root.join(".git").join("info").join("exclude")]).unwrap_or(false)
}

/// Files under `base` honoring ignore files, without `.git`; hidden files included.
pub(crate) fn walk(base: &Path) -> ignore::Walk {
    let mut walk = ignore::WalkBuilder::new(base);
    walk.hidden(false).follow_links(false).require_git(false);
    walk.filter_entry(|entry| entry.file_name() != ".git");
    walk.build()
}

/// The built-in search.
fn builtin_search(
    root: &Path,
    base: &Path,
    regex: &regex::Regex,
    glob: Option<&PathPattern>,
    files_only: bool,
    cancel: &CancellationToken,
) -> Result<Found, Failure> {
    let mut found = Found::default();
    if base.is_file() {
        search_file(root, base, regex, files_only, &mut found);
        return Ok(found);
    }
    let mut left = SCAN_LIMIT;
    for entry in walk(base) {
        if cancel.is_cancelled() {
            return Err(Failure::Cancelled);
        }
        if found.incomplete {
            break;
        }
        if left == 0 {
            found.incomplete = true;
            break;
        }
        left -= 1;
        let Ok(entry) = entry else { continue };
        if !entry.file_type().is_some_and(|kind| kind.is_file()) {
            continue;
        }
        if glob.is_some_and(|glob| !glob.matches(&display(base, entry.path()))) {
            continue;
        }
        search_file(root, entry.path(), regex, files_only, &mut found);
    }
    Ok(found)
}

fn search_file(
    root: &Path,
    path: &Path,
    regex: &regex::Regex,
    files_only: bool,
    found: &mut Found,
) {
    if std::fs::metadata(path).map_or(true, |meta| meta.len() > FILE_LIMIT) {
        return;
    }
    let Ok(bytes) = std::fs::read(path) else {
        return;
    };
    use cl_infra::text_encoding::{TextKind, decode_gbk, sniff};
    let text = match sniff(&bytes) {
        TextKind::Utf8 => String::from_utf8_lossy(&bytes).into_owned(),
        TextKind::Legacy => match decode_gbk(&bytes) {
            Some((text, _)) => text,
            None => String::from_utf8_lossy(&bytes).into_owned(),
        },
        _ => return,
    };
    let shown = display(root, path);
    for (index, line) in text.lines().enumerate() {
        if !regex.is_match(line) {
            continue;
        }
        if files_only {
            found.hits.push(SearchHit {
                path: shown,
                line: 0,
                text: String::new(),
            });
            return;
        }
        found.hits.push(SearchHit {
            path: shown.clone(),
            line: index + 1,
            text: clip_line(line),
        });
        if found.hits.len() >= COLLECT_LIMIT {
            found.incomplete = true;
            return;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::testutil::Fixture;

    fn args(pattern: &str) -> SearchArgs {
        SearchArgs {
            pattern: pattern.into(),
            ..Default::default()
        }
    }

    async fn run(fx: &Fixture, args: &SearchArgs, engine: SearchEngine) -> ToolResult {
        search_with(&fx.ctx(), args, engine, &CancellationToken::new()).await
    }

    #[tokio::test]
    async fn groups_by_file_and_caps_lines_per_file() {
        let fx = Fixture::new();
        let many: String = (1..=7)
            .map(|i| format!("let timeout_{i} = {i};\n"))
            .collect();
        fx.write("src/config.rs", &many);
        fx.write("src/main.rs", "fn main() { timeout_x(); }\n");
        fx.write("target/out.rs", "timeout in ignored dir\n");
        fx.write(".gitignore", "target/\n");
        let result = run(&fx, &args("timeout"), SearchEngine::Builtin).await;
        assert!(result.executed && !result.truncated && !result.workspace_mutated);
        let text = result.observation;
        assert!(text.starts_with("共 2 个文件、8 处匹配\n"), "{text}");
        assert!(
            text.contains("src/config.rs (7)\n  1: let timeout_1 = 1;\n"),
            "{text}"
        );
        assert!(
            text.contains("  5: let timeout_5 = 5;\n  …还有 2 处"),
            "{text}"
        );
        assert!(!text.contains("6: let"), "{text}");
        assert!(
            text.contains("src/main.rs (1)\n  1: fn main() { timeout_x(); }"),
            "{text}"
        );
        assert!(!text.contains("target/"), "{text}");

        // glob and path narrow; files_only with at most 3 files still shows the lines
        // (0005 §3), with more it lists names only.
        let mut narrowed = args("timeout");
        narrowed.glob = Some("main.*".into());
        let text = run(&fx, &narrowed, SearchEngine::Builtin).await.observation;
        assert!(text.starts_with("共 1 个文件、1 处匹配"), "{text}");
        let mut files = args("timeout");
        files.files_only = true;
        files.path = Some("src".into());
        let text = run(&fx, &files, SearchEngine::Builtin).await.observation;
        assert!(text.starts_with("共 2 个文件、8 处匹配\n"), "{text}");
        assert!(
            text.contains("src/main.rs (1)\n  1: fn main() { timeout_x(); }"),
            "{text}"
        );
        fx.write("src/c.rs", "timeout\n");
        fx.write("src/d.rs", "timeout\n");
        let text = run(&fx, &files, SearchEngine::Builtin).await.observation;
        assert!(text.starts_with("共 4 个文件\n"), "{text}");
        assert!(
            text.contains("src/main.rs") && !text.contains(": "),
            "{text}"
        );
    }

    #[tokio::test]
    async fn too_many_matches_give_counts_and_hint() {
        let fx = Fixture::new();
        for f in 0..5 {
            let body: String = (0..10).map(|i| format!("hit {i}\n")).collect();
            fx.write(&format!("f{f}.txt"), body);
        }
        let result = run(&fx, &args("hit"), SearchEngine::Builtin).await;
        assert!(result.truncated);
        assert_eq!(
            result.next_hint.as_deref(),
            Some(cl_budget::truncate::SEARCH_TOO_MANY)
        );
        assert!(
            result
                .observation
                .starts_with("共 5 个文件、50 处匹配\n结果太多"),
            "{}",
            result.observation
        );
        assert!(result.observation.contains("f0.txt (10)"));
        assert!(!result.observation.contains("hit 0"));
    }

    #[tokio::test]
    async fn bad_regex_and_no_match() {
        let fx = Fixture::new();
        fx.write("a.txt", "x\n");
        let result = run(&fx, &args("fn ("), SearchEngine::Builtin).await;
        assert_eq!(result.error_code, Some(ErrorCode::InvalidArgs));
        assert!(!result.executed);
        let result = run(&fx, &args("absent"), SearchEngine::Builtin).await;
        assert_eq!(result.observation, "没有匹配");
        assert!(result.executed && result.error_code.is_none());
    }

    #[tokio::test]
    async fn ripgrep_gives_the_same_grouping_when_installed() {
        if ripgrep().is_none() {
            return;
        }
        let fx = Fixture::new();
        fx.write("src/a.rs", "alpha\nbeta alpha\n");
        fx.write("ignored/b.rs", "alpha\n");
        fx.write(".gitignore", "ignored/\n");
        let result = run(&fx, &args("alpha"), SearchEngine::Ripgrep).await;
        assert_eq!(
            result.observation,
            "共 1 个文件、2 处匹配\nsrc/a.rs (2)\n  1: alpha\n  2: beta alpha"
        );
        let mut files = args("alpha");
        files.files_only = true;
        let result = run(&fx, &files, SearchEngine::Ripgrep).await;
        assert_eq!(
            result.observation,
            "共 1 个文件、2 处匹配\nsrc/a.rs (2)\n  1: alpha\n  2: beta alpha"
        );
    }

    #[test]
    fn ignored_files_are_detected() {
        let fx = Fixture::new();
        fx.write(".gitignore", "*.log\n");
        let root = fx.ws.root();
        assert!(is_ignored(root, &root.join("sub").join("x.log")));
        assert!(!is_ignored(root, &root.join("x.rs")));
    }
}
