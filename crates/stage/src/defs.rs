//! Type definitions the model needs next to its target code: a region that says
//! `state: Mutex<State>` or an error about a field of `routing::State` is not editable
//! without the `struct State` it never read. Line-based and language-light on purpose:
//! a definition is a line declaring a struct/enum/trait/type/union/class/interface.

use std::sync::LazyLock;

use regex::Regex;

static TYPE_NAME: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\b([A-Z][A-Za-z0-9_]*)\b").unwrap());

static DEFINITION: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"^\s*(?:(?:pub(?:\([^)]*\))?|export|public|internal|private|protected|abstract|sealed|static|partial|final|data)\s+)*(?:struct|enum|trait|type|union|class|interface|record)\s+([A-Za-z_][A-Za-z0-9_]*)",
    )
    .unwrap()
});

/// Longest definition block taken.
const MAX_LINES: usize = 60;
/// Attribute/doc lines kept above a definition.
const MAX_LEAD: usize = 4;

/// A raw string literal (`r"`, `r#"`, `br"`) starting at `i`: (hash count, index of
/// the opening quote).
fn raw_string(chars: &[char], i: usize) -> Option<(usize, usize)> {
    if i > 0 && (chars[i - 1].is_alphanumeric() || chars[i - 1] == '_') {
        return None;
    }
    let mut j = i;
    if chars[j] == 'b' {
        j += 1;
    }
    if chars.get(j) != Some(&'r') {
        return None;
    }
    j += 1;
    let hashes = chars[j..].iter().take_while(|&&h| h == '#').count();
    (chars.get(j + hashes) == Some(&'"')).then_some((hashes, j + hashes))
}

/// Delimiters `{}()[]` of Rust-like `text` with their 0-based line, outside string,
/// char and raw-string literals and comments.
fn delimiters(text: &str) -> Vec<(usize, char)> {
    let chars: Vec<char> = text.chars().collect();
    let mut out = Vec::new();
    let (mut i, mut line) = (0, 0);
    let mut block_comment = 0;
    while i < chars.len() {
        let c = chars[i];
        let next = chars.get(i + 1).copied();
        if c == '\n' {
            line += 1;
            i += 1;
            continue;
        }
        if block_comment > 0 {
            if c == '*' && next == Some('/') {
                block_comment -= 1;
                i += 2;
            } else if c == '/' && next == Some('*') {
                block_comment += 1;
                i += 2;
            } else {
                i += 1;
            }
            continue;
        }
        match c {
            '/' if next == Some('/') => {
                while i < chars.len() && chars[i] != '\n' {
                    i += 1;
                }
            }
            '/' if next == Some('*') => {
                block_comment = 1;
                i += 2;
            }
            'r' | 'b' if raw_string(&chars, i).is_some() => {
                let (hashes, quote) = raw_string(&chars, i).expect("checked");
                let mut j = quote + 1;
                while j < chars.len() {
                    if chars[j] == '\n' {
                        line += 1;
                    } else if chars[j] == '"'
                        && chars[j + 1..].iter().take(hashes).filter(|&&h| h == '#').count() == hashes
                    {
                        j += 1 + hashes;
                        break;
                    }
                    j += 1;
                }
                i = j;
            }
            '"' => {
                i += 1;
                while i < chars.len() && chars[i] != '"' {
                    if chars[i] == '\\' {
                        i += 1;
                    }
                    if chars.get(i) == Some(&'\n') {
                        line += 1;
                    }
                    i += 1;
                }
                i += 1;
            }
            '\'' => {
                // A char literal ('x', '\n', '\u{..}'); otherwise a lifetime.
                if next == Some('\\') {
                    let mut j = i + 2;
                    while j < chars.len() && chars[j] != '\'' && chars[j] != '\n' {
                        j += 1;
                    }
                    i = j + 1;
                } else if chars.get(i + 2) == Some(&'\'') {
                    i += 3;
                } else {
                    i += 1;
                }
            }
            '{' | '}' | '(' | ')' | '[' | ']' => {
                out.push((line, c));
                i += 1;
            }
            _ => i += 1,
        }
    }
    out
}

