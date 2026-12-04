// Copied from cove src/tools/repomap.rs @ c1af460. Removed: the process-wide `PARSED`
// cache and the threaded `parse_all` (replaced by the per-workspace [`RepoMap`] with
// content-hash refresh, 0005 §10), `query`/`query_with` term filtering and related-file
// expansion, the overlay `contents`, `Index` (cove's change-impact list) and
// cancellation of the parse. Changed: rendering is limited by a token budget through a
// cost function instead of bytes, with Chinese notes.

//! Repository map (0005 §10): definitions per source file found by regular expressions
//! (Rust, Go, Python, TS/JS, C#, Java), files ranked by PageRank over cross-file
//! references, rendered within a token budget.
//!
//! [`RepoMap::refresh`] updates incrementally: modification time and size pick the
//! candidates (plus files modified so recently that the clock may not have moved), the
//! content hash confirms a real change, deleted files drop out, and a renamed file
//! reuses its parse by hash. [`RepoMap::refresh_files`] re-reads files this task edited.

use std::{
    collections::{BTreeMap, HashMap, HashSet},
    path::Path,
    sync::{Arc, LazyLock},
    time::{Duration, SystemTime},
};

use regex::Regex;

use crate::{CostFn, content_hash};

const FILE_LIMIT: u64 = 1024 * 1024;
const MAX_FILES: usize = 5000;
/// Names defined in more files than this are too generic to link files (new, main, run).
const COMMON_NAME_FILES: usize = 8;
const SYMBOLS_PER_FILE: usize = 30;
/// Files whose modification time is this close to the last scan are hashed even when
/// time and size look unchanged: the file system clock may be too coarse to show a
/// change made right after the scan.
const RACY_WINDOW: Duration = Duration::from_secs(2);

pub const LANGUAGES: &str = "Rust, Go, Python, TypeScript/JavaScript, C#, Java (.rs .go .py .ts .tsx .js .jsx .mjs .cjs .cs .java)";

#[derive(Clone, Copy, PartialEq, Eq)]
enum Language {
    Rust,
    Go,
    Python,
    Script,
    CSharp,
    Java,
}

fn language(path: &Path) -> Option<Language> {
    Some(match path.extension()?.to_str()? {
        "rs" => Language::Rust,
        "go" => Language::Go,
        "py" => Language::Python,
        "ts" | "tsx" | "js" | "jsx" | "mjs" | "cjs" => Language::Script,
        "cs" => Language::CSharp,
        "java" => Language::Java,
        _ => return None,
    })
}

/// One definition.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Symbol {
    pub name: String,
    pub kind: &'static str,
    pub line: usize,
    pub signature: String,
}

struct Rule {
    regex: Regex,
    kind: &'static str,
    /// Capture group holding the name.
    group: usize,
}

fn rule(pattern: &str, kind: &'static str, group: usize) -> Rule {
    Rule {
        regex: Regex::new(pattern).unwrap(),
        kind,
        group,
    }
}

