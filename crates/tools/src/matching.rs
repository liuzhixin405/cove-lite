// Copied from cove src/tools/edit.rs @ c1af460. Removed: `apply`'s string results and
// English messages (`Applied`, `match_lines`, `regions`, `snippets`; the edit tool renders
// Chinese observations from the structured results here), the CRLF handling inside the
// fuzzy matcher's byte widths is kept but unused (the edit tool matches on the LF view).
// Changed: results are structured ([`Matched`], [`MatchError`]); "no match" returns the
// top-3 non-overlapping candidate windows (0005 §5) instead of the single best one.

//! Matching for `edit`: exact first, then whitespace-insensitive with the new text
//! re-indented into the file's indentation; refuses ambiguous or unsafe matches.
//! Pure functions over LF text.

use std::collections::{HashMap, HashSet};

/// The fuzzy fallback is skipped above this size, so it never becomes a performance cliff.
const FUZZY_MAX_LINES: usize = 20_000;
/// Candidates shown when nothing matched.
const CANDIDATES: usize = 3;
/// Minimum mean word-set similarity of a candidate window.
const CANDIDATE_MIN: f64 = 0.3;

/// A match that can be applied.
#[derive(Debug)]
pub(crate) enum Matched {
    /// Byte ranges of `old` in the content (all occurrences with `all`, else exactly one).
    Exact { spans: Vec<(usize, usize)> },
    /// A unique whitespace-insensitive match at bytes `start..end` (whole lines), to be
    /// replaced by `text` (re-indented when `reindented`).
    Fuzzy {
        start: usize,
        end: usize,
        text: String,
        reindented: bool,
    },
}

/// A closest window when nothing matched.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct Candidate {
    pub first: usize,
    pub last: usize,
    pub score: f64,
    pub text: String,
}

#[derive(Debug)]
pub(crate) enum MatchError {
    /// Line ranges of every match.
    Ambiguous {
        ranges: Vec<(usize, usize)>,
        fuzzy: bool,
    },
    /// Lines `first..=last` matched only after whitespace normalization and the new text
    /// cannot be re-indented safely.
    Unsafe {
        first: usize,
        last: usize,
    },
    NoMatch {
        candidates: Vec<Candidate>,
    },
}

/// The 1-based line range covered by bytes `start..end` of `content`.
pub(crate) fn line_range(content: &str, start: usize, end: usize) -> (usize, usize) {
    let first = content[..start].matches('\n').count() + 1;
    let inner = &content[start..end.max(start)];
    let mut last = first + inner.matches('\n').count();
    if inner.ends_with('\n') && last > first {
        last -= 1;
    }
    (first, last)
}

/// Finds `old` in `content` (both LF). `new` is needed to re-indent a fuzzy match.
pub(crate) fn find(content: &str, old: &str, new: &str, all: bool) -> Result<Matched, MatchError> {
    let spans: Vec<(usize, usize)> = content
        .match_indices(old)
        .map(|(index, found)| (index, index + found.len()))
        .collect();
    if spans.len() == 1 || (spans.len() > 1 && all) {
        return Ok(Matched::Exact { spans });
    }
    if spans.len() > 1 {
        return Err(MatchError::Ambiguous {
            ranges: spans
                .iter()
                .map(|&(s, e)| line_range(content, s, e))
                .collect(),
            fuzzy: false,
        });
    }
    fuzzy(content, old, new)
}

fn normalize(line: &str) -> String {
    line.split_whitespace().collect::<Vec<_>>().join(" ")
}

/// Lines without their `\n` (CRLF lines keep `\r`), with byte widths including terminators.
fn split_widths(content: &str) -> (Vec<&str>, Vec<usize>) {
    let mut lines = Vec::new();
    let mut widths = Vec::new();
    let mut start = 0;
    for (index, byte) in content.bytes().enumerate() {
        if byte == b'\n' {
            lines.push(&content[start..index]);
            widths.push(index - start + 1);
            start = index + 1;
        }
    }
    if start < content.len() || content.is_empty() {
        lines.push(&content[start..]);
        widths.push(content.len() - start);
    }
    (lines, widths)
}