/// Opened minus closed `{}`, `()`, `[]` in `text`, ignoring literals and comments.
pub fn balance(text: &str) -> [i64; 3] {
    let mut b = [0i64; 3];
    for (_, c) in delimiters(text) {
        match c {
            '{' => b[0] += 1,
            '}' => b[0] -= 1,
            '(' => b[1] += 1,
            ')' => b[1] -= 1,
            '[' => b[2] += 1,
            _ => b[2] -= 1,
        }
    }
    b
}

/// The 0-based line where the `{` block opened on line `start` (or later) closes.
fn block_end(lines: &[&str], start: usize, max: usize) -> Option<usize> {
    let tail = lines[start..lines.len().min(start.saturating_add(max))].join("\n");
    let mut depth = 0i64;
    let mut opened = false;
    for (line, c) in delimiters(&tail) {
        match c {
            '{' => {
                depth += 1;
                opened = true;
            }
            '}' => depth -= 1,
            _ => {}
        }
        if opened && depth == 0 {
            return Some(start + line);
        }
    }
    None
}

/// The first `mod tests {` block of `content`: (first line, closing-brace line), 1-based.
pub fn test_module(content: &str) -> Option<(usize, usize)> {
    let lines: Vec<&str> = content.lines().collect();
    let start = lines
        .iter()
        .position(|l| l.trim_start().starts_with("mod tests") && l.contains('{'))?;
    let end = block_end(&lines, start, usize::MAX)?;
    Some((start + 1, end + 1))
}

/// A replaced range that is misaligned with its new text: `content` repeats (up to 3)
/// substantive lines just before `start` or just after `end`. Returns the range grown
/// over those lines, or `None` when nothing repeats.
pub fn align_range(before: &str, start: usize, end: usize, content: &str) -> Option<(usize, usize)> {
    let lines: Vec<&str> = before.lines().collect();
    let new: Vec<&str> = content.lines().collect();
    if start == 0 || end < start || end > lines.len() || new.is_empty() {
        return None;
    }
    let substantive = |l: &[&str]| l.iter().any(|s| s.chars().any(char::is_alphanumeric));
    let same = |a: &[&str], b: &[&str]| a.iter().zip(b).all(|(x, y)| x.trim() == y.trim());
    let mut first = start;
    for k in (1..=3.min(start - 1).min(new.len())).rev() {
        let above = &lines[start - 1 - k..start - 1];
        if substantive(above) && same(above, &new[..k]) {
            first = start - k;
            break;
        }
    }
    let mut last = end;
    for k in (1..=3.min(lines.len() - end).min(new.len())).rev() {
        let below = &lines[end..end + k];
        if substantive(below) && same(below, &new[new.len() - k..]) {
            last = end + k;
            break;
        }
    }
    ((first, last) != (start, end)).then_some((first, last))
}

/// For a replaced range `start..=end` of `before` whose last lines only close blocks
/// opened before `start`: the end that keeps those closing lines (`None` otherwise).
pub fn trailing_outer_closers(before: &str, start: usize, end: usize) -> Option<usize> {
    let lines: Vec<&str> = before.lines().collect();
    if start == 0 || end < start || end > lines.len() {
        return None;
    }
    let mut open = 0usize;
    let mut first_outer = None;
    for (line, c) in delimiters(&lines[start - 1..end].join("\n")) {
        match c {
            '{' => open += 1,
            '}' if open == 0 => {
                first_outer.get_or_insert(start + line);
            }
            '}' => open -= 1,
            _ => {}
        }
    }
    let first = first_outer?;
    let only_closers = lines[first - 1..end].iter().all(|l| {
        let t = l.trim().trim_end_matches([';', ',']);
        !t.is_empty() && t.chars().all(|c| matches!(c, '}' | ')' | ']'))
    });
    (only_closers && first > start).then_some(first - 1)
}

