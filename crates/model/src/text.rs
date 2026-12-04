//! `text` output mode (0006 §4): extracting the action from free text.
//!
//! Two parsers produce the same action object as the `schema` mode:
//! - [`extract_json_object`]: the first complete JSON object in the reply;
//! - [`parse_hybrid`]: a JSON header followed by a body that is not JSON-escaped.
//!
//! Hybrid body rules (line endings are normalized to `\n` first):
//! - `edit`: one block of whole-line markers `<<<<<<< SEARCH`, `=======`,
//!   `>>>>>>> REPLACE` (trailing whitespace on a marker line is ignored). The first
//!   `=======` after `SEARCH` divides, the first `>>>>>>> REPLACE` after it ends the
//!   block, so the search text cannot contain a line that is exactly `=======`.
//!   Fence lines (```` ``` ````) around the block are ignored; fences *inside* it are
//!   literal content. `search`/`replace` are the lines in between joined with `\n`,
//!   without a final newline. A second SEARCH block is an error.
//! - `write`: one fenced block (backticks or tildes, length >= 3). The closing fence is
//!   the LAST line consisting only of the same fence character, at least as long as the
//!   opening one. A reply holds exactly one action, so nested fences of any length
//!   inside the file (Markdown, docs) are content. `content` is everything between the
//!   opening and closing fence lines, ending with `\n` unless empty.
//! - Body fields override the same fields in the header; without a body the header
//!   alone must carry them (validation reports what is missing).
//! - Any other action is the header alone.

use serde_json::{Map, Value};

/// Why no action could be extracted.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ParseError(pub String);

impl std::fmt::Display for ParseError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

/// The first `{...}` that parses as a JSON object, with its byte range.
pub fn find_json_object(text: &str) -> Option<(Map<String, Value>, std::ops::Range<usize>)> {
    let bytes = text.as_bytes();
    let mut from = 0;
    while let Some(offset) = text[from..].find('{') {
        let start = from + offset;
        if let Some(end) = matching_brace(bytes, start)
            && let Ok(Value::Object(object)) = serde_json::from_str(&text[start..end])
        {
            return Some((object, start..end));
        }
        from = start + 1;
    }
    None
}

/// The first complete JSON object in `text` (fenced, preceded by prose, or bare).
pub fn extract_json_object(text: &str) -> Result<Value, ParseError> {
    find_json_object(text)
        .map(|(object, _)| Value::Object(object))
        .ok_or_else(|| ParseError("no complete JSON object found in the reply".into()))
}

/// End (exclusive) of the object opening at `start`, skipping braces in strings.
fn matching_brace(bytes: &[u8], start: usize) -> Option<usize> {
    let mut depth = 0usize;
    let mut in_string = false;
    let mut escaped = false;
    for (i, &b) in bytes.iter().enumerate().skip(start) {
        if in_string {
            match b {
                _ if escaped => escaped = false,
                b'\\' => escaped = true,
                b'"' => in_string = false,
                _ => {}
            }
            continue;
        }
        match b {
            b'"' => in_string = true,
            b'{' => depth += 1,
            b'}' => {
                depth -= 1;
                if depth == 0 {
                    return Some(i + 1);
                }
            }
            _ => {}
        }
    }
    None
}

/// Parses "JSON header + body" (see the module docs for the rules).
pub fn parse_hybrid(text: &str) -> Result<Value, ParseError> {
    let text = text.replace("\r\n", "\n");
    let (mut header, range) = find_json_object(&text)
        .ok_or_else(|| ParseError("no JSON header line found in the reply".into()))?;
    let body = &text[range.end..];
    match header.get("action").and_then(Value::as_str).map(str::trim) {
        Some("edit") => {
            if let Some((search, replace)) = search_replace(body)? {
                header.insert("search".into(), Value::String(search));
                header.insert("replace".into(), Value::String(replace));
            }
        }
        Some("write") => {
            if let Some(content) = fenced_body(body)? {
                header.insert("content".into(), Value::String(content));
            }
        }
        _ => {}
    }
    Ok(Value::Object(header))
}

fn is_marker(line: &str, marker: &str) -> bool {
    line.trim_end() == marker
}

fn search_replace(body: &str) -> Result<Option<(String, String)>, ParseError> {
    let lines: Vec<&str> = body.split('\n').collect();
    let Some(open) = lines.iter().position(|l| is_marker(l, "<<<<<<< SEARCH")) else {
        return Ok(None);
    };
    let divider = lines[open + 1..]
        .iter()
        .position(|l| is_marker(l, "======="))
        .map(|i| open + 1 + i)
        .ok_or_else(|| ParseError("SEARCH block has no `=======` line".into()))?;
    let close = lines[divider + 1..]
        .iter()
        .position(|l| is_marker(l, ">>>>>>> REPLACE"))
        .map(|i| divider + 1 + i)
        .ok_or_else(|| ParseError("SEARCH block has no `>>>>>>> REPLACE` line".into()))?;
    if lines[close + 1..]
        .iter()
        .any(|l| is_marker(l, "<<<<<<< SEARCH"))
    {
        return Err(ParseError(
            "only one SEARCH/REPLACE block per edit; send further edits as new actions".into(),
        ));
    }
    Ok(Some((
        lines[open + 1..divider].join("\n"),
        lines[divider + 1..close].join("\n"),
    )))
}

/// `(char, length)` when `line` opens a fence (info string allowed).
fn fence_open(line: &str) -> Option<(char, usize)> {
    let trimmed = line.trim_start();
    let c = trimmed.chars().next().filter(|c| *c == '`' || *c == '~')?;
    let n = trimmed.chars().take_while(|x| *x == c).count();
    (n >= 3).then_some((c, n))
}

