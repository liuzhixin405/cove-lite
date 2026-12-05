//! Interfaces the request names (0003 §3.6).
//!
//! A `pub fn` signature or a `pub` field that the request writes in code formatting and
//! that does not exist when the task starts must exist, as named, when it ends. It is the
//! one requirement of a free-text task that a program can check without a model, and the
//! one a plan of "testable behaviors" leaves out: the plan covers what is easy to assert,
//! while the interface a caller needs (`set_live_output(bool)`) has no behavior of its own.

use std::{
    path::{Path, PathBuf},
    sync::LazyLock,
};

use cl_state::Declared;
use quote::ToTokens;
use regex::Regex;
use syn::{ImplItem, Item, TraitItem, Visibility};

use crate::test_first::ReleaseSpans;

const MAX_FILES: usize = 5000;
const MAX_FILE_BYTES: u64 = 2_000_000;

static FN_SPEC: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^pub(?:\(\w+\))?\s+((?:(?:async|const|unsafe)\s+)*fn\s+(\w+).*)$").unwrap());
static FIELD_SPEC: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^pub\s+(\w+)\s*:\s*(.+?)\s*,?$").unwrap());
static PATH_SPAN: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^[\w./\\-]+\.rs$").unwrap());
static TYPE_SPAN: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^[A-Z]\w*$").unwrap());
static PATH_PREFIX: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?:\w+::)+").unwrap());

