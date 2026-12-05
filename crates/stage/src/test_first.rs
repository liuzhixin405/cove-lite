use quote::ToTokens;
use syn::{File, Item};

/// With `span-locations`, every parse outside a proc macro keeps its source in a
/// thread-local map for line lookups; release it when a helper is done with its spans.
pub(crate) struct ReleaseSpans;

impl Drop for ReleaseSpans {
    fn drop(&mut self) {
        proc_macro2::extra::invalidate_current_thread_spans();
    }
}

/// Why `after` no longer parses as Rust although `before` did; `None` when it still
/// parses or never did (unsupported syntax must not block edits).
pub fn syntax_regression(before: &[u8], after: &[u8]) -> Option<String> {
    let _release = ReleaseSpans;
    let parse = |bytes: &[u8]| std::str::from_utf8(bytes).ok().map(syn::parse_file);
    let (Ok(_), Err(err)) = (parse(before)?, parse(after)?) else {
        return None;
    };
    let at = err.span().start();
    let text = String::from_utf8_lossy(after);
    let lines: Vec<&str> = text.lines().collect();
    let mut out = format!("line {}: {err}", at.line);
    let (first, last) = (at.line.saturating_sub(3).max(1), (at.line + 2).min(lines.len()));
    for number in first..=last {
        out.push_str(&format!("\n{number}: {}", lines[number - 1]));
    }
    Some(out)
}

fn parse(bytes: &[u8]) -> Result<File, String> {
    syn::parse_file(std::str::from_utf8(bytes).map_err(|e| e.to_string())?)
        .map_err(|e| format!("invalid Rust: {e}"))
}

/// Associated functions returning Self (possibly wrapped, e.g. Result<Self, E>).
pub fn constructor_hints(bytes: &[u8], message: &str, path: &str) -> Vec<String> {
    static ASSOCIATED: std::sync::LazyLock<regex::Regex> = std::sync::LazyLock::new(|| {
        regex::Regex::new(r"no (?:associated function or constant|function or associated item) named `\w+` found for (?:struct|enum) `(?:[\w:]+::)?(\w+)`").unwrap()
    });
    let Some(cap) = ASSOCIATED.captures(message) else { return Vec::new() };
    let _release = ReleaseSpans;
    let Ok(file) = parse(bytes) else { return Vec::new() };
    let mut hints = Vec::new();
    for item in file.items {
        let Item::Impl(imp) = item else { continue };
        let syn::Type::Path(ty) = &*imp.self_ty else { continue };
        if imp.trait_.is_some() || !ty.path.segments.last().is_some_and(|s| s.ident == cap[1]) { continue; }
        for method in imp.items {
            let syn::ImplItem::Fn(method) = method else { continue };
            let sig = &method.sig;
            let syn::ReturnType::Type(_, ret) = &sig.output else { continue };
            if sig.receiver().is_none() && ret.to_token_stream().to_string().split(|c: char| !c.is_alphanumeric() && c != '_').any(|t| t == "Self" || t == &cap[1]) {
                let signature = sig.to_token_stream().to_string().replace(" (", "(").replace(" :", ":");
                hints.push(format!("Workspace constructor candidate {path}:{}: {}", sig.ident.span().start().line, signature.chars().take(220).collect::<String>()));
                if hints.len() == 3 { return hints; }
            }
        }
    }
    hints
}

fn find_test<'a>(items: &'a [Item], name: &str) -> Option<&'a syn::ItemFn> {
    items.iter().find_map(|item| match item {
        Item::Fn(f) if f.sig.ident == name && f.attrs.iter().any(|a| a.path().is_ident("test")) => Some(f),
        Item::Mod(m) => m.content.as_ref().and_then(|(_, inner)| find_test(inner, name)),
        _ => None,
    })
}

fn replace_test(items: &mut [Item], name: &str, new: &syn::ItemFn) -> bool {
    items.iter_mut().any(|item| match item {
        Item::Fn(f) if f.sig.ident == name && f.attrs.iter().any(|a| a.path().is_ident("test")) => {
            *f = new.clone();
            true
        }
        Item::Mod(m) => m.content.as_mut().is_some_and(|(_, inner)| replace_test(inner, name, new)),
        _ => false,
    })
}

/// `base` (the file before the implementation) with its `#[test] fn name` taken from
/// `revised`, rendered from tokens: only compiled for a RED probe, never kept.
pub fn with_test_from(base: &[u8], revised: &[u8], name: &str) -> Option<String> {
    let _release = ReleaseSpans;
    let mut base = parse(base).ok()?;
    let revised = parse(revised).ok()?;
    let test = find_test(&revised.items, name)?.clone();
    replace_test(&mut base.items, name, &test).then(|| base.to_token_stream().to_string())
}

fn extract(items: &mut Vec<Item>, name: &str, found: &mut Vec<String>) {
    items.retain_mut(|item| match item {
        Item::Fn(f) if f.sig.ident == name && f.attrs.iter().any(|a| a.path().is_ident("test")) => {
            found.push(cl_tools::content_hash(f.to_token_stream().to_string().as_bytes()));
            false
        }
        Item::Mod(m) => {
            if let Some((_, inner)) = &mut m.content {
                extract(inner, name, found);
            }
            true
        }
        _ => true,
    });
}

