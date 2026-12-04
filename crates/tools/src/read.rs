//! `read`: a line range of a file (0005 §2), recorded in the [`ReadLedger`].

use cl_infra::text_encoding::{self, TextKind};

use crate::{
    ToolContext, content_hash,
    ledger::ReadLedger,
    result::{ErrorCode, ToolResult, not_found, path_error},
};

/// Characters kept per line; the rest is replaced by a count.
pub const LINE_CHARS: usize = 300;

/// Arguments of `read`.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ReadArgs {
    pub path: String,
    /// First line, 1-based (default 1).
    pub start: Option<usize>,
    /// Number of lines (default: the tier's read lines, 0002 §6).
    pub lines: Option<usize>,
}

/// Reads `args.path` lines `start..start+lines`, cut to the result cap L, and records the
/// lines shown in `ledger`. Binary files give only their size and type.
pub fn read(ctx: &ToolContext<'_>, ledger: &mut ReadLedger, args: &ReadArgs) -> ToolResult {
    let resolved = match ctx.workspace.resolve(&args.path) {
        Ok(resolved) => resolved,
        Err(err) => return path_error(err, &args.path),
    };
    if !resolved.exists() {
        return not_found(&args.path);
    }
    let rel = resolved.rel().to_owned();
    if resolved.abs().is_dir() {
        return ToolResult::rejected(
            ErrorCode::IsDirectory,
            format!("{rel} 是目录"),
            "用 search 的 files_only 列出其中的文件",
        );
    }
    let bytes = match std::fs::read(resolved.abs()) {
        Ok(bytes) => bytes,
        Err(err) => return ToolResult::failed(ErrorCode::Io, format!("{rel}: {err}"), ""),
    };
    let hash = content_hash(&bytes);
    let text = match text_encoding::sniff(&bytes) {
        TextKind::Utf8 => String::from_utf8_lossy(&bytes).into_owned(),
        TextKind::Legacy => match text_encoding::decode_gbk(&bytes) {
            Some((text, _)) => text,
            None => String::from_utf8_lossy(&bytes).into_owned(),
        },
        TextKind::Utf16 => {
            return ToolResult::failed(
                ErrorCode::UnsupportedEncoding,
                text_encoding::utf16_advice(&rel),
                "先用 shell 转成 UTF-8",
            );
        }
        TextKind::Binary => {
            let detail = format!(
                "{rel}：二进制文件，{} 字节，类型：{}",
                bytes.len(),
                binary_kind(&bytes)
            );
            let mut result = ToolResult::failed(ErrorCode::Binary, detail.clone(), "");
            result.observation = detail;
            return result;
        }
    };
    let text = text.strip_prefix(text_encoding::UTF8_BOM).unwrap_or(&text);
    let lines: Vec<&str> = text.lines().collect();
    let total = lines.len();
    if total == 0 {
        ledger.record_read(&rel, 1, 1, &hash);
        return ToolResult::ok(format!("{rel}  空文件（0 行）"));
    }
    let start = args.start.unwrap_or(1).max(1);
    if start > total {
        return ToolResult::rejected(
            ErrorCode::InvalidArgs,
            format!("start={start} 超出范围：{rel} 共 {total} 行"),
            format!("start 取 1 到 {total}"),
        );
    }
    let count = args.lines.unwrap_or(ctx.limits.read_lines).max(1);
    let end = (start + count - 1).min(total);
    let mut body = String::new();
    for (index, line) in lines[start - 1..end].iter().enumerate() {
        let line = line.trim_end_matches('\r');
        body.push_str(&format!(
            "{}: {}\n",
            start + index,
            cl_infra::text::clip_counted(line, LINE_CHARS)
        ));
    }
    let header = |last: usize| format!("{rel}  第 {start}-{last} 行，共 {total} 行\n");
    let next = (end < total).then(|| format!("[下一段：start={}]", end + 1));
    let full = format!("{}{body}{}", header(end), next.as_deref().unwrap_or(""));
    let cost = ctx.cost;
    let limit = ctx.limits.tool_limit;
    let (observation, shown_end, truncated) = if cost(&full) <= limit {
        (full.trim_end().to_owned(), end, false)
    } else {
        let cut =
            cl_budget::truncate_read(&body, start, limit.saturating_sub(cost(&header(end))), cost);
        let shown_end = cut.next_start.map_or(end, |next| next - 1).max(start);
        (
            format!("{}{}", header(shown_end), cut.text),
            shown_end,
            cut.truncated,
        )
    };
    ledger.record_read(&rel, start, shown_end, &hash);
    let mut result = ToolResult::ok(observation).with_truncated(truncated);
    if shown_end < total {
        result = result.with_hint(format!("继续读用 start={}", shown_end + 1));
    }
    result
}