/// Normalizes `done.behaviors` entries (`test_name | behavior`) into (test fn name,
/// behavior) pairs, in order, at most 3. A name given as a path or type (seen:
/// `model::routing::ModelRouter`) keeps its last segment when that is a lowercase
/// identifier, otherwise one is derived from the behavior text; duplicates get a suffix.
/// `None` when no entry has a usable behavior text.
pub fn normalize_behaviors(entries: &[String]) -> Option<Vec<(String, String)>> {
    let ident = |s: &str| {
        s.starts_with(|c: char| c == '_' || c.is_ascii_lowercase())
            && s != "_"
            && s.len() <= 60
            && s.chars().all(|c| c.is_ascii_alphanumeric() || c == '_')
    };
    let mut out: Vec<(String, String)> = Vec::new();
    for entry in entries.iter().take(3) {
        let (name, intent) = match entry.split_once('|') {
            Some((name, intent)) => (name.trim(), intent.trim()),
            None => ("", entry.trim()),
        };
        if intent.is_empty() {
            continue;
        }
        let intent: String = intent.chars().take(200).collect();
        let last = name.rsplit("::").next().unwrap_or("").trim().trim_end_matches("()");
        // A bare name, or a path ending in a function-like name; a module or type name
        // (`commands::model`, `ModelRouter`) says nothing about the behavior.
        let usable = ident(last) && (!name.contains("::") || last.contains('_'));
        let mut name = if usable {
            last.to_owned()
        } else {
            let words: Vec<String> = intent
                .split(|c: char| !c.is_ascii_alphanumeric())
                .filter(|w| !w.is_empty())
                .take(6)
                .map(str::to_ascii_lowercase)
                .collect();
            let joined = words.join("_");
            if joined.is_empty() || joined.starts_with(|c: char| c.is_ascii_digit()) {
                format!("behavior_{}", out.len() + 1)
            } else {
                joined
            }
        };
        let base = name.clone();
        let mut n = 2;
        while out.iter().any(|(existing, _)| *existing == name) {
            name = format!("{base}_{n}");
            n += 1;
        }
        out.push((name, intent));
    }
    (!out.is_empty()).then_some(out)
}

/// `content` with lines restored from `old` (the replaced lines) where the model copied
/// a line unchanged but lost one escaping layer (`'\\'` written as `'\'`): a content line
/// equal to an old line once its `\\` are collapsed to `\`. `None` when nothing applies.
pub fn restore_escapes(old: &str, content: &str) -> Option<String> {
    let originals: Vec<&str> = old.lines().map(str::trim).filter(|l| l.contains("\\\\")).collect();
    let mut changed = false;
    let lines: Vec<String> = content
        .lines()
        .map(|line| {
            let body = line.trim();
            match originals.iter().find(|o| **o != body && o.replace("\\\\", "\\") == body) {
                Some(original) => {
                    changed = true;
                    // Keep the model's indentation: it may have re-indented the block.
                    format!("{}{original}{}", &line[..line.len() - line.trim_start().len()], &line[line.trim_end().len()..])
                }
                None => line.to_owned(),
            }
        })
        .collect();
    changed.then(|| lines.join("\n"))
}

/// Renames behavior test names that equal a function already defined in `sources`
/// (seen: the test named after the function it tests, `may_rewrite_sources`, which then
/// clashes in the same module). Returns whether anything was renamed.
pub fn avoid_fn_collisions(list: &mut [(String, String)], sources: &[String]) -> bool {
    static FN: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\bfn\s+([A-Za-z_][A-Za-z0-9_]*)").unwrap());
    let defined: Vec<&str> = sources
        .iter()
        .flat_map(|s| FN.captures_iter(s).map(|c| c.get(1).unwrap().as_str()))
        .collect();
    let mut changed = false;
    for i in 0..list.len() {
        if !defined.contains(&list[i].0.as_str()) {
            continue;
        }
        let mut name = format!("{}_works", list[i].0);
        let mut n = 2;
        while defined.contains(&name.as_str()) || list.iter().any(|(other, _)| *other == name) {
            name = format!("{}_works_{n}", list[i].0);
            n += 1;
        }
        list[i].0 = name;
        changed = true;
    }
    changed
}