pub(crate) enum Segment<'a> {
    Prose(&'a str),
    Code(&'a str),
    Fence(&'a str),
}

pub(crate) fn segments(text: &str) -> Vec<Segment<'_>> {
    let mut out = Vec::new();
    let mut rest = text;
    while !rest.is_empty() {
        if let Some(tail) = rest.strip_prefix("```") {
            let (block, after) = match tail.find("```") {
                Some(i) => (&tail[..i], &tail[i + 3..]),
                None => (tail, ""),
            };
            // The first line of a fence is its language tag.
            out.push(Segment::Fence(block.split_once('\n').map_or("", |(_, body)| body)));
            rest = after;
        } else if let Some(tail) = rest.strip_prefix('`') {
            match tail.find(['`', '\n']) {
                Some(i) if tail.as_bytes()[i] == b'`' => {
                    out.push(Segment::Code(&tail[..i]));
                    rest = &tail[i + 1..];
                }
                _ => {
                    out.push(Segment::Prose("`"));
                    rest = tail;
                }
            }
        } else {
            let end = rest.find('`').unwrap_or(rest.len());
            out.push(Segment::Prose(&rest[..end]));
            rest = &rest[end..];
        }
    }
    out
}

enum Event {
    Path(String),
    Type(String),
    Item(Declared),
}

fn classify(span: &str) -> Option<Event> {
    let text = span.trim().trim_end_matches([';', ',', '{']).trim();
    if PATH_SPAN.is_match(text) {
        return Some(Event::Path(text.replace('\\', "/")));
    }
    if let Some(caps) = FN_SPEC.captures(text) {
        syn::parse_str::<syn::Signature>(&caps[1]).ok()?;
        return Some(Event::Item(Declared {
            kind: "fn".into(),
            name: caps[2].to_owned(),
            text: text.to_owned(),
            file: None,
            owner: None,
        }));
    }
    if let Some(caps) = FIELD_SPEC.captures(text) {
        syn::parse_str::<syn::Type>(&caps[2]).ok()?;
        return Some(Event::Item(Declared {
            kind: "field".into(),
            name: caps[1].to_owned(),
            text: text.to_owned(),
            file: None,
            owner: None,
        }));
    }
    TYPE_SPAN.is_match(text).then(|| Event::Type(text.to_owned()))
}

/// What a sentence tells about each item in it: a function belongs to the Rust file named
/// before it (or, failing that, after it); the type named before an item is the type it
/// belongs to (a field's struct; a function's impl, when it is not a free function).
fn finish(events: &mut Vec<Event>, out: &mut Vec<Declared>) {
    for (i, event) in events.iter().enumerate() {
        let Event::Item(item) = event else { continue };
        let mut item = item.clone();
        let before = events[..i].iter().rev();
        if item.kind == "fn" {
            let path = |e: &Event| if let Event::Path(p) = e { Some(p.clone()) } else { None };
            item.file = before.clone().find_map(path).or_else(|| events[i + 1..].iter().find_map(path));
        }
        item.owner = before.into_iter().find_map(|e| if let Event::Type(t) = e { Some(t.clone()) } else { None });
        if !out.iter().any(|o| o.kind == item.kind && o.name == item.name) {
            out.push(item);
        }
    }
    events.clear();
}

/// The `pub fn` and `pub` field specs written in code formatting in `request`.
pub fn parse(request: &str) -> Vec<Declared> {
    let _release = ReleaseSpans;
    let mut out = Vec::new();
    let mut events: Vec<Event> = Vec::new();
    // A sentence ends at a boundary, but only once something else follows: a fenced block
    // after the line that introduces it still belongs to that sentence.
    let mut boundary = false;
    for segment in segments(request) {
        match segment {
            Segment::Fence(body) => {
                boundary = false;
                events.extend(body.lines().filter_map(classify));
            }
            Segment::Code(span) => {
                if std::mem::take(&mut boundary) {
                    finish(&mut events, &mut out);
                }
                events.extend(classify(span));
            }
            Segment::Prose(text) => {
                let chars: Vec<char> = text.chars().collect();
                for (i, &c) in chars.iter().enumerate() {
                    let ends = matches!(c, '。' | '；' | ';' | '！' | '？' | '!' | '?' | '\n')
                        || (c == '.' && chars.get(i + 1).is_none_or(|n| n.is_whitespace()));
                    if ends {
                        boundary = true;
                    } else if !c.is_whitespace() && std::mem::take(&mut boundary) {
                        finish(&mut events, &mut out);
                    }
                }
            }
        }
    }
    finish(&mut events, &mut out);
    out
}

/// Rust sources under `root` (skipping hidden and build directories).
fn rust_files(root: &Path) -> Vec<PathBuf> {
    files_with(root, &["rs"])
}

/// Files under `root` with one of the extensions (skipping hidden and build directories),
/// in path order.
pub(crate) fn files_with(root: &Path, extensions: &[&str]) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut stack = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = std::fs::read_dir(&dir) else { continue };
        for entry in entries.flatten() {
            let Ok(kind) = entry.file_type() else { continue };
            let name = entry.file_name().to_string_lossy().into_owned();
            if kind.is_dir() {
                if !name.starts_with('.') && !matches!(name.as_str(), "target" | "node_modules") {
                    stack.push(entry.path());
                }
            } else if kind.is_file()
                && name.rsplit_once('.').is_some_and(|(_, ext)| extensions.contains(&ext))
                && entry.metadata().is_ok_and(|m| m.len() <= MAX_FILE_BYTES)
            {
                out.push(entry.path());
            }
        }
        if out.len() >= MAX_FILES {
            break;
        }
    }
    out.sort();
    out
}

fn mention_pattern(item: &Declared) -> Option<Regex> {
    let name = regex::escape(&item.name);
    let pattern = if item.kind == "fn" { format!(r"\bfn\s+{name}\b") } else { format!(r"\b{name}\s*:") };
    Regex::new(&pattern).ok()
}