fn fence_close(line: &str, c: char, n: usize) -> bool {
    let trimmed = line.trim();
    trimmed.chars().count() >= n && trimmed.chars().all(|x| x == c)
}

fn fenced_body(body: &str) -> Result<Option<String>, ParseError> {
    let lines: Vec<&str> = body.split('\n').collect();
    let Some((open, (c, n))) = lines
        .iter()
        .enumerate()
        .find_map(|(i, l)| fence_open(l).map(|f| (i, f)))
    else {
        return Ok(None);
    };
    let close = (open + 1..lines.len())
        .rev()
        .find(|&i| fence_close(lines[i], c, n))
        .ok_or_else(|| ParseError("the code block is not closed".into()))?;
    let inner = &lines[open + 1..close];
    if inner.is_empty() {
        return Ok(Some(String::new()));
    }
    let mut content = inner.join("\n");
    content.push('\n');
    Ok(Some(content))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn extracts_first_complete_object() {
        let text = "Sure! ```json\n{\"action\":\"read\",\"path\":\"a {b}.rs\"}\n``` then {\"x\":1}";
        assert_eq!(
            extract_json_object(text).unwrap(),
            json!({"action":"read","path":"a {b}.rs"})
        );
        // An unbalanced or invalid brace is skipped.
        let text = "set {x} first: {\"action\":\"done\",\"q\":\"\\\"}\\\\\"}";
        assert_eq!(
            extract_json_object(text).unwrap(),
            json!({"action":"done","q":"\"}\\"})
        );
        assert!(extract_json_object("{\"action\":\"done\"").is_err());
        assert!(extract_json_object("no json").is_err());
    }

    #[test]
    fn hybrid_edit_keeps_quotes_backslashes_and_raw_strings() {
        let reply = concat!(
            "{\"action\":\"edit\",\"path\":\"src\\\\win.rs\",\"verify\":\"build\"}\r\n",
            "```rust\r\n",
            "<<<<<<< SEARCH\r\n",
            "    let p = \"C:\\\\temp\";\r\n",
            "=======\r\n",
            "    let p = r#\"C:\\temp \"quoted\"\"#;\r\n",
            "    let q = '\\n';\r\n",
            ">>>>>>> REPLACE\r\n",
            "```\r\n"
        );
        let value = parse_hybrid(reply).unwrap();
        assert_eq!(value["path"], "src\\win.rs");
        assert_eq!(value["verify"], "build");
        assert_eq!(value["search"], "    let p = \"C:\\\\temp\";");
        assert_eq!(
            value["replace"],
            "    let p = r#\"C:\\temp \"quoted\"\"#;\n    let q = '\\n';"
        );
    }

    #[test]
    fn hybrid_edit_fences_inside_are_content_and_empty_replace_deletes() {
        let reply = "{\"action\":\"edit\",\"path\":\"README.md\"}\n<<<<<<< SEARCH\n```sh\ncargo run\n```\n=======\n>>>>>>> REPLACE\n";
        let value = parse_hybrid(reply).unwrap();
        assert_eq!(value["search"], "```sh\ncargo run\n```");
        assert_eq!(value["replace"], "");
    }

    #[test]
    fn hybrid_edit_errors() {
        let two = "{\"action\":\"edit\",\"path\":\"a\"}\n<<<<<<< SEARCH\na\n=======\nb\n>>>>>>> REPLACE\n<<<<<<< SEARCH\nc\n=======\nd\n>>>>>>> REPLACE\n";
        assert!(parse_hybrid(two).unwrap_err().0.contains("only one"));
        let open = "{\"action\":\"edit\",\"path\":\"a\"}\n<<<<<<< SEARCH\na\n=======\nb\n";
        assert!(parse_hybrid(open).unwrap_err().0.contains("REPLACE"));
        // No body: header fields stand (validation decides).
        let header_only = "{\"action\":\"edit\",\"path\":\"a\",\"search\":\"x\",\"replace\":\"y\"}";
        assert_eq!(parse_hybrid(header_only).unwrap()["replace"], "y");
    }

    #[test]
    fn hybrid_write_uses_last_matching_fence() {
        let reply = "{\"action\":\"write\",\"path\":\"docs/a.md\"}\n```markdown\n# Title\n\n```rust\nfn main() {}\n```\n\nend \"q\" \\\n```\n";
        let value = parse_hybrid(reply).unwrap();
        assert_eq!(
            value["content"],
            "# Title\n\n```rust\nfn main() {}\n```\n\nend \"q\" \\\n"
        );
        // A longer opening fence is only closed by an equally long one.
        let reply = "{\"action\":\"write\",\"path\":\"a\"}\n````\nx\n```\n````";
        assert_eq!(parse_hybrid(reply).unwrap()["content"], "x\n```\n");
        let unclosed = "{\"action\":\"write\",\"path\":\"a\"}\n```\nx\n";
        assert!(parse_hybrid(unclosed).unwrap_err().0.contains("not closed"));
        let empty = "{\"action\":\"write\",\"path\":\"a\"}\n```\n```";
        assert_eq!(parse_hybrid(empty).unwrap()["content"], "");
    }

    #[test]
    fn hybrid_other_actions_are_the_header() {
        let value = parse_hybrid("{\"action\":\"read\",\"path\":\"a\",\"start\":3}\n").unwrap();
        assert_eq!(value, json!({"action":"read","path":"a","start":3}));
        assert!(parse_hybrid("nothing").is_err());
    }
}