static RUST: LazyLock<Vec<Rule>> = LazyLock::new(|| {
    let vis = r"^\s*(?:pub(?:\([^)]*\))?\s+)?";
    vec![
        rule(
            &format!(r#"{vis}(?:(?:const|async|unsafe|extern\s+"[^"]*")\s+)*fn\s+([A-Za-z_]\w*)"#),
            "fn",
            1,
        ),
        rule(&format!(r"{vis}struct\s+([A-Za-z_]\w*)"), "struct", 1),
        rule(&format!(r"{vis}enum\s+([A-Za-z_]\w*)"), "enum", 1),
        rule(
            &format!(r"{vis}(?:unsafe\s+)?trait\s+([A-Za-z_]\w*)"),
            "trait",
            1,
        ),
        rule(&format!(r"{vis}type\s+([A-Za-z_]\w*)"), "type", 1),
        rule(&format!(r"{vis}mod\s+([A-Za-z_]\w*)\s*\{{"), "mod", 1),
        rule(
            &format!(r"{vis}(?:const|static)\s+([A-Z_][A-Z0-9_]*)\s*:"),
            "const",
            1,
        ),
        rule(r"^\s*macro_rules!\s*([A-Za-z_]\w*)", "macro", 1),
        rule(
            r"^\s*(?:unsafe\s+)?impl\b(?:<[^>]*>)?\s+(?:[\w:<>, ]+\s+for\s+)?([A-Za-z_]\w*)",
            "impl",
            1,
        ),
    ]
});

static GO: LazyLock<Vec<Rule>> = LazyLock::new(|| {
    vec![
        rule(r"^func\s+\([^)]*\)\s*([A-Za-z_]\w*)", "method", 1),
        rule(r"^func\s+([A-Za-z_]\w*)", "func", 1),
        rule(r"^type\s+([A-Za-z_]\w*)\s+interface\b", "interface", 1),
        rule(r"^type\s+([A-Za-z_]\w*)\s+struct\b", "struct", 1),
        rule(r"^type\s+([A-Za-z_]\w*)\b", "type", 1),
    ]
});

static PYTHON: LazyLock<Vec<Rule>> = LazyLock::new(|| {
    vec![
        rule(r"^\s*class\s+([A-Za-z_]\w*)", "class", 1),
        rule(r"^\s*(?:async\s+)?def\s+([A-Za-z_]\w*)", "def", 1),
    ]
});

static SCRIPT: LazyLock<Vec<Rule>> = LazyLock::new(|| {
    vec![
        rule(
            r"^\s*(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s*\*?\s*([A-Za-z_$][\w$]*)",
            "function",
            1,
        ),
        rule(
            r"^\s*(?:export\s+)?(?:default\s+)?(?:abstract\s+)?class\s+([A-Za-z_$][\w$]*)",
            "class",
            1,
        ),
        rule(
            r"^\s*(?:export\s+)?(?:declare\s+)?interface\s+([A-Za-z_$][\w$]*)",
            "interface",
            1,
        ),
        rule(
            r"^\s*(?:export\s+)?(?:declare\s+)?(?:const\s+)?enum\s+([A-Za-z_$][\w$]*)",
            "enum",
            1,
        ),
        rule(
            r"^\s*(?:export\s+)?type\s+([A-Za-z_$][\w$]*)\s*(?:<[^=]*>)?\s*=",
            "type",
            1,
        ),
        rule(
            r"^\s*export\s+(?:const|let|var)\s+([A-Za-z_$][\w$]*)",
            "const",
            1,
        ),
        rule(
            r"^\s+(?:(?:public|private|protected|static|async|readonly|override|get|set)\s+)*([A-Za-z_$][\w$]*)\s*(?:<[^>]*>)?\([^)]*\)\s*(?::\s*[^={]+)?\{\s*$",
            "method",
            1,
        ),
    ]
});

static C_FAMILY: LazyLock<Vec<Rule>> = LazyLock::new(|| {
    vec![
        rule(
            r"^\s*(?:(?:public|private|protected|internal|static|abstract|sealed|partial|final|readonly)\s+)*(class|interface|struct|enum|record)\s+([A-Za-z_]\w*)",
            "type",
            2,
        ),
        rule(
            r"^\s*(?:(?:public|private|protected|internal|static|virtual|override|abstract|async|final|sealed|synchronized|extern|unsafe|new)\s+)+[\w<>\[\],.?]+(?:\s*<[^>]*>)?\s+([A-Za-z_]\w*)\s*(?:<[^>]*>)?\([^;]*$",
            "method",
            1,
        ),
    ]
});

const KEYWORDS: &[&str] = &[
    "if",
    "for",
    "while",
    "switch",
    "catch",
    "return",
    "function",
    "constructor",
    "else",
    "do",
    "try",
    "with",
    "new",
    "typeof",
];

fn rules(language: Language) -> &'static [Rule] {
    match language {
        Language::Rust => &RUST,
        Language::Go => &GO,
        Language::Python => &PYTHON,
        Language::Script => &SCRIPT,
        Language::CSharp | Language::Java => &C_FAMILY,
    }
}

/// The definitions in `text`, a file at `path` (the extension picks the language).
pub fn symbols(path: &Path, text: &str) -> Vec<Symbol> {
    let Some(language) = language(path) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    for (index, line) in text.lines().enumerate() {
        if line.len() > 400 {
            continue;
        }
        for rule in rules(language) {
            let Some(caps) = rule.regex.captures(line) else {
                continue;
            };
            let name = &caps[rule.group];
            if KEYWORDS.contains(&name) {
                break;
            }
            let kind = if rule.kind == "type" && language != Language::Rust {
                caps.get(1)
                    .filter(|_| rule.group == 2)
                    .map_or(rule.kind, |kind| match kind.as_str() {
                        "class" => "class",
                        "interface" => "interface",
                        "struct" => "struct",
                        "enum" => "enum",
                        _ => "record",
                    })
            } else {
                rule.kind
            };
            let head = line.find('{').map_or(line, |brace| &line[..brace]);
            let mut signature = head.trim().to_owned();
            if signature.len() > 120 {
                let mut end = 117;
                while !signature.is_char_boundary(end) {
                    end -= 1;
                }
                signature.truncate(end);
                signature.push_str("...");
            }
            out.push(Symbol {
                name: name.to_owned(),
                kind,
                line: index + 1,
                signature,
            });
            break;
        }
    }
    out
}