/// The items of `request` that do not appear anywhere in the sources of `root`: only a
/// name that is new needs to be created; one that exists is context. A file hint is
/// resolved to the one existing file whose path ends with it (the request says `ui.rs`,
/// the file is `src/app/ui.rs`; ambiguous: look everywhere), and a type is kept as the
/// owner only when the project defines it.
pub fn from_request(request: &str, root: &Path) -> Vec<Declared> {
    let mut pending: Vec<(Declared, Option<Regex>)> =
        parse(request).into_iter().map(|item| { let re = mention_pattern(&item); (item, re) }).collect();
    if pending.is_empty() {
        return Vec::new();
    }
    // Rust syntax in the request of a project without Rust sources is a description of
    // something else (a port, an example), not an interface to create here.
    let files = rust_files(root);
    if files.is_empty() {
        return Vec::new();
    }
    let owners: Vec<(String, Regex)> = pending
        .iter()
        .filter_map(|(item, _)| item.owner.clone())
        .collect::<std::collections::BTreeSet<_>>()
        .into_iter()
        .filter_map(|o| Regex::new(&format!(r"\b(?:struct|enum|trait)\s+{}\b", regex::escape(&o))).ok().map(|re| (o, re)))
        .collect();
    let mut defined = std::collections::BTreeSet::new();
    for path in &files {
        let Ok(source) = std::fs::read_to_string(path) else { continue };
        pending.retain(|(_, re)| !re.as_ref().is_some_and(|re| re.is_match(&source)));
        defined.extend(owners.iter().filter(|(_, re)| re.is_match(&source)).map(|(o, _)| o.clone()));
        if pending.is_empty() {
            break;
        }
    }
    let rels: Vec<String> = files.iter().map(|p| rel(root, p)).collect();
    pending
        .into_iter()
        .map(|(mut item, _)| {
            item.owner = item.owner.filter(|o| defined.contains(o));
            item.file = item.file.and_then(|hint| resolve_hint(root, &rels, &hint));
            item
        })
        .collect()
}

fn resolve_hint(root: &Path, rels: &[String], hint: &str) -> Option<String> {
    let hint = hint.trim_start_matches("./");
    if root.join(hint).is_file() {
        return Some(hint.to_owned());
    }
    let suffix = format!("/{hint}");
    let mut matches = rels.iter().filter(|r| r.ends_with(&suffix));
    match (matches.next(), matches.next()) {
        (Some(one), None) => Some(one.clone()),
        // A file the task creates.
        (None, _) => Some(hint.to_owned()),
        // Ambiguous: look everywhere.
        _ => None,
    }
}

fn norm_type(tokens: &str) -> String {
    let compact: String = tokens.split_whitespace().collect();
    PATH_PREFIX.replace_all(&compact, "").into_owned()
}

fn tidy(tokens: &str) -> String {
    tokens
        .replace(" (", "(")
        .replace("( ", "(")
        .replace(" )", ")")
        .replace(" ,", ",")
        .replace(" :", ":")
        .replace("& ", "&")
        .replace(" < ", "<")
        .replace(" <", "<")
        .replace("< ", "<")
        .replace(" >", ">")
}

/// Receiver and parameter types: what a caller has to match (names and the return type
/// are left out).
fn shape(sig: &syn::Signature) -> (String, Vec<String>) {
    let mut receiver = String::new();
    let mut params = Vec::new();
    for arg in &sig.inputs {
        match arg {
            syn::FnArg::Receiver(r) => receiver = norm_type(&r.to_token_stream().to_string()),
            syn::FnArg::Typed(t) => params.push(norm_type(&t.ty.to_token_stream().to_string())),
        }
    }
    (receiver, params)
}

/// Where a function is defined, which decides how a caller names it: a free function at
/// the top of a file is `module::name`; one in an impl or a trait needs its type.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Place {
    Free,
    Impl,
    Trait,
}

struct Found {
    public: bool,
    sig: syn::Signature,
    line: usize,
    place: Place,
    owner: String,
}

fn is_test_module(attrs: &[syn::Attribute]) -> bool {
    attrs.iter().any(|a| a.to_token_stream().to_string().replace(' ', "") == "#[cfg(test)]")
}

