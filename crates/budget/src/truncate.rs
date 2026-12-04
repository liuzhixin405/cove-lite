//! Tool-result truncation to the per-result cap L (0002 §6, output formats per 0005 §2/§3/§8).
//!
//! All functions are pure; `limit` is in tokens as measured by `cost`, and the returned
//! text never costs more than `limit` (when `limit` can hold the mandatory markers).

use serde::{Deserialize, Serialize};

use crate::text::{CostFn, prefix_within, suffix_within};

/// A truncated tool result.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Truncated {
    pub text: String,
    /// Whether anything was cut.
    pub truncated: bool,
    /// For `read`: the `start` of the next segment when cut.
    pub next_start: Option<usize>,
    /// Lines (or for single-line output, chars) removed.
    pub omitted: usize,
}

impl Truncated {
    fn untouched(text: String) -> Self {
        Self {
            text,
            truncated: false,
            next_start: None,
            omitted: 0,
        }
    }
}

fn sum_cost(lines: &[&str], cost: CostFn) -> usize {
    lines.iter().map(|l| cost(l)).sum()
}

/// Truncates a `read` body (numbered lines, first line = file line `start_line`).
///
/// Keeps whole lines from the top and appends `[下一段：start=N]`. If not even the first
/// line fits, it is cut on a char boundary and the next segment starts after it.
pub fn truncate_read(body: &str, start_line: usize, limit: usize, cost: CostFn) -> Truncated {
    if cost(body) <= limit {
        return Truncated::untouched(body.to_string());
    }
    let lines: Vec<&str> = body.split_inclusive('\n').collect();
    let hint = |n: usize| format!("[下一段：start={n}]");
    // Reserve the widest possible hint.
    let hint_cost = cost(&hint(start_line + lines.len()));
    let avail = limit.saturating_sub(hint_cost);
    let mut used = 0;
    let mut kept = 0;
    for line in &lines {
        let c = cost(line);
        if used + c > avail {
            break;
        }
        used += c;
        kept += 1;
    }
    let mut text: String = lines[..kept].concat();
    if kept == 0 {
        const CUT: &str = "…[本行已截断]\n";
        let part = prefix_within(
            lines[0].trim_end_matches('\n'),
            avail.saturating_sub(cost(CUT)),
            cost,
        );
        text.push_str(part);
        text.push_str(CUT);
        kept = 1;
    } else if !text.ends_with('\n') {
        text.push('\n');
    }
    let next = start_line + kept;
    text.push_str(&hint(next));
    Truncated {
        text,
        truncated: true,
        next_start: Some(next),
        omitted: lines.len() - kept,
    }
}

/// One search match.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SearchHit {
    pub path: String,
    pub line: usize,
    pub text: String,
}

/// Search display limits.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct SearchLimits {
    /// Matches shown per file (0005 §3: 5).
    pub per_file: usize,
    /// Total matches above which only per-file counts are shown (tier `search_max_hits`).
    pub max_hits: usize,
    /// Token cap L.
    pub limit: usize,
}

/// Hint shown when only per-file counts are given.
pub const SEARCH_TOO_MANY: &str = "结果太多，请加上 path 或 glob，或写得更具体";