fn fuzzy(content: &str, old: &str, new: &str) -> Result<Matched, MatchError> {
    let mut old_lines: Vec<&str> = old.split('\n').collect();
    let mut trailing_newline = false;
    if old_lines.len() > 1 && old_lines.last() == Some(&"") {
        old_lines.pop();
        trailing_newline = true;
    }
    let n = old_lines.len();
    let normalized: Vec<String> = old_lines.iter().map(|line| normalize(line)).collect();
    let (lines, widths) = split_widths(content);
    let nothing = || MatchError::NoMatch {
        candidates: Vec::new(),
    };
    if lines.is_empty() || lines.len() > FUZZY_MAX_LINES {
        return Err(nothing());
    }
    let content_normalized: Vec<String> = lines.iter().map(|line| normalize(line)).collect();
    let starts: Vec<usize> = if n > lines.len() || normalized.iter().all(String::is_empty) {
        Vec::new()
    } else {
        (0..=lines.len() - n)
            .filter(|&start| (0..n).all(|k| content_normalized[start + k] == normalized[k]))
            .collect()
    };
    if let [start] = starts[..] {
        let byte_start: usize = widths[..start].iter().sum();
        let mut width: usize = widths[start..start + n - 1].iter().sum();
        if trailing_newline {
            width += widths[start + n - 1];
        } else {
            // Stop before a CRLF line's `\r`, or the replacement leaves one LF line behind.
            let last = lines[start + n - 1];
            width += if widths[start + n - 1] > last.len() {
                last.trim_end_matches('\r').len()
            } else {
                last.len()
            };
        }
        let byte_end = byte_start + width;
        if byte_end > content.len() {
            return Err(nothing());
        }
        let Some((text, reindented)) = reindent(
            &lines[start..start + n],
            &old_lines,
            new,
            file_indent_unit(&lines),
        ) else {
            return Err(MatchError::Unsafe {
                first: start + 1,
                last: start + n,
            });
        };
        return Ok(Matched::Fuzzy {
            start: byte_start,
            end: byte_end,
            text,
            reindented,
        });
    }
    if starts.len() > 1 {
        return Err(MatchError::Ambiguous {
            ranges: starts.iter().map(|&s| (s + 1, s + n)).collect(),
            fuzzy: true,
        });
    }
    // Word sets are built once per line, not once per window.
    let window_sets: Vec<HashSet<&str>> = content_normalized
        .iter()
        .map(|line| line.split_whitespace().collect())
        .collect();
    let old_sets: Vec<HashSet<&str>> = normalized
        .iter()
        .map(|line| line.split_whitespace().collect())
        .collect();
    let size = n.min(lines.len());
    let old_sets = &old_sets[..size];
    let mut scored: Vec<(usize, f64)> = (0..=lines.len() - size)
        .map(|start| {
            (
                start,
                similarity(&window_sets[start..start + size], old_sets),
            )
        })
        .filter(|(_, score)| *score >= CANDIDATE_MIN)
        .collect();
    scored.sort_by(|a, b| b.1.total_cmp(&a.1).then(a.0.cmp(&b.0)));
    let mut picked: Vec<(usize, f64)> = Vec::new();
    for (start, score) in scored {
        if picked
            .iter()
            .all(|(other, _)| start + size <= *other || *other + size <= start)
        {
            picked.push((start, score));
            if picked.len() == CANDIDATES {
                break;
            }
        }
    }
    Err(MatchError::NoMatch {
        candidates: picked
            .into_iter()
            .map(|(start, score)| Candidate {
                first: start + 1,
                last: start + size,
                score,
                text: lines[start..start + size].join("\n"),
            })
            .collect(),
    })
}