/// What one source file contributes: its definitions and the names it uses.
#[derive(Debug)]
struct Parsed {
    symbols: Vec<Symbol>,
    identifiers: HashSet<String>,
}

static IDENTIFIER: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"[A-Za-z_][A-Za-z0-9_]{2,}").unwrap());

fn parse_text(relative: &Path, text: &str) -> Parsed {
    Parsed {
        symbols: symbols(relative, text),
        identifiers: IDENTIFIER
            .find_iter(text)
            .map(|found| found.as_str().to_owned())
            .collect(),
    }
}

/// Whether `path` is a source file the map reads (see [`LANGUAGES`]).
pub fn supported(path: &Path) -> bool {
    language(path).is_some()
}

#[derive(Debug)]
struct Entry {
    modified: Option<SystemTime>,
    size: u64,
    hash: String,
    parsed: Arc<Parsed>,
}

/// What one refresh did.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct RefreshStats {
    /// Source files seen.
    pub scanned: usize,
    /// Files read and hashed (new, or time/size changed, or racy).
    pub hashed: usize,
    /// Files parsed again because their content changed.
    pub reparsed: usize,
    /// Files dropped because they are gone.
    pub removed: usize,
}

/// The repository map of one workspace, refreshed incrementally.
#[derive(Debug, Default)]
pub struct RepoMap {
    /// By workspace-relative `/` path.
    files: BTreeMap<String, Entry>,
    last_scan: Option<SystemTime>,
    /// The scan stopped at [`MAX_FILES`] source files.
    truncated: bool,
}

impl RepoMap {
    pub fn new() -> Self {
        Self::default()
    }

    /// Number of files in the map.
    pub fn len(&self) -> usize {
        self.files.len()
    }

    pub fn is_empty(&self) -> bool {
        self.files.is_empty()
    }

    /// The definitions of `rel`, if it is in the map.
    pub fn symbols_of(&self, rel: &str) -> Option<&[Symbol]> {
        self.files
            .get(rel)
            .map(|entry| entry.parsed.symbols.as_slice())
    }

    /// Walks the workspace at `root` (honoring `.gitignore`) and brings the map up to
    /// date. Unchanged files are not read; renamed files reuse their parse.
    pub fn refresh(&mut self, root: &Path) -> RefreshStats {
        let scan_started = SystemTime::now();
        let mut stats = RefreshStats::default();
        let mut seen: HashSet<String> = HashSet::new();
        let mut by_hash: HashMap<String, Arc<Parsed>> = self
            .files
            .iter()
            .map(|(rel, entry)| (reuse_key(rel, &entry.hash), entry.parsed.clone()))
            .collect();
        self.truncated = false;
        for entry in crate::search::walk(root) {
            let Ok(entry) = entry else { continue };
            if !entry.file_type().is_some_and(|kind| kind.is_file()) || !supported(entry.path()) {
                continue;
            }
            let Ok(relative) = entry.path().strip_prefix(root) else {
                continue;
            };
            let rel = relative.to_string_lossy().replace('\\', "/");
            if seen.len() >= MAX_FILES {
                self.truncated = true;
                break;
            }
            let Ok(meta) = entry.metadata() else { continue };
            if meta.len() > FILE_LIMIT {
                continue;
            }
            seen.insert(rel.clone());
            stats.scanned += 1;
            let modified = meta.modified().ok();
            if let Some(old) = self.files.get(&rel)
                && old.modified == modified
                && old.size == meta.len()
                && !self.racy(modified)
            {
                continue;
            }
            self.update(
                &rel,
                entry.path(),
                modified,
                meta.len(),
                &mut by_hash,
                &mut stats,
            );
        }
        let before = self.files.len();
        self.files.retain(|rel, _| seen.contains(rel));
        stats.removed = before - self.files.len();
        self.last_scan = Some(scan_started);
        stats
    }

    /// Re-reads `rels` (workspace-relative) right after this task changed them; a file
    /// that is gone is dropped.
    pub fn refresh_files<S: AsRef<str>>(&mut self, root: &Path, rels: &[S]) -> RefreshStats {
        let mut stats = RefreshStats::default();
        let mut by_hash = HashMap::new();
        for rel in rels {
            let rel = rel.as_ref().replace('\\', "/");
            if !supported(Path::new(&rel)) {
                continue;
            }
            let path = root.join(&rel);
            match std::fs::metadata(&path) {
                Ok(meta) if meta.is_file() && meta.len() <= FILE_LIMIT => {
                    stats.scanned += 1;
                    self.update(
                        &rel,
                        &path,
                        meta.modified().ok(),
                        meta.len(),
                        &mut by_hash,
                        &mut stats,
                    );
                }
                _ => {
                    if self.files.remove(&rel).is_some() {
                        stats.removed += 1;
                    }
                }
            }
        }
        stats
    }