/// Formats search hits grouped by file (first-appearance order).
///
/// Over `max_hits` matches, or when the grouped listing exceeds `limit`, only per-file counts
/// plus a narrowing hint are shown; if even that exceeds `limit`, trailing files are summarized.
pub fn format_search(hits: &[SearchHit], limits: &SearchLimits, cost: CostFn) -> Truncated {
    let mut groups: Vec<(&str, Vec<&SearchHit>)> = Vec::new();
    for h in hits {
        match groups.iter_mut().find(|(p, _)| *p == h.path) {
            Some((_, v)) => v.push(h),
            None => groups.push((&h.path, vec![h])),
        }
    }
    let header = format!("共 {} 个文件、{} 处匹配\n", groups.len(), hits.len());
    if hits.len() <= limits.max_hits {
        let mut text = header.clone();
        for (path, v) in &groups {
            text.push_str(&format!("{path} ({})\n", v.len()));
            for h in v.iter().take(limits.per_file) {
                text.push_str(&format!("  {}: {}\n", h.line, h.text));
            }
            if v.len() > limits.per_file {
                text.push_str(&format!("  …还有 {} 处\n", v.len() - limits.per_file));
            }
        }
        if cost(&text) <= limits.limit {
            return Truncated::untouched(text);
        }
    }
    let mut lines = vec![header, format!("{SEARCH_TOO_MANY}\n")];
    let fixed = sum_cost(&lines.iter().map(String::as_str).collect::<Vec<_>>(), cost);
    let rest_marker = |n: usize| format!("…还有 {n} 个文件\n");
    let avail = limits
        .limit
        .saturating_sub(fixed + cost(&rest_marker(groups.len())));
    let mut used = 0;
    let mut shown = 0;
    for (path, v) in &groups {
        let line = format!("{path} ({})\n", v.len());
        let c = cost(&line);
        if used + c > avail {
            break;
        }
        used += c;
        shown += 1;
        lines.push(line);
    }
    if shown < groups.len() {
        lines.push(rest_marker(groups.len() - shown));
    }
    Truncated {
        text: lines.concat(),
        truncated: true,
        next_start: None,
        omitted: hits.len(),
    }
}