/// Why a change that broke the syntax probably did: the delimiter balance of each
/// change's new lines against the lines they replaced, and an insertion placed right
/// after a closing brace. `changes` are (old first, old last, new first, new last).
pub fn delimiter_hint(before: &str, after: &str, changes: &[(usize, usize, usize, usize)]) -> Option<String> {
    let old: Vec<&str> = before.lines().collect();
    let new: Vec<&str> = after.lines().collect();
    let slice = |lines: &[&str], first: usize, last: usize| -> String {
        if first == 0 || last < first || first > lines.len() {
            String::new()
        } else {
            lines[first - 1..last.min(lines.len())].join("\n")
        }
    };
    let mut hints = Vec::new();
    for &(old_first, old_last, new_first, new_last) in changes {
        let was = balance(&slice(&old, old_first, old_last));
        let now = balance(&slice(&new, new_first, new_last));
        if old_last >= old_first && now[0] != was[0] {
            // Which replaced lines close a block opened before the range, or open one
            // that closes after it: the usual cause is a range one line too long.
            let mut open: Vec<usize> = Vec::new();
            let mut outer_closers: Vec<usize> = Vec::new();
            for (line, c) in delimiters(&slice(&old, old_first, old_last)) {
                match c {
                    '{' => open.push(old_first + line),
                    '}' if open.pop().is_none() => outer_closers.push(old_first + line),
                    _ => {}
                }
            }
            let show = |n: usize| format!("line {n} (`{}`)", old.get(n - 1).map(|l| l.trim()).unwrap_or(""));
            if !outer_closers.is_empty() && now[0] > was[0] {
                let first = outer_closers[0];
                let lines: Vec<String> = outer_closers.iter().map(|&n| show(n)).collect();
                hints.push(format!(
                    "{} closes a block opened before line {old_first}, and your new text does not: end the range at line {} instead of {old_last}, or end your text with that closing line.",
                    lines.join(", "),
                    first - 1
                ));
            }
            if !open.is_empty() && now[0] < was[0] {
                let lines: Vec<String> = open.iter().map(|&n| show(n)).collect();
                hints.push(format!(
                    "{} opens a block that continues after line {old_last}, and your new text closes it: keep that opening line, or extend the range to the block's closing line.",
                    lines.join(", ")
                ));
            }
        }
        for (k, (open, close)) in [('{', '}'), ('(', ')'), ('[', ']')].into_iter().enumerate() {
            let diff = now[k] - was[k];
            if diff == 0 {
                continue;
            }
            let replaced = if old_last >= old_first {
                format!("the replaced lines {old_first}-{old_last}")
            } else {
                "an insertion (which must be balanced)".to_owned()
            };
            hints.push(if diff > 0 {
                format!("your new text has {diff} more unclosed `{open}` than {replaced}: add the missing `{close}` or remove the extra `{open}`")
            } else {
                format!("your new text closes {} more `{close}` than {replaced}: a `{close}` is extra, or you removed lines that opened one", -diff)
            });
        }
        if old_last < old_first && old_first >= 2 {
            let anchor = old.get(old_first - 2).map(|l| l.trim()).unwrap_or("");
            if anchor.starts_with('}') {
                hints.push(format!(
                    "line {} (`{anchor}`) closes a block, so your lines went after it; to put them inside that block insert after line {}",
                    old_first - 1,
                    old_first - 2
                ));
            }
        }
    }
    (!hints.is_empty()).then(|| hints.join("\n"))
}

/// Capitalized identifiers in `text`, first-seen order, without duplicates.
pub fn type_names(text: &str) -> Vec<String> {
    let mut names: Vec<String> = Vec::new();
    for cap in TYPE_NAME.captures_iter(text) {
        let name = &cap[1];
        if name.len() > 1 && !names.iter().any(|n| n == name) {
            names.push(name.to_owned());
        }
    }
    names
}