    fn racy(&self, modified: Option<SystemTime>) -> bool {
        match (modified, self.last_scan) {
            (Some(modified), Some(scan)) => modified + RACY_WINDOW >= scan,
            _ => true,
        }
    }

    fn update(
        &mut self,
        rel: &str,
        path: &Path,
        modified: Option<SystemTime>,
        size: u64,
        by_hash: &mut HashMap<String, Arc<Parsed>>,
        stats: &mut RefreshStats,
    ) {
        let Ok(bytes) = std::fs::read(path) else {
            return;
        };
        stats.hashed += 1;
        let hash = content_hash(&bytes);
        if let Some(old) = self.files.get_mut(rel)
            && old.hash == hash
        {
            old.modified = modified;
            old.size = size;
            return;
        }
        let key = reuse_key(rel, &hash);
        let parsed = match by_hash.get(&key) {
            // Same content and extension elsewhere (a rename or copy): reuse its parse.
            Some(parsed) => parsed.clone(),
            _ => {
                let Ok(text) = std::str::from_utf8(&bytes) else {
                    self.files.remove(rel);
                    return;
                };
                stats.reparsed += 1;
                let parsed = Arc::new(parse_text(Path::new(rel), text));
                by_hash.insert(key, parsed.clone());
                parsed
            }
        };
        self.files.insert(
            rel.to_owned(),
            Entry {
                modified,
                size,
                hash,
                parsed,
            },
        );
    }

    /// The map within `budget` tokens (as measured by `cost`): files by rank, each with
    /// its definitions; files that do not fit are counted in a closing note.
    pub fn render(&self, budget: usize, cost: CostFn<'_>) -> String {
        let files: Vec<(&String, &Entry)> = self.files.iter().collect();
        let ranks = rank(&files);
        let mut order: Vec<usize> = (0..files.len()).collect();
        order.sort_by(|a, b| {
            ranks[*b]
                .total_cmp(&ranks[*a])
                .then(files[*a].0.cmp(files[*b].0))
        });
        let more = |n: usize| format!("[还有 {n} 个文件未显示]\n");
        let stopped = if self.truncated {
            format!("[扫描在 {MAX_FILES} 个源文件处停止]\n")
        } else {
            String::new()
        };
        let reserve = cost(&more(files.len())) + cost(&stopped);
        let mut out = String::new();
        let mut used = 0;
        for (position, &index) in order.iter().enumerate() {
            let (path, entry) = files[index];
            let symbols = &entry.parsed.symbols;
            let mut block = format!("{path}\n");
            for symbol in symbols.iter().take(SYMBOLS_PER_FILE) {
                block.push_str(&format!("  {}: {}\n", symbol.line, symbol.signature));
            }
            if symbols.len() > SYMBOLS_PER_FILE {
                block.push_str(&format!(
                    "  …还有 {} 个定义\n",
                    symbols.len() - SYMBOLS_PER_FILE
                ));
            }
            let block_cost = cost(&block);
            if used + block_cost + reserve > budget {
                out.push_str(&more(order.len() - position));
                break;
            }
            used += block_cost;
            out.push_str(&block);
        }
        out.push_str(&stopped);
        out
    }
}

/// Parses are shared between files with the same content and extension.
fn reuse_key(rel: &str, hash: &str) -> String {
    let ext = Path::new(rel)
        .extension()
        .and_then(|ext| ext.to_str())
        .unwrap_or("");
    format!("{ext}:{hash}")
}

fn definitions<'a>(files: &[(&String, &'a Entry)]) -> HashMap<&'a str, Vec<usize>> {
    let mut defined: HashMap<&str, Vec<usize>> = HashMap::new();
    for (index, (_, entry)) in files.iter().enumerate() {
        for symbol in &entry.parsed.symbols {
            let slot = defined.entry(symbol.name.as_str()).or_default();
            if slot.last() != Some(&index) {
                slot.push(index);
            }
        }
    }
    defined.retain(|name, files| name.len() > 2 && files.len() <= COMMON_NAME_FILES);
    defined
}