/// Candidates for `name`: free functions only at the top of the file (one in a nested
/// module is not what `file::name` calls), methods anywhere, test modules never.
fn functions_named(items: &[Item], name: &str, nested: bool, out: &mut Vec<Found>) {
    let public = |vis: &Visibility| matches!(vis, Visibility::Public(_));
    let line = |sig: &syn::Signature| sig.ident.span().start().line;
    for item in items {
        match item {
            Item::Fn(f) if f.sig.ident == name && !nested => out.push(Found {
                public: public(&f.vis),
                sig: f.sig.clone(),
                line: line(&f.sig),
                place: Place::Free,
                owner: String::new(),
            }),
            Item::Impl(imp) => {
                let owner = match &*imp.self_ty {
                    syn::Type::Path(p) => p.path.segments.last().map(|s| s.ident.to_string()).unwrap_or_default(),
                    _ => String::new(),
                };
                for member in &imp.items {
                    if let ImplItem::Fn(f) = member
                        && f.sig.ident == name
                    {
                        out.push(Found {
                            public: imp.trait_.is_some() || public(&f.vis),
                            sig: f.sig.clone(),
                            line: line(&f.sig),
                            place: Place::Impl,
                            owner: owner.clone(),
                        });
                    }
                }
            }
            Item::Trait(tr) => {
                for member in &tr.items {
                    if let TraitItem::Fn(f) = member
                        && f.sig.ident == name
                    {
                        out.push(Found {
                            public: true,
                            sig: f.sig.clone(),
                            line: line(&f.sig),
                            place: Place::Trait,
                            owner: tr.ident.to_string(),
                        });
                    }
                }
            }
            Item::Mod(m) if !is_test_module(&m.attrs) => {
                if let Some((_, inner)) = &m.content {
                    functions_named(inner, name, true, out);
                }
            }
            _ => {}
        }
    }
}

fn rel(root: &Path, path: &Path) -> String {
    path.strip_prefix(root).unwrap_or(path).to_string_lossy().replace('\\', "/")
}

fn check_fn(item: &Declared, root: &Path) -> Option<String> {
    let caps = FN_SPEC.captures(&item.text)?;
    let want = shape(&syn::parse_str::<syn::Signature>(&caps[1]).ok()?);
    let needs_public = item.text.starts_with("pub") && !item.text.starts_with("pub(");
    // A receiver or `Self` makes it a method. Without either it is a free function, unless
    // the sentence names a type of the project: then an associated function is as likely.
    let method = !want.0.is_empty() || item.text.contains("Self");
    let place_ok = |place: Place| match place {
        Place::Free => !method,
        Place::Impl | Place::Trait => method || item.owner.is_some(),
    };
    let files = match &item.file {
        Some(file) => vec![root.join(file)],
        None => rust_files(root),
    };
    let mut mismatch = None;
    for path in files {
        let Ok(source) = std::fs::read_to_string(&path) else { continue };
        if !source.contains(&format!("fn {}", item.name)) {
            continue;
        }
        let Ok(file) = syn::parse_file(&source) else { continue };
        let mut found = Vec::new();
        functions_named(&file.items, &item.name, false, &mut found);
        for f in found {
            if shape(&f.sig) == want && (f.public || !needs_public) && place_ok(f.place) {
                return None;
            }
            mismatch.get_or_insert_with(|| {
                let vis = if f.public { "pub " } else { "" };
                let note = match f.place {
                    Place::Free if method => ", a free function, but the task names a method".to_owned(),
                    Place::Impl | Place::Trait if !place_ok(f.place) => {
                        format!(", in `{}`, but the task names a free function", f.owner)
                    }
                    _ => String::new(),
                };
                format!(
                    "found `{vis}{}` at {}:{}{note}",
                    tidy(&f.sig.to_token_stream().to_string()),
                    rel(root, &path),
                    f.line
                )
            });
        }
    }
    let task = format!("The task names `{}`", item.text);
    Some(match (mismatch, &item.file) {
        (Some(found), _) => format!("{task}, but {found}. Make it match the task."),
        (None, Some(file)) => format!("{task} in {file}, but no `fn {}` exists there. Add it exactly as named.", item.name),
        (None, None) => format!("{task}, but no `fn {}` exists. Add it exactly as named.", item.name),
    })
}

fn structs_with_field(items: &[Item], item: &Declared, out: &mut Vec<(String, bool, String, usize)>) {
    for entry in items {
        match entry {
            Item::Struct(s) if item.owner.as_deref().is_none_or(|owner| s.ident == owner) => {
                if let syn::Fields::Named(fields) = &s.fields {
                    for field in &fields.named {
                        if field.ident.as_ref().is_some_and(|i| *i == item.name) {
                            out.push((
                                s.ident.to_string(),
                                matches!(field.vis, Visibility::Public(_)),
                                norm_type(&field.ty.to_token_stream().to_string()),
                                field.ident.as_ref().map_or(0, |i| i.span().start().line),
                            ));
                        }
                    }
                }
            }
            Item::Mod(m) => {
                if let Some((_, inner)) = &m.content {
                    structs_with_field(inner, item, out);
                }
            }
            _ => {}
        }
    }
}