/// A [`read`] preceded by the file's outline (0003 §6 "顺序通读改给大纲"): definition
/// lines from the regex repository map, at most a third of L, and the read cut to what
/// is left so the whole result still fits L. `None` when the file has no definitions
/// the map knows (the caller then does a plain `read`).
pub fn read_with_outline(
    ctx: &ToolContext<'_>,
    ledger: &mut ReadLedger,
    args: &ReadArgs,
) -> Option<ToolResult> {
    let resolved = ctx.workspace.resolve(&args.path).ok()?;
    let bytes = std::fs::read(resolved.abs()).ok()?;
    let text = String::from_utf8(bytes).ok()?;
    let rel = resolved.rel().to_owned();
    let symbols = crate::repomap::symbols(std::path::Path::new(&rel), &text);
    if symbols.is_empty() {
        return None;
    }
    let cost = ctx.cost;
    let limit = ctx.limits.tool_limit;
    let total = crate::line_count(&text);
    let head = format!("[大纲] {rel}（共 {total} 行）的定义：\n");
    let tail = format!("提示：{OUTLINE_HINT}\n---\n");
    let budget = (limit / 3).saturating_sub(cost(&head) + cost(&tail));
    let mut body = String::new();
    for (shown, symbol) in symbols.iter().enumerate() {
        let line = format!(
            "  {}: {}\n",
            symbol.line,
            cl_infra::text::clip_chars(&symbol.signature, 120)
        );
        let more = format!("  …另有 {} 个定义\n", symbols.len() - shown);
        if cost(&body) + cost(&line) + cost(&more) > budget {
            body.push_str(&more);
            break;
        }
        body.push_str(&line);
    }
    let outline = format!("{head}{body}{tail}");
    let mut rest = *ctx;
    rest.limits.tool_limit = limit.saturating_sub(cost(&outline) + 1);
    let result = read(&rest, ledger, args);
    if result.is_error() {
        return Some(result);
    }
    let mut result = ToolResult {
        observation: format!("{outline}{}", result.observation),
        ..result
    };
    result.next_hint = Some(OUTLINE_HINT.to_owned());
    Some(result)
}

/// The `next_hint` of an outlined read.
pub const OUTLINE_HINT: &str =
    "你在按段顺序通读这个文件：按大纲直接读目标定义所在的行（read 的 start 设为该行号），或用 search 跳转";