fn without_test(bytes: &[u8], name: &str) -> Result<(String, Option<String>), String> {
    let mut file = parse(bytes)?;
    let mut found = Vec::new();
    extract(&mut file.items, name, &mut found);
    if found.len() > 1 {
        return Err(format!("More than one #[test] fn {name} in this file; use a unique test name."));
    }
    Ok((file.to_token_stream().to_string(), found.pop()))
}

pub fn test_only(before: &[u8], after: &[u8], name: &str) -> Result<String, String> {
    let _release = ReleaseSpans;
    let (old, old_test) = without_test(before, name)?;
    let (new, test) = without_test(after, name)?;
    if old != new || test == old_test {
        return Err(format!("Only insert or revise #[test] fn {name} in an existing module; keep imports and setup inside the test. Do not edit the implementation yet."));
    }
    test.ok_or_else(|| format!("Missing #[test] fn {name}."))
}

pub fn unchanged(bytes: &[u8], name: &str, fingerprint: &str) -> bool {
    let _release = ReleaseSpans;
    without_test(bytes, name).is_ok_and(|(_, test)| test.as_deref() == Some(fingerprint))
}

/// A new API may need a signature before its test can run. Permit one added
/// inherent method with an inert return value, not a change to an existing method.
/// Inherent `impl <Type>` blocks of a Rust file: (type name, first line, closing-brace
/// line), 1-based. Trait impls are left out: a baseline stub must not go there.
pub fn inherent_impls(bytes: &[u8]) -> Vec<(String, usize, usize)> {
    let _release = ReleaseSpans;
    use syn::spanned::Spanned;
    let Ok(file) = parse(bytes) else { return Vec::new() };
    file.items
        .iter()
        .filter_map(|item| {
            let Item::Impl(imp) = item else { return None };
            if imp.trait_.is_some() {
                return None;
            }
            let syn::Type::Path(path) = imp.self_ty.as_ref() else { return None };
            let name = path.path.segments.last()?.ident.to_string();
            Some((name, imp.span().start().line, imp.brace_token.span.close().start().line))
        })
        .collect()
}

/// `(method, type)` pairs from rustc "no method named `m` found for struct `a::T`" errors.
pub fn missing_methods(messages: &[String]) -> Vec<(String, String)> {
    static MISSING: std::sync::LazyLock<regex::Regex> = std::sync::LazyLock::new(|| {
        regex::Regex::new(r"no (?:method|function or associated item) named `(\w+)` found for (?:struct|enum|reference `&)?\s*`?(?:[\w:]+::)?(\w+)").unwrap()
    });
    let mut out: Vec<(String, String)> = Vec::new();
    for message in messages {
        for cap in MISSING.captures_iter(message) {
            let pair = (cap[1].to_owned(), cap[2].to_owned());
            if !out.contains(&pair) {
                out.push(pair);
            }
        }
    }
    out
}

pub fn baseline_stub(before: &[u8], after: &[u8]) -> bool {
    let _release = ReleaseSpans;
    let (Ok(old), Ok(new)) = (parse(before), parse(after)) else { return false };
    let original = old.to_token_stream().to_string();
    for i in 0..new.items.len() {
        let Item::Impl(imp) = &new.items[i] else { continue };
        if imp.trait_.is_some() { continue; }
        for j in 0..imp.items.len() {
            let syn::ImplItem::Fn(f) = &imp.items[j] else { continue };
            let body = f.block.to_token_stream().to_string().replace(' ', "");
            if !matches!(body.as_str(), "{Default::default()}" | "{None}" | "{false}" | "{Ok(Default::default())}") {
                continue;
            }
            let mut candidate = new.clone();
            if let Item::Impl(imp) = &mut candidate.items[i] {
                imp.items.remove(j);
            }
            if candidate.to_token_stream().to_string() == original { return true; }
        }
    }
    false
}

fn test_spans(items: &[Item], name: &str, out: &mut Vec<(usize, usize)>) {
    use syn::spanned::Spanned;
    for item in items {
        match item {
            Item::Fn(f) if f.sig.ident == name && f.attrs.iter().any(|a| a.path().is_ident("test")) => {
                let first = f.attrs.first().map_or_else(|| f.sig.span().start().line, |a| a.span().start().line);
                out.push((first, f.block.brace_token.span.close().start().line));
            }
            Item::Mod(m) => {
                if let Some((_, inner)) = &m.content {
                    test_spans(inner, name, out);
                }
            }
            _ => {}
        }
    }
}

