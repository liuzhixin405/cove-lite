//! Settings the request says work like an existing one (0003 §3.6).
//!
//! "`live_output` ... handled like `show_reasoning`" means the new key belongs in every
//! place the old one is wired: a profile merge, a list of safe keys, a reload path. A small
//! model wires the obvious places and forgets the rest (the final eval's live-output run
//! left `src/config/trust.rs` alone and failed its hidden test). The program can find those
//! places: they are the source files that mention the existing key. Once, at the end, it
//! lists where the new key is still missing; the model decides what applies.

use std::{path::Path, sync::LazyLock};

use cl_state::Analog;
use regex::Regex;

use crate::declared::{Segment, files_with, segments};

const CODE_EXTENSIONS: &[&str] = &[
    "rs", "py", "js", "jsx", "ts", "tsx", "go", "java", "kt", "c", "cc", "cpp", "h", "hpp", "cs", "rb", "php",
    "swift", "scala", "lua",
];
/// An existing key used in more files than this is too common to say anything.
const MAX_FILES: usize = 12;

static IDENT: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^[A-Za-z_][A-Za-z0-9_]{2,}$").unwrap());
static BEFORE_EN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)(?:\blike|\bsame as|\bsimilar to|\bjust as|\bmirror(?:s|ing)?|\bmodell?ed (?:on|after)|\bfollow(?:s|ing)? the pattern of|\bas (?:with|for))\s*$")
        .unwrap()
});
static BEFORE_ZH_STRONG: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?:参照|仿照|像)\s*$").unwrap());
static BEFORE_ZH_WEAK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?:和|跟|与|同)\s*$").unwrap());
static AFTER_ZH: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\s*(?:一样|相同|同样|那样|一致)").unwrap());

/// Whether `text` uses `name` as a whole word; the 1-based line of the first use.
pub(crate) fn mentions(text: &str, name: &str) -> Option<usize> {
    let word = |c: Option<char>| c.is_some_and(|c| c.is_alphanumeric() || c == '_');
    text.match_indices(name).find_map(|(at, _)| {
        let before = text[..at].chars().next_back();
        let after = text[at + name.len()..].chars().next();
        (!word(before) && !word(after)).then(|| text[..at].matches('\n').count() + 1)
    })
}

fn is_test_file(rel: &str) -> bool {
    let lower = rel.to_lowercase();
    let stem = lower.rsplit('/').next().unwrap_or("");
    lower.split('/').any(|part| matches!(part, "tests" | "test" | "__tests__" | "benches" | "examples"))
        || stem.starts_with("test_")
        || stem.contains("_test.")
        || stem.contains(".test.")
        || stem.contains("_tests.")
}

fn rel(root: &Path, path: &Path) -> String {
    path.strip_prefix(root).unwrap_or(path).to_string_lossy().replace('\\', "/")
}

/// `(new, like)` candidates read from the request: identifiers in code formatting, the
/// ones following a "like"/"一样" cue are the existing keys.
fn candidates(request: &str) -> (Vec<String>, Vec<String>) {
    let parts = segments(request);
    let (mut news, mut likes) = (Vec::new(), Vec::new());
    for (i, part) in parts.iter().enumerate() {
        let Segment::Code(span) = part else { continue };
        let name = span.trim();
        if !IDENT.is_match(name) || matches!(name.to_lowercase().as_str(), "true" | "false" | "null" | "none" | "nil" | "self" | "some" | "default") {
            continue;
        }
        let tail = |s: &str, n: usize| -> String { let c: Vec<char> = s.chars().collect(); c[c.len().saturating_sub(n)..].iter().collect() };
        let before = match i.checked_sub(1).and_then(|j| parts.get(j)) {
            Some(Segment::Prose(p)) => tail(p, 40),
            _ => String::new(),
        };
        let after = match parts.get(i + 1) {
            Some(Segment::Prose(p)) => p.chars().take(12).collect::<String>(),
            _ => String::new(),
        };
        let analog = BEFORE_EN.is_match(&before)
            || BEFORE_ZH_STRONG.is_match(&before)
            || (BEFORE_ZH_WEAK.is_match(&before) && AFTER_ZH.is_match(&after));
        let list = if analog { &mut likes } else { &mut news };
        if !list.iter().any(|n| n == name) {
            list.push(name.to_owned());
        }
    }
    news.retain(|n| !likes.contains(n));
    (news, likes)
}

/// The settings of `request` that work like an existing one: the new key (not in the
/// sources yet) and the files that use the existing key now.
pub fn from_request(request: &str, root: &Path) -> Vec<Analog> {
    let (news, likes) = candidates(request);
    if news.is_empty() || likes.is_empty() {
        return Vec::new();
    }
    let mut used_in: Vec<Vec<String>> = vec![Vec::new(); likes.len()];
    let mut seen_new = vec![false; news.len()];
    for path in files_with(root, CODE_EXTENSIONS) {
        let Ok(text) = std::fs::read_to_string(&path) else { continue };
        let file = rel(root, &path);
        for (i, like) in likes.iter().enumerate() {
            if !is_test_file(&file) && mentions(&text, like).is_some() {
                used_in[i].push(file.clone());
            }
        }
        for (i, new) in news.iter().enumerate() {
            seen_new[i] |= mentions(&text, new).is_some();
        }
    }
    let Some(new) = news.iter().zip(&seen_new).find_map(|(n, seen)| (!seen).then(|| n.clone())) else {
        return Vec::new();
    };
    likes
        .into_iter()
        .zip(used_in)
        .filter(|(_, files)| !files.is_empty() && files.len() <= MAX_FILES)
        .map(|(like, files)| Analog { new: new.clone(), like, files, nudged: false })
        .collect()
}