/// Truncates shell output: keeps the first 1/3 and last 2/3 of the budget by whole lines,
/// with `[省略了 N 行]` in between. A single huge line is cut by chars instead.
pub fn truncate_shell(output: &str, limit: usize, cost: CostFn) -> Truncated {
    if cost(output) <= limit {
        return Truncated::untouched(output.to_string());
    }
    let lines: Vec<&str> = output.split_inclusive('\n').collect();
    if lines.len() == 1 {
        let total = output.chars().count();
        let marker_cost = cost(&format!("\n[省略了 {total} 个字符]\n"));
        let avail = limit.saturating_sub(marker_cost);
        let head = prefix_within(output, avail / 3, cost);
        let tail = suffix_within(&output[head.len()..], avail - avail / 3, cost);
        let omitted = total - head.chars().count() - tail.chars().count();
        return Truncated {
            text: format!("{head}\n[省略了 {omitted} 个字符]\n{tail}"),
            truncated: true,
            next_start: None,
            omitted,
        };
    }
    let marker = |n: usize| format!("[省略了 {n} 行]\n");
    const ELLIPSIS: &str = "…\n";
    let avail = limit.saturating_sub(cost(&marker(lines.len())) + 2 * cost(ELLIPSIS));
    let head_budget = avail / 3;
    let tail_budget = avail - head_budget;

    let mut head_n = 0;
    let mut used = 0;
    while head_n < lines.len() {
        let c = cost(lines[head_n]);
        if used + c > head_budget {
            break;
        }
        used += c;
        head_n += 1;
    }
    let mut tail_n = 0;
    used = 0;
    while tail_n < lines.len() - head_n {
        let c = cost(lines[lines.len() - 1 - tail_n]);
        if used + c > tail_budget {
            break;
        }
        used += c;
        tail_n += 1;
    }
    let mut text = lines[..head_n].concat();
    let mut omitted = lines.len() - head_n - tail_n;
    // Partially show a line rather than nothing when a whole line doesn't fit.
    if head_n == 0 && omitted > 0 {
        text.push_str(prefix_within(
            lines[0].trim_end_matches('\n'),
            head_budget,
            cost,
        ));
        text.push_str(ELLIPSIS);
        omitted -= 1;
    }
    let partial_tail = tail_n == 0 && omitted > 0;
    if partial_tail {
        omitted -= 1;
    }
    text.push_str(&marker(omitted));
    if partial_tail {
        text.push_str(ELLIPSIS);
        text.push_str(suffix_within(lines[lines.len() - 1], tail_budget, cost));
    }
    text.push_str(&lines[lines.len() - tail_n..].concat());
    Truncated {
        text,
        truncated: true,
        next_start: None,
        omitted,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn chars(s: &str) -> usize {
        s.chars().count()
    }

    fn numbered(n: usize, body: &str) -> String {
        (1..=n).map(|i| format!("{i}: {body}\n")).collect()
    }

    #[test]
    fn read_cuts_at_last_full_line_with_hint() {
        let body = numbered(50, "中文内容abc");
        let t = truncate_read(&body, 1, 100, &chars);
        assert!(t.truncated);
        assert!(chars(&t.text) <= 100);
        let (kept, hint) = t.text.rsplit_once('\n').unwrap();
        let n = kept.lines().count();
        assert_eq!(hint, format!("[下一段：start={}]", 1 + n));
        assert_eq!(t.next_start, Some(1 + n));
        assert!(body.starts_with(&format!("{kept}\n")));
    }

    #[test]
    fn read_fits_untouched_and_huge_first_line_cut_safely() {
        let t = truncate_read("1: ok\n", 1, 100, &chars);
        assert_eq!((t.text.as_str(), t.truncated), ("1: ok\n", false));

        let body = format!("40: {}\n41: x\n", "汉".repeat(500));
        let t = truncate_read(&body, 40, 60, &chars);
        assert!(chars(&t.text) <= 60);
        assert!(t.text.contains("[本行已截断]"));
        assert_eq!(t.next_start, Some(41));
    }

    fn hits(spec: &[(&str, usize)]) -> Vec<SearchHit> {
        spec.iter()
            .flat_map(|(p, n)| {
                (1..=*n).map(move |i| SearchHit {
                    path: p.to_string(),
                    line: i * 10,
                    text: format!("match {i}"),
                })
            })
            .collect()
    }

    #[test]
    fn search_groups_and_caps_per_file() {
        let lim = SearchLimits {
            per_file: 2,
            max_hits: 20,
            limit: 1_000,
        };
        let t = format_search(&hits(&[("a.rs", 4), ("b.rs", 1)]), &lim, &chars);
        assert!(!t.truncated);
        assert_eq!(
            t.text,
            "共 2 个文件、5 处匹配\na.rs (4)\n  10: match 1\n  20: match 2\n  …还有 2 处\nb.rs (1)\n  10: match 1\n"
        );
    }

    #[test]
    fn search_over_limit_gives_counts_and_hint() {
        let lim = SearchLimits {
            per_file: 5,
            max_hits: 5,
            limit: 1_000,
        };
        let t = format_search(&hits(&[("a.rs", 4), ("b.rs", 3)]), &lim, &chars);
        assert!(t.truncated);
        assert!(t.text.contains(SEARCH_TOO_MANY));
        assert!(t.text.contains("a.rs (4)\nb.rs (3)\n"));
        assert!(!t.text.contains("match"));

        let many: Vec<(String, usize)> = (0..100).map(|i| (format!("dir/file{i}.rs"), 1)).collect();
        let spec: Vec<(&str, usize)> = many.iter().map(|(p, n)| (p.as_str(), *n)).collect();
        let lim = SearchLimits {
            per_file: 5,
            max_hits: 50,
            limit: 200,
        };
        let t = format_search(&hits(&spec), &lim, &chars);
        assert!(chars(&t.text) <= 200);
        assert!(t.text.contains("个文件\n"));
    }

    #[test]
    fn shell_keeps_head_third_and_tail_two_thirds() {
        let out: String = (1..=200).map(|i| format!("line {i:03}\n")).collect();
        let t = truncate_shell(&out, 300, &chars);
        assert!(chars(&t.text) <= 300);
        let shown = t.text.lines().filter(|l| l.starts_with("line")).count();
        assert_eq!(shown + t.omitted, 200);
        assert!(t.text.starts_with("line 001\n"));
        assert!(t.text.ends_with("line 200\n"));
        let head = t.text.split("[省略了").next().unwrap().lines().count();
        let tail = shown - head;
        assert!(
            tail >= 2 * head - 1 && tail <= 2 * head + 1,
            "{head} vs {tail}"
        );
    }

    #[test]
    fn shell_cuts_long_cjk_lines_on_char_boundaries() {
        let single = "错".repeat(1_000);
        let t = truncate_shell(&single, 90, &chars);
        assert!(chars(&t.text) <= 90);
        assert!(t.text.contains("[省略了"));

        let two = format!("{}\n{}\n", "头".repeat(500), "尾".repeat(500));
        let t = truncate_shell(&two, 90, &chars);
        assert!(chars(&t.text) <= 90);
        assert!(t.text.starts_with('头') && t.text.trim_end().ends_with('尾'));
    }
}