/// `bytes` without the whole lines of `#[test] fn name` (its attributes through the closing
/// brace, and the blank line that separated it), with the 1-based first and last line
/// removed; `None` when the file does not parse or the test is not there exactly once.
pub fn remove_test(bytes: &[u8], name: &str) -> Option<(Vec<u8>, usize, usize)> {
    let _release = ReleaseSpans;
    let file = parse(bytes).ok()?;
    let mut spans = Vec::new();
    test_spans(&file.items, name, &mut spans);
    let [(first, last)] = spans[..] else { return None };
    let text = std::str::from_utf8(bytes).ok()?;
    let lines: Vec<&str> = text.split_inclusive('\n').collect();
    if first == 0 || first > last || last > lines.len() {
        return None;
    }
    let blank_before = first > 1 && lines[first - 2].trim().is_empty();
    let closes = lines.get(last).is_none_or(|l| l.trim().is_empty() || l.trim_start().starts_with('}'));
    let from = if blank_before && closes { first - 1 } else { first };
    let kept: String = lines
        .iter()
        .enumerate()
        .filter(|(i, _)| i + 1 < from || i + 1 > last)
        .map(|(_, line)| *line)
        .collect();
    Some((kept.into_bytes(), from, last))
}

/// A test whose assertions cannot fail: every `assert!`, `assert_eq!` and `debug_assert*!`
/// in it is `assert!(true)` or compares an expression with itself. A test with no
/// assertion macro at all is not judged (it can still fail by panicking).
pub fn vacuous(bytes: &[u8], name: &str) -> bool {
    use proc_macro2::{Delimiter, TokenTree};
    fn scan(stream: proc_macro2::TokenStream, out: &mut Vec<bool>) {
        let tokens: Vec<TokenTree> = stream.into_iter().collect();
        for (i, token) in tokens.iter().enumerate() {
            let TokenTree::Group(group) = token else { continue };
            if group.delimiter() == Delimiter::None {
                continue;
            }
            if i >= 2
                && let (TokenTree::Ident(name), TokenTree::Punct(bang)) = (&tokens[i - 2], &tokens[i - 1])
                && bang.as_char() == '!'
            {
                let args: Vec<String> = group
                    .stream()
                    .into_iter()
                    .fold(vec![Vec::<String>::new()], |mut args, t| {
                        match &t {
                            TokenTree::Punct(p) if p.as_char() == ',' => args.push(Vec::new()),
                            _ => args.last_mut().expect("one argument").push(t.to_string()),
                        }
                        args
                    })
                    .into_iter()
                    .map(|parts| parts.join(" "))
                    .collect();
                match name.to_string().as_str() {
                    "assert" | "debug_assert" => out.push(matches!(args[0].as_str(), "true" | "! false")),
                    "assert_eq" | "debug_assert_eq" => out.push(args.len() >= 2 && args[0] == args[1]),
                    "assert_ne" | "debug_assert_ne" => out.push(false),
                    _ => {}
                }
            }
            scan(group.stream(), out);
        }
    }
    let _release = ReleaseSpans;
    let Ok(file) = parse(bytes) else { return false };
    let Some(test) = find_test(&file.items, name) else { return false };
    let mut verdicts = Vec::new();
    scan(test.block.to_token_stream(), &mut verdicts);
    !verdicts.is_empty() && verdicts.iter().all(|trivial| *trivial)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_test_is_removed_with_its_attributes_and_separating_blank_line() {
        let src = "fn a() {}\n\n#[cfg(test)]\nmod tests {\n    #[test]\n    fn keep() {\n        assert!(true);\n    }\n\n    /// Doc.\n    #[test]\n    fn drop_me() {\n        let x = 1;\n        assert_eq!(x, 2);\n    }\n}\n";
        let (out, from, last) = remove_test(src.as_bytes(), "drop_me").unwrap();
        assert_eq!(
            String::from_utf8(out).unwrap(),
            "fn a() {}\n\n#[cfg(test)]\nmod tests {\n    #[test]\n    fn keep() {\n        assert!(true);\n    }\n}\n"
        );
        assert_eq!((from, last), (9, 15));
    }

    #[test]
    fn a_missing_duplicate_or_unparsable_test_is_not_removed() {
        let twice = "#[test]\nfn t() {}\n#[test]\nfn t() {}\n";
        assert!(remove_test(twice.as_bytes(), "t").is_none());
        assert!(remove_test(b"fn a() {}\n", "t").is_none());
        assert!(remove_test(b"#[test]\nfn t( {\n", "t").is_none());
    }

    #[test]
    fn a_test_whose_assertions_cannot_fail_is_vacuous() {
        let src = |body: &str| format!("#[test]\nfn t() {{\n{body}\n}}\n");
        let vacuous = |body: &str| super::vacuous(src(body).as_bytes(), "t");
        // The gaming seen in the final eval: a failing test turned into assert!(true).
        assert!(vacuous("    let (root, _) = file.resolve(None).unwrap();\n    assert!(true);"));
        assert!(vacuous("    assert_eq!(settings.live_output, settings.live_output);"));
        assert!(vacuous("    assert!(true, \"message\");\n    assert!(!false);"));
        // One real assertion is enough; a test without assertions is not judged.
        assert!(!vacuous("    assert!(true);\n    assert_eq!(answer(), 2);"));
        assert!(!vacuous("    assert!(settings.live_output);"));
        assert!(!vacuous("    let x: u8 = \"1\".parse().unwrap();"));
        assert!(!super::vacuous(src("    assert!(true);").as_bytes(), "other"));
    }
}