/// Mean per-line word-set Jaccard similarity over precomputed word sets; cheap enough
/// for every window of a large file. Splitting a whitespace-normalized line yields the
/// same words as splitting the raw line.
fn similarity(window: &[HashSet<&str>], old: &[HashSet<&str>]) -> f64 {
    if window.is_empty() || window.len() != old.len() {
        return 0.0;
    }
    let total: f64 = window
        .iter()
        .zip(old)
        .map(|(a, b)| {
            let union = a.union(b).count();
            if union == 0 {
                1.0
            } else {
                a.intersection(b).count() as f64 / union as f64
            }
        })
        .sum();
    total / window.len() as f64
}

fn blank(line: &str) -> bool {
    line.trim().is_empty()
}

fn leading(line: &str) -> &str {
    let end = line
        .bytes()
        .position(|byte| byte != b' ' && byte != b'\t')
        .unwrap_or(line.len());
    &line[..end]
}

fn spaces(indent: &str) -> usize {
    indent.bytes().filter(|byte| *byte == b' ').count()
}

/// One level per tab, one per `unit` spaces; `None` when spaces are not whole units.
fn level(indent: &str, unit: usize) -> Option<usize> {
    let tabs = indent.len() - spaces(indent);
    let spaces = spaces(indent);
    if spaces == 0 {
        return Some(tabs);
    }
    (unit > 0 && spaces.is_multiple_of(unit)).then(|| tabs + spaces / unit)
}

fn gcd(a: usize, b: usize) -> usize {
    if b == 0 { a } else { gcd(b, a % b) }
}

/// Spaces per level: the gcd of the space counts, or 4/2 when all counts are equal.
fn space_unit(indents: &[&str]) -> usize {
    let mut g = 0;
    let mut distinct = HashSet::new();
    for indent in indents {
        let n = spaces(indent);
        if n > 0 {
            g = gcd(g, n);
            distinct.insert(n);
        }
    }
    if distinct.len() == 1 {
        if g % 4 == 0 {
            return 4;
        }
        if g % 2 == 0 {
            return 2;
        }
    }
    g
}

/// The file's most common positive indentation step between space-indented lines.
fn file_indent_unit(lines: &[&str]) -> usize {
    let mut counts: HashMap<usize, usize> = HashMap::new();
    let mut previous: Option<usize> = None;
    for line in lines.iter().filter(|line| !blank(line)) {
        let indent = leading(line);
        if indent.contains('\t') {
            previous = None;
            continue;
        }
        if let Some(previous) = previous
            && indent.len() > previous
        {
            *counts.entry(indent.len() - previous).or_default() += 1;
        }
        previous = Some(indent.len());
    }
    counts
        .into_iter()
        .max_by(|a, b| a.1.cmp(&b.1).then(b.0.cmp(&a.0)))
        .map_or(0, |(step, _)| step)
}

/// The matched block's space unit; a single-depth block uses the file-wide `hint` when it
/// maps the block onto the depth `old` has.
fn block_unit(file: &[&str], old: &[&str], model_unit: usize, hint: usize) -> usize {
    let own = space_unit(file);
    let depths: HashSet<usize> = file.iter().map(|i| spaces(i)).filter(|n| *n > 0).collect();
    let fits = hint > 0
        && file
            .iter()
            .all(|indent| spaces(indent).is_multiple_of(hint));
    if depths.len() != 1 || !fits || old.is_empty() {
        return own;
    }
    for (index, indent) in file.iter().enumerate() {
        if indent.is_empty() {
            continue;
        }
        let Some(old_indent) = old.get(index) else {
            return own;
        };
        return match (level(indent, hint), level(old_indent, model_unit)) {
            (Some(a), Some(b)) if a == b => hint,
            _ => own,
        };
    }
    own
}