fn check_field(item: &Declared, root: &Path) -> Option<String> {
    // The parsed type: a trailing comment in the request is not part of it.
    let ty: syn::Type = syn::parse_str(&FIELD_SPEC.captures(&item.text)?[2]).ok()?;
    let want = norm_type(&ty.to_token_stream().to_string());
    let mut mismatch = None;
    for path in rust_files(root) {
        let Ok(source) = std::fs::read_to_string(&path) else { continue };
        if !source.contains(item.name.as_str()) {
            continue;
        }
        let Ok(file) = syn::parse_file(&source) else { continue };
        let mut found = Vec::new();
        structs_with_field(&file.items, item, &mut found);
        for (owner, public, ty, line) in found {
            if public && ty == want {
                return None;
            }
            mismatch.get_or_insert_with(|| {
                format!("found {}`{}: {ty}` in struct {owner} at {}:{line}", if public { "" } else { "a private field " }, item.name, rel(root, &path))
            });
        }
    }
    let task = format!("The task names `{}`", item.text);
    Some(match (mismatch, &item.owner) {
        (Some(found), _) => format!("{task}, but {found}. Make it match the task."),
        (None, Some(owner)) => format!("{task} on `{owner}`, but no such field exists. Add it exactly as named."),
        (None, None) => format!("{task}, but no such field exists. Add it exactly as named."),
    })
}