/// Definitions of `names` in `content`: (name, first line, last line), 1-based, in the
/// order of `names`. The block runs from leading attributes/docs to the line closing
/// its first brace (or the declaring line when it ends with `;`), at most
/// [`MAX_LINES`].
pub fn find_definitions(content: &str, names: &[String]) -> Vec<(String, usize, usize)> {
    let lines: Vec<&str> = content.lines().collect();
    let mut found: Vec<(String, usize, usize)> = Vec::new();
    for (index, line) in lines.iter().enumerate() {
        let Some(cap) = DEFINITION.captures(line) else { continue };
        let name = &cap[1];
        if !names.iter().any(|n| n == name) || found.iter().any(|(n, _, _)| n == name) {
            continue;
        }
        let mut first = index;
        while first > 0 && index - first < MAX_LEAD {
            let above = lines[first - 1].trim_start();
            if above.starts_with("#[") || above.starts_with("///") || above.starts_with('@') {
                first -= 1;
            } else {
                break;
            }
        }
        let last = if line.contains('{') || !line.trim_end().ends_with(';') {
            block_end(&lines, index, MAX_LINES).unwrap_or(index)
        } else {
            index
        };
        found.push((name.to_owned(), first + 1, last + 1));
    }
    found.sort_by_key(|(name, _, _)| names.iter().position(|n| n == name));
    found
}

#[cfg(test)]
mod tests {
    use super::*;

    const ROUTING: &str = "use std::sync::Mutex;\n\
        \n\
        #[derive(Default)]\n\
        struct State {\n\
        \x20   main: String,\n\
        \x20   fast: Option<String>,\n\
        }\n\
        \n\
        pub type Shared = Mutex<State>;\n\
        \n\
        pub struct ModelRouter {\n\
        \x20   state: Mutex<State>,\n\
        }\n";

    #[test]
    fn a_referenced_struct_is_found_with_its_attributes() {
        let names = type_names("    state: Mutex<State>,");
        assert_eq!(names, ["Mutex", "State"]);
        assert_eq!(find_definitions(ROUTING, &names), [("State".to_owned(), 3, 7)]);
    }

    #[test]
    fn names_from_compiler_errors_and_one_line_aliases() {
        let error = "no field `pinned` on type `std::sync::MutexGuard<'_, routing::State>`; see Shared";
        let defs = find_definitions(ROUTING, &type_names(error));
        assert_eq!(defs, [("State".to_owned(), 3, 7), ("Shared".to_owned(), 9, 9)]);
    }

    #[test]
    fn lines_copied_without_an_escape_layer_are_restored() {
        // critical-paths rerun: `'\\'` came back as `'\'` in unchanged copied lines.
        let old = "    let mut base = trimmed.trim_end_matches(['*', '/', '\\\\']).to_owned();\n    loop {";
        let content = "    let mut base = trimmed.trim_end_matches(['*', '/', '\\']).to_owned();\n    loop {\n    let x = 1;";
        assert_eq!(
            restore_escapes(old, content).unwrap(),
            "    let mut base = trimmed.trim_end_matches(['*', '/', '\\\\']).to_owned();\n    loop {\n    let x = 1;"
        );
        assert_eq!(restore_escapes(old, old), None);
        // Seen again with the block re-indented by 4 spaces: matched, indentation kept.
        let indented = "        let mut base = trimmed.trim_end_matches(['*', '/', '\\']).to_owned();";
        assert_eq!(
            restore_escapes(old, indented).unwrap(),
            "        let mut base = trimmed.trim_end_matches(['*', '/', '\\\\']).to_owned();"
        );
    }

    #[test]
    fn a_test_named_after_an_existing_function_is_renamed() {
        let mut list = vec![("may_rewrite_sources".to_owned(), "x".to_owned()), ("fresh".to_owned(), "y".to_owned())];
        let sources = ["pub fn may_rewrite_sources(c: &str) -> bool { true }\nfn may_rewrite_sources_works() {}".to_owned()];
        assert!(avoid_fn_collisions(&mut list, &sources));
        assert_eq!(list[0].0, "may_rewrite_sources_works_2");
        assert_eq!(list[1].0, "fresh");
    }