/// PageRank over "file uses a name defined in another file" edges.
fn rank(files: &[(&String, &Entry)]) -> Vec<f64> {
    let count = files.len();
    if count == 0 {
        return Vec::new();
    }
    let defined = definitions(files);
    let mut edges: Vec<Vec<usize>> = vec![Vec::new(); count];
    for (index, (_, entry)) in files.iter().enumerate() {
        let mut targets = HashSet::new();
        for name in &entry.parsed.identifiers {
            for &target in defined.get(name.as_str()).into_iter().flatten() {
                if target != index {
                    targets.insert(target);
                }
            }
        }
        edges[index] = targets.into_iter().collect();
    }
    let damping = 0.85;
    let mut ranks = vec![1.0 / count as f64; count];
    for _ in 0..30 {
        let dangling: f64 = (0..count)
            .filter(|index| edges[*index].is_empty())
            .map(|index| ranks[index])
            .sum();
        let base = (1.0 - damping) / count as f64 + damping * dangling / count as f64;
        let mut next = vec![base; count];
        for (index, targets) in edges.iter().enumerate() {
            if targets.is_empty() {
                continue;
            }
            let share = damping * ranks[index] / targets.len() as f64;
            for &target in targets {
                next[target] += share;
            }
        }
        ranks = next;
    }
    ranks
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::testutil::{Fixture, chars};

    #[test]
    fn extracts_definitions_per_language() {
        let names = |path: &str, text: &str| {
            symbols(Path::new(path), text)
                .into_iter()
                .map(|symbol| format!("{}:{}:{}", symbol.kind, symbol.name, symbol.line))
                .collect::<Vec<_>>()
        };
        assert_eq!(
            names(
                "a.rs",
                "pub struct Agent {\n}\nimpl<T> Display for Agent {\n    pub async fn run(&self) {}\n}\nconst LIMIT: usize = 1;\n"
            ),
            [
                "struct:Agent:1",
                "impl:Agent:3",
                "fn:run:4",
                "const:LIMIT:6"
            ]
        );
        assert_eq!(
            names(
                "a.go",
                "func (s *Server) Start() error {\ntype Server struct {\nfunc main() {"
            ),
            ["method:Start:1", "struct:Server:2", "func:main:3"]
        );
        assert_eq!(
            names("a.py", "class Store:\n    async def load(self):\n"),
            ["class:Store:1", "def:load:2"]
        );
    }

    #[test]
    fn renders_ranked_within_budget_and_refreshes_incrementally() {
        let fx = Fixture::new();
        fx.write("src/core.rs", "pub fn shared_core() {}\n");
        fx.write("src/a.rs", "pub fn alpha() { shared_core(); }\n");
        fx.write("src/b.rs", "pub fn beta() { shared_core(); alpha(); }\n");
        fx.write("notes.txt", "shared_core");
        let mut map = RepoMap::new();
        let stats = map.refresh(fx.ws.root());
        assert_eq!((stats.scanned, stats.reparsed), (3, 3));
        let full = map.render(10_000, &chars);
        assert_eq!(
            full,
            "src/core.rs\n  1: pub fn shared_core()\nsrc/a.rs\n  1: pub fn alpha()\nsrc/b.rs\n  1: pub fn beta()\n"
        );
        let small = map.render(60, &chars);
        assert!(small.chars().count() <= 60, "{small}");
        assert!(small.starts_with("src/core.rs\n"));
        assert!(small.ends_with("个文件未显示]\n"), "{small}");

        // Second refresh right away: racy files are hashed but not reparsed.
        let stats = map.refresh(fx.ws.root());
        assert_eq!(stats.reparsed, 0);
        // Same size, new content: caught by the hash.
        fx.write("src/a.rs", "pub fn gamma() { shared_core(); }\n");
        let stats = map.refresh(fx.ws.root());
        assert_eq!(stats.reparsed, 1);
        assert_eq!(map.symbols_of("src/a.rs").unwrap()[0].name, "gamma");
        // Rename reuses the parse; deletion drops the entry.
        std::fs::rename(
            fx.dir.path().join("src/b.rs"),
            fx.dir.path().join("src/c.rs"),
        )
        .unwrap();
        let stats = map.refresh(fx.ws.root());
        assert_eq!((stats.removed, stats.reparsed), (1, 0));
        assert!(map.symbols_of("src/c.rs").is_some() && map.symbols_of("src/b.rs").is_none());
        std::fs::remove_file(fx.dir.path().join("src/c.rs")).unwrap();
        let stats = map.refresh_files(fx.ws.root(), &["src/c.rs"]);
        assert_eq!(stats.removed, 1);
        assert_eq!(map.len(), 2);
    }
}