/// A short type name from magic bytes, else "未知".
fn binary_kind(bytes: &[u8]) -> &'static str {
    const MAGIC: &[(&[u8], &str)] = &[
        (b"\x89PNG", "PNG 图片"),
        (b"\xFF\xD8\xFF", "JPEG 图片"),
        (b"GIF8", "GIF 图片"),
        (b"%PDF", "PDF"),
        (b"PK\x03\x04", "ZIP 压缩包"),
        (b"\x1F\x8B", "gzip 压缩包"),
        (b"MZ", "Windows 可执行文件"),
        (b"\x7FELF", "ELF 可执行文件"),
        (b"\0asm", "WebAssembly"),
        (b"SQLite format 3", "SQLite 数据库"),
    ];
    MAGIC
        .iter()
        .find(|(magic, _)| bytes.starts_with(magic))
        .map_or("未知", |(_, kind)| kind)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{ledger::EditCheck, testutil::Fixture};

    fn numbered(n: usize) -> String {
        (1..=n).map(|i| format!("line {i}\n")).collect()
    }

    #[test]
    fn reads_a_range_with_header_and_next_hint() {
        let fx = Fixture::new();
        fx.write("src/a.rs", numbered(312));
        let mut ledger = ReadLedger::new();
        let args = ReadArgs {
            path: "src/a.rs".into(),
            start: Some(40),
            lines: Some(100),
        };
        let result = read(&fx.ctx(), &mut ledger, &args);
        assert!(result.executed && !result.workspace_mutated && !result.truncated);
        assert_eq!(result.error_code, None);
        assert!(
            result
                .observation
                .starts_with("src/a.rs  第 40-139 行，共 312 行\n40: line 40\n")
        );
        assert!(
            result
                .observation
                .ends_with("139: line 139\n[下一段：start=140]")
        );
        assert_eq!(result.next_hint.as_deref(), Some("继续读用 start=140"));
        let hash = content_hash(&fx.read("src/a.rs"));
        assert_eq!(
            ledger.check_edit("src/a.rs", 139, 139, &hash),
            EditCheck::Ok
        );
        assert_eq!(
            ledger.check_edit("src/a.rs", 140, 140, &hash),
            EditCheck::NotRead
        );

        // Default lines from the tier (100), and the last segment has no hint.
        let result = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "src/a.rs".into(),
                start: Some(300),
                lines: None,
            },
        );
        assert!(
            result
                .observation
                .starts_with("src/a.rs  第 300-312 行，共 312 行")
        );
        assert!(!result.observation.contains("下一段"));
        let result = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "src/a.rs".into(),
                start: Some(400),
                lines: None,
            },
        );
        assert_eq!(result.error_code, Some(ErrorCode::InvalidArgs));
        assert!(!result.executed);
    }

    #[test]
    fn long_lines_are_clipped_on_char_boundaries_and_l_truncates() {
        let fx = Fixture::new();
        let long = "汉".repeat(350);
        fx.write("a.txt", format!("{long}\r\nshort\r\n"));
        let mut ledger = ReadLedger::new();
        let result = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "a.txt".into(),
                ..Default::default()
            },
        );
        let first = result.observation.lines().nth(1).unwrap();
        assert_eq!(first, format!("1: {}…[+50 chars]", "汉".repeat(300)));
        assert!(result.observation.contains("2: short"));
        assert!(!result.observation.contains('\r'));

        // A small L cuts at the last whole line and says where to continue.
        fx.write("b.txt", numbered(100));
        let mut ctx = fx.ctx();
        ctx.limits.tool_limit = 120;
        let result = read(
            &ctx,
            &mut ledger,
            &ReadArgs {
                path: "b.txt".into(),
                ..Default::default()
            },
        );
        assert!(result.truncated);
        assert!(
            result.observation.chars().count() <= 120,
            "{}",
            result.observation
        );
        let shown = result
            .observation
            .lines()
            .filter(|l| l.contains(": line"))
            .count();
        assert!(
            result
                .observation
                .starts_with(&format!("b.txt  第 1-{shown} 行，共 100 行"))
        );
        assert!(
            result
                .observation
                .ends_with(&format!("[下一段：start={}]", shown + 1))
        );
        let hash = content_hash(&fx.read("b.txt"));
        assert_eq!(ledger.regions("b.txt"), [(1, shown)]);
        assert_eq!(
            ledger.check_edit("b.txt", shown + 1, shown + 1, &hash),
            EditCheck::NotRead
        );
    }

    #[test]
    fn outline_comes_first_and_the_whole_result_fits_l() {
        let fx = Fixture::new();
        let mut text = String::new();
        for i in 1..=60 {
            text.push_str(&format!("pub fn function_number_{i}(x: u32) -> u32 {{\n    x + {i}\n}}\n\n"));
        }
        fx.write("src/many.rs", &text);
        let mut ledger = ReadLedger::new();
        let args = ReadArgs {
            path: "src/many.rs".into(),
            start: Some(101),
            lines: Some(50),
        };
        let result = read_with_outline(&fx.ctx(), &mut ledger, &args).unwrap();
        let obs = &result.observation;
        assert!(obs.starts_with("[大纲] src/many.rs（共 240 行）的定义：\n  1: pub fn function_number_1(x: u32) -> u32\n  5: pub fn function_number_2"), "{obs}");
        assert!(obs.contains("---\nsrc/many.rs  第 101-150 行，共 240 行\n101: "), "{obs}");
        assert_eq!(result.next_hint.as_deref(), Some(OUTLINE_HINT));

        // A small L: the outline is cut to a third, the read to the rest.
        let mut ctx = fx.ctx();
        ctx.limits.tool_limit = 900;
        let result = read_with_outline(&ctx, &mut ledger, &args).unwrap();
        let obs = &result.observation;
        assert!(obs.chars().count() <= 900, "{} chars:\n{obs}", obs.chars().count());
        assert!(obs.contains("个定义\n提示："), "{obs}");
        assert!(obs.contains("\n101: "), "{obs}");
        assert!(result.truncated);

        // No definitions known: the caller reads plainly.
        fx.write("notes.txt", "a\nb\n");
        let plain = ReadArgs {
            path: "notes.txt".into(),
            ..Default::default()
        };
        assert!(read_with_outline(&fx.ctx(), &mut ledger, &plain).is_none());
    }

    #[test]
    fn binary_missing_and_outside_paths() {
        let fx = Fixture::new();
        fx.write("img.png", b"\x89PNG\r\n\x1a\n\0\0\0");
        let mut ledger = ReadLedger::new();
        let result = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "img.png".into(),
                ..Default::default()
            },
        );
        assert_eq!(result.error_code, Some(ErrorCode::Binary));
        assert_eq!(
            result.observation,
            "img.png：二进制文件，11 字节，类型：PNG 图片"
        );
        let result = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "nope.rs".into(),
                ..Default::default()
            },
        );
        assert_eq!(result.error_code, Some(ErrorCode::NotFound));
        assert!(!result.executed);
        let result = read(
            &fx.ctx(),
            &mut ledger,
            &ReadArgs {
                path: "../x".into(),
                ..Default::default()
            },
        );
        assert_eq!(result.error_code, Some(ErrorCode::OutsideWorkspace));
    }
}