/// Rewrites `new`'s indentation from `old`'s style into the matched file lines' style.
/// `None` refuses a multi-line `new` whose mapping is ambiguous.
fn reindent(file: &[&str], old: &[&str], new: &str, hint: usize) -> Option<(String, bool)> {
    let mut file_indents = Vec::new();
    let mut old_indents = Vec::new();
    let mut identical = true;
    for (file_line, old_line) in file.iter().zip(old) {
        if blank(old_line) || blank(file_line) {
            continue;
        }
        let (f, o) = (leading(file_line), leading(old_line));
        identical &= f == o;
        file_indents.push(f);
        old_indents.push(o);
    }
    if identical {
        return Some((new.to_owned(), false));
    }
    let multi_line = new.trim_end_matches(['\r', '\n']).contains('\n');
    let fail = || (!multi_line).then(|| (new.to_owned(), false));
    let mut new_lines: Vec<String> = new.split('\n').map(str::to_owned).collect();
    let new_indents: Vec<&str> = new
        .split('\n')
        .filter(|line| !blank(line))
        .map(leading)
        .collect();
    let tabs = file_indents.iter().any(|indent| indent.contains('\t'));
    let uses_spaces = file_indents.iter().any(|indent| spaces(indent) > 0);
    if tabs && uses_spaces {
        return fail();
    }
    let model: Vec<&str> = old_indents.iter().chain(&new_indents).copied().collect();
    let model_unit = space_unit(&model);
    let file_unit = block_unit(&file_indents, &old_indents, model_unit, hint);
    let unit = if uses_spaces {
        " ".repeat(file_unit)
    } else if !tabs && model_unit > 0 {
        " ".repeat(model_unit)
    } else {
        "\t".to_owned()
    };
    let mut delta: Option<isize> = None;
    for (file_indent, old_indent) in file_indents.iter().zip(&old_indents) {
        let (Some(f), Some(o)) = (level(file_indent, file_unit), level(old_indent, model_unit))
        else {
            return fail();
        };
        let d = f as isize - o as isize;
        match delta {
            None => delta = Some(d),
            Some(existing) if existing != d => return fail(),
            Some(_) => {}
        }
    }
    let delta = delta.unwrap_or(0);
    for line in &mut new_lines {
        if blank(line) {
            continue;
        }
        let indent = leading(line).to_owned();
        let Some(lvl) = level(&indent, model_unit) else {
            return fail();
        };
        let target = lvl as isize + delta;
        if target < 0 {
            return fail();
        }
        *line = format!("{}{}", unit.repeat(target as usize), &line[indent.len()..]);
    }
    let text = new_lines.join("\n");
    let changed = text != new;
    Some((text, changed))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fuzzy_match_reindents_to_the_files_tabs() {
        let content = "func main() {\n\tif x {\n\t\tdo()\n\t}\n}\n";
        let old = "if x {\n    do()\n}";
        let new = "if y {\n    do()\n    more()\n}";
        let Ok(Matched::Fuzzy {
            start,
            end,
            text,
            reindented,
            ..
        }) = find(content, old, new, false)
        else {
            panic!("no fuzzy match");
        };
        let result = format!("{}{text}{}", &content[..start], &content[end..]);
        assert_eq!(
            result,
            "func main() {\n\tif y {\n\t\tdo()\n\t\tmore()\n\t}\n}\n"
        );
        assert!(reindented);
    }

    #[test]
    fn inconsistent_indentation_is_refused_for_multi_line_text() {
        let content = "\tif x {\n    do()\n\t}\n";
        let err = find(content, "if x {\ndo()\n}", "if y {\n  a()\n}", false).unwrap_err();
        assert!(
            matches!(err, MatchError::Unsafe { first: 1, last: 3 }),
            "{err:?}"
        );
    }

    #[test]
    fn no_match_lists_up_to_three_candidates() {
        let content =
            "fn alpha(one: u32, two: u32) {}\nfn beta() {}\nfn alpha(one: u32, six: u32) {}\n";
        let Err(MatchError::NoMatch { candidates }) =
            find(content, "fn alpha(one: u32, three: u32) {}", "x", false)
        else {
            panic!();
        };
        assert_eq!(candidates.len(), 2);
        assert_eq!((candidates[0].first, candidates[0].last), (1, 1));
        assert_eq!(candidates[1].first, 3);
    }
}