/// Where the existing key is used and the new one is not: `(file, line, text)` of the
/// first use of the existing key in each such file.
pub fn missing(analog: &Analog, root: &Path) -> Vec<(String, usize, String)> {
    analog
        .files
        .iter()
        .filter_map(|file| {
            let text = std::fs::read_to_string(root.join(file)).ok()?;
            if mentions(&text, &analog.new).is_some() {
                return None;
            }
            let line = mentions(&text, &analog.like)?;
            let shown = text.lines().nth(line - 1).unwrap_or("").trim();
            Some((file.clone(), line, shown.chars().take(120).collect()))
        })
        .collect()
}

/// The reminder for the model.
pub fn reminder(analog: &Analog, missing: &[(String, usize, String)]) -> String {
    let places: Vec<String> = missing.iter().map(|(file, line, text)| format!("  {file}:{line}: {text}")).collect();
    format!(
        "The task says `{}` works like `{}`, which is also used where `{}` does not appear yet:\n{}\nMirror it in the places the task needs (a registry, a list of allowed keys, a reload path ...), then call step_done; leave out a place that does not apply. This reminder is given once.",
        analog.new,
        analog.like,
        analog.new,
        places.join("\n")
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_new_key_and_the_key_it_works_like_are_read_from_the_request() {
        // The first bullets of the eval task cove-live-output.
        let text = "命令跑起来时，控制台会逐行直播输出。加一个配置项 `live_output`：\n\n- 布尔值，默认 `true`。\n- 可以写在配置文件顶层，也可以写在某个 profile 里（profile 里的值优先），和 `show_reasoning` 一样处理；不要再把它报成不支持的键。\n- 它只影响显示，所以项目里的 `.cove.json` 即使未受信任也可以设置它。";
        assert_eq!(candidates(text), (vec!["live_output".to_owned()], vec!["show_reasoning".to_owned()]));
        let english = "Add a setting `quiet_mode`; handle it like `show_reasoning` and the same as `max_turns`.";
        assert_eq!(candidates(english), (vec!["quiet_mode".to_owned()], vec!["show_reasoning".to_owned(), "max_turns".to_owned()]));
        // "和 ... 一起" is not an analogy, and a key after plain "and" is not one either.
        assert_eq!(candidates("`alpha` 和 `beta` 一起使用，and `gamma`").1, Vec::<String>::new());
    }

    fn workspace() -> tempfile::TempDir {
        let dir = tempfile::tempdir().unwrap();
        for (file, text) in [
            ("src/config.rs", "struct Profile {\n    show_reasoning: bool,\n}\n"),
            ("src/trust.rs", "const SAFE: &[&str] = &[\n    \"show_reasoning\",\n];\n"),
            ("src/ui.rs", "fn set_show_reasoning(on: bool) {}\n"),
            ("tests/other.rs", "fn t() { let show_reasoning = 1; }\n"),
        ] {
            std::fs::create_dir_all(dir.path().join(file).parent().unwrap()).unwrap();
            std::fs::write(dir.path().join(file), text).unwrap();
        }
        dir
    }

    #[test]
    fn the_files_using_the_existing_key_are_remembered_and_the_unmirrored_ones_found() {
        let dir = workspace();
        let request = "Add `live_output`, handled like `show_reasoning`.";
        let analogs = from_request(request, dir.path());
        // Whole words only (`set_show_reasoning` is another name), and no test files.
        assert_eq!(
            analogs,
            [Analog {
                new: "live_output".into(),
                like: "show_reasoning".into(),
                files: vec!["src/config.rs".into(), "src/trust.rs".into()],
                nudged: false,
            }]
        );
        std::fs::write(dir.path().join("src/config.rs"), "struct Profile {\n    show_reasoning: bool,\n    live_output: bool,\n}\n").unwrap();
        let missing = missing(&analogs[0], dir.path());
        assert_eq!(missing, [("src/trust.rs".to_owned(), 2, "\"show_reasoning\",".to_owned())]);
        let text = reminder(&analogs[0], &missing);
        assert!(text.contains("`live_output` works like `show_reasoning`") && text.contains("src/trust.rs:2: \"show_reasoning\","), "{text}");
    }

    #[test]
    fn a_key_that_already_exists_or_is_too_common_is_no_analogy() {
        let dir = workspace();
        // `show_reasoning` itself is not new; nothing new is named.
        assert!(from_request("Rename `show_reasoning`, handled like `show_reasoning`.", dir.path()).is_empty());
        // The new key already exists somewhere.
        assert!(from_request("Add `Profile`, handled like `show_reasoning`.", dir.path()).is_empty());
    }
}