/// The declared items that are not there as named, each with what to fix.
pub fn unmet(declared: &[Declared], root: &Path) -> Vec<(Declared, String)> {
    let _release = ReleaseSpans;
    declared
        .iter()
        .filter_map(|item| {
            let problem = match item.kind.as_str() {
                "fn" => check_fn(item, root),
                "field" => check_field(item, root),
                _ => None,
            };
            problem.map(|p| (item.clone(), p))
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn names(items: &[Declared]) -> Vec<String> {
        items.iter().map(|i| format!("{} {} file={:?} owner={:?}", i.kind, i.name, i.file, i.owner)).collect()
    }

    #[test]
    fn a_function_and_a_field_are_read_from_the_sentences_that_name_them() {
        // The implementation paragraph of the eval task cove-live-output.
        let text = "- 它只影响显示，所以项目里的 `.cove.json` 即使未受信任也可以设置它。\n\n实现上：`Settings` 增加公开字段 `pub live_output: bool`；`src/app/ui.rs` 提供 `pub fn set_live_output(live: bool)`，启动时和重新加载设置时调用它。";
        assert_eq!(
            names(&parse(text)),
            [
                "field live_output file=None owner=Some(\"Settings\")",
                "fn set_live_output file=Some(\"src/app/ui.rs\") owner=None",
            ]
        );
    }

    #[test]
    fn a_fenced_signature_belongs_to_the_sentence_before_it() {
        // From the eval task cove-model-next.
        let text = "实现要求：在 `src/model/routing.rs` 的 `ModelRouter` 上加公开方法\n\n```rust\npub fn pin_next_task(&self, which: &str) -> std::result::Result<String, String>\n```\n";
        assert_eq!(names(&parse(text)), ["fn pin_next_task file=Some(\"src/model/routing.rs\") owner=Some(\"ModelRouter\")"]);
    }

    #[test]
    fn a_path_after_the_function_is_used_when_none_comes_before() {
        let text = "Make `answer()` return 2 and add `pub fn scaled(factor: u32) -> u32` to `src/lib.rs`.";
        assert_eq!(names(&parse(text)), ["fn scaled file=Some(\"src/lib.rs\") owner=None"]);
    }

    #[test]
    fn prose_private_functions_and_other_code_are_not_declarations() {
        let text = "Rename `show_reasoning`, call `fn helper()` and print `AgentEvent::Output`; `pub fn broken(` stays as is.";
        assert!(parse(text).is_empty());
    }

    #[test]
    fn only_names_that_do_not_exist_yet_are_kept() {
        let dir = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(dir.path().join("src")).unwrap();
        std::fs::write(dir.path().join("src/lib.rs"), "pub fn old() {}\npub struct S { pub kept: u8 }\n").unwrap();
        let text = "Change `pub fn old()` and add `pub fn new_one(x: u8)` and `pub kept: u8` and `pub added: bool`.";
        assert_eq!(names(&from_request(text, dir.path())), ["fn new_one file=None owner=None", "field added file=None owner=None"]);
    }

    #[test]
    fn a_project_without_rust_sources_declares_nothing() {
        let dir = tempfile::tempdir().unwrap();
        std::fs::write(dir.path().join("app.py"), "def f(): pass\n").unwrap();
        assert!(from_request("Port `pub fn scaled(x: u8)` to Python.", dir.path()).is_empty());
    }

    fn workspace(source: &str) -> tempfile::TempDir {
        let dir = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(dir.path().join("src")).unwrap();
        std::fs::write(dir.path().join("src/ui.rs"), source).unwrap();
        dir
    }

    fn problems(text: &str, source: &str) -> Vec<String> {
        let dir = workspace(source);
        unmet(&parse(text), dir.path()).into_iter().map(|(_, p)| p).collect()
    }

    #[test]
    fn a_loose_file_name_resolves_to_the_one_file_that_ends_with_it() {
        let dir = tempfile::tempdir().unwrap();
        for file in ["src/app/ui.rs", "src/other/mod.rs"] {
            std::fs::create_dir_all(dir.path().join(file).parent().unwrap()).unwrap();
            std::fs::write(dir.path().join(file), "pub fn old() {}\n").unwrap();
        }
        let text = "Add `pub fn set_live_output(live: bool)` to `ui.rs`.";
        assert_eq!(names(&from_request(text, dir.path())), ["fn set_live_output file=Some(\"src/app/ui.rs\") owner=None"]);
        // The task's function is then found in that file, whatever way the request spelled it.
        std::fs::write(dir.path().join("src/app/ui.rs"), "pub fn set_live_output(live: bool) {}\n").unwrap();
        assert!(unmet(&from_request("Add `pub fn set_live_output(live: bool)` to `ui.rs`.", dir.path()), dir.path()).is_empty());
        // Two files end with the name: look everywhere. A file the task creates keeps its name.
        std::fs::write(dir.path().join("src/app/ui.rs"), "pub fn old() {}\n").unwrap();
        std::fs::create_dir_all(dir.path().join("src/cli")).unwrap();
        std::fs::write(dir.path().join("src/cli/ui.rs"), "pub fn older() {}\n").unwrap();
        assert_eq!(names(&from_request(text, dir.path())), ["fn set_live_output file=None owner=None"]);
        assert_eq!(
            names(&from_request("Add `pub fn extra()` to `src/new.rs`.", dir.path())),
            ["fn extra file=Some(\"src/new.rs\") owner=None"]
        );
    }

    #[test]
    fn an_owner_is_kept_only_when_the_project_defines_it() {
        let dir = workspace("pub struct Settings { pub a: u8 }\n");
        let text = "In `Config`, defaulting to `None`, `Settings` gets `pub live_output: bool`.";
        assert_eq!(names(&from_request(text, dir.path())), ["field live_output file=None owner=Some(\"Settings\")"]);
        let text = "Defaulting to `None`, add `pub live_output: bool`.";
        assert_eq!(names(&from_request(text, dir.path())), ["field live_output file=None owner=None"]);
    }

    #[test]
    fn a_free_function_is_not_met_by_a_method_a_nested_function_or_a_test_helper() {
        let free = "`src/ui.rs` provides `pub fn set_live_output(live: bool)`.";
        assert_eq!(
            problems(free, "pub struct Console;\nimpl Console { pub fn set_live_output(live: bool) {} }\n"),
            ["The task names `pub fn set_live_output(live: bool)`, but found `pub fn set_live_output(live: bool)` at src/ui.rs:2, in `Console`, but the task names a free function. Make it match the task."]
        );
        let missing = ["The task names `pub fn set_live_output(live: bool)` in src/ui.rs, but no `fn set_live_output` exists there. Add it exactly as named."];
        assert_eq!(problems(free, "mod inner { pub fn set_live_output(live: bool) {} }\n"), missing);
        assert_eq!(problems(free, "#[cfg(test)]\nmod tests { pub fn set_live_output(live: bool) {} }\n"), missing);
        // A method: the receiver or `Self` says so, and a free function does not meet it.
        assert_eq!(
            problems("Add `pub fn new() -> Self` to `src/ui.rs`.", "pub fn new() -> u8 { 0 }\n"),
            ["The task names `pub fn new() -> Self`, but found `pub fn new() -> u8` at src/ui.rs:1, a free function, but the task names a method. Make it match the task."]
        );
        // The sentence names a type of the project: an associated function meets it as well.
        let dir = workspace("pub struct Router;\nimpl Router { pub fn from_config(cfg: u8) -> Router { Router } }\n");
        let items = parse("`Router` gets `pub fn from_config(cfg: u8) -> Router` in `src/ui.rs`.");
        assert!(unmet(&items, dir.path()).is_empty());
    }

    #[test]
    fn a_comment_after_a_field_type_is_not_part_of_the_type() {
        let text = "```rust\npub live_output: bool // default true\n```";
        assert!(problems(text, "pub struct S { pub live_output: bool }\n").is_empty());
    }

    #[test]
    fn a_function_must_match_in_the_named_file_in_visibility_and_parameter_types() {
        let text = "`src/ui.rs` provides `pub fn set_live_output(live: bool)`.";
        assert!(problems(text, "pub fn set_live_output(live: bool) {}\n").is_empty());
        // The return type and the parameter name are free; the type path is normalized.
        assert!(problems("`src/ui.rs` has `pub fn run(path: &std::path::Path) -> u8`.", "pub fn run(p: &Path) -> u32 { 0 }\n").is_empty());
        assert_eq!(
            problems(text, "\n\nfn set_live_output(live: bool) {}\n"),
            ["The task names `pub fn set_live_output(live: bool)`, but found `fn set_live_output(live: bool)` at src/ui.rs:3. Make it match the task."]
        );
        assert_eq!(
            problems(text, "pub fn set_live_output(live: i32) {}\n"),
            ["The task names `pub fn set_live_output(live: bool)`, but found `pub fn set_live_output(live: i32)` at src/ui.rs:1. Make it match the task."]
        );
        assert_eq!(
            problems(text, "pub fn other() {}\n"),
            ["The task names `pub fn set_live_output(live: bool)` in src/ui.rs, but no `fn set_live_output` exists there. Add it exactly as named."]
        );
    }

    #[test]
    fn a_method_needs_its_receiver_and_a_field_its_type_and_owner() {
        let method = "Add `pub fn pin(&self, which: &str) -> Result<String, String>` to `src/ui.rs`.";
        assert!(problems(method, "struct R;\nimpl R { pub fn pin(&self, which: &str) -> Result<String, String> { todo!() } }\n").is_empty());
        assert_eq!(problems(method, "struct R;\nimpl R { pub fn pin(which: &str) -> u8 { 0 } }\n").len(), 1);
        let field = "`Settings` gets `pub live_output: bool`.";
        assert!(problems(field, "pub struct Settings { pub live_output: bool }\n").is_empty());
        assert_eq!(
            problems(field, "pub struct Profile { pub live_output: bool }\npub struct Settings { live_output: Option<bool> }\n"),
            ["The task names `pub live_output: bool`, but found a private field `live_output: Option<bool>` in struct Settings at src/ui.rs:2. Make it match the task."]
        );
        assert_eq!(
            problems(field, "pub struct Profile { pub live_output: bool }\n"),
            ["The task names `pub live_output: bool` on `Settings`, but no such field exists. Add it exactly as named."]
        );
    }
}