    #[test]
    fn behavior_names_from_paths_or_text_are_normalized() {
        // As written in the seed-2/3 reruns: module/type paths instead of test names.
        let entries = [
            "model::routing::ModelRouter | has no method to pin next task model".to_owned(),
            "commands::model | handles /model next".to_owned(),
            "model::routing::pin_next_task() | pins once".to_owned(),
            "no separator: auto restores routing".to_owned(),
            "ignored fourth | x".to_owned(),
        ];
        let names: Vec<String> = normalize_behaviors(&entries).unwrap().into_iter().map(|(n, _)| n).collect();
        assert_eq!(names, ["has_no_method_to_pin_next", "handles_model_next", "pin_next_task"]);
        let dup = ["a | one".to_owned(), "a | two".to_owned()];
        assert_eq!(normalize_behaviors(&dup).unwrap()[1].0, "a_2");
        assert_eq!(normalize_behaviors(&["x | ".to_owned()]), None);
        assert_eq!(normalize_behaviors(&[]), None);
    }

    #[test]
    fn delimiters_in_literals_and_comments_do_not_count() {
        let text = "fn f<'a>(x: &'a str) { let _ = (\"}{\", '{', r#\"}\"#); // }\n /* { */ }";
        assert_eq!(balance(text), [0, 0, 0]);
        let module = "fn a() {}\n#[cfg(test)]\nmod tests {\n    #[test]\n    fn t() { assert_eq!(format!(\"{}\", 1), \"1\"); }\n}\n";
        assert_eq!(test_module(module), Some((3, 6)));
    }

    #[test]
    fn delimiter_hint_names_the_dropped_brace_and_an_insert_after_a_closing_brace() {
        // Seen in the line-edits rerun: lines 2-3 close a fn and the module; the new
        // text keeps only the fn's `}` and adds a nested module.
        let before = "mod tests {\n    fn a() {}\n    }\n}\n";
        let after = "mod tests {\n    fn a() {}\n    }\n    mod inner {\n    }\n";
        let hint = delimiter_hint(before, after, &[(4, 4, 4, 5)]).unwrap();
        assert!(hint.contains("closes 1 more `}`") || hint.contains("1 more unclosed `{`"), "{hint}");
        let before = "struct S {\n    a: u8,\n}\nfn f() {}\n";
        let after = "struct S {\n    a: u8,\n}\n    b: u8,\nfn f() {}\n";
        let hint = delimiter_hint(before, after, &[(4, 3, 4, 4)]).unwrap();
        assert!(hint.contains("insert after line 2"), "{hint}");
        // Seen in the line-edits5 rerun: replacing a stub, the range also took the
        // impl's closing brace (line 5) while the new text is one balanced fn.
        let before = "impl R {\n    fn a() {}\n    fn stub() {\n    }\n}\nfn after() {}\n";
        let after = "impl R {\n    fn a() {}\n    fn stub() {\n        real();\n    }\nfn after() {}\n";
        let hint = delimiter_hint(before, after, &[(3, 5, 3, 5)]).unwrap();
        assert!(hint.contains("line 5 (`}`) closes a block opened before line 3") && hint.contains("end the range at line 4 instead of 5"), "{hint}");
        assert_eq!(trailing_outer_closers(before, 3, 5), Some(4));
        assert_eq!(trailing_outer_closers(before, 3, 4), None, "a balanced range needs no change");
        assert_eq!(trailing_outer_closers(before, 5, 6), None, "the range starts with the closer");
    }

    #[test]
    fn a_range_starting_inside_the_stub_is_aligned_before_it_is_shrunk() {
        // Seed-1 rerun: the stub was lines 2-5, the model replaced 4-6 (stub body, its
        // `}` and the impl's `}`) with doc + signature + body. Shrinking alone kept both
        // braces and nested the new fn inside the stub; aligning first does not.
        let before = "impl R {\n    /// Set\n    pub fn pin(&self) -> u32 {\n        Default::default()\n    }\n}\nfn after() {}\n";
        let content = "    /// Set\n    pub fn pin(&self) -> u32 {\n        2\n    }";
        let (s, e) = align_range(before, 4, 6, content).unwrap();
        assert_eq!((s, e), (2, 6));
        assert_eq!(trailing_outer_closers(before, s, e), Some(5));
        assert_eq!(align_range(before, 2, 5, content), None, "an aligned range stays");
        assert_eq!(align_range(before, 6, 6, "}"), None, "a lone brace is not evidence");
    }
}
