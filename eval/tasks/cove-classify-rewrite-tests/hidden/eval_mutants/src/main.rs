//! Mutation judge for "write tests" eval tasks.
//!
//! Usage (run from the worktree root):
//!   cargo run --quiet --manifest-path eval_mutants/Cargo.toml -- <mutants dir> -- <test argv...>
//!
//! 1. Runs the test command on the untouched implementation: it must pass.
//! 2. For every `*.txt` file in <mutants dir> (sorted), applies the mutation, runs the test
//!    command and requires it to FAIL with a test failure ("test result: FAILED"), then
//!    restores the original file contents (also on errors).
//!
//! Exit code 0 only when the baseline passes and every mutant is killed.
//!
//! Mutant file format (one mutant per file, any number of blocks):
//!   # comment lines are ignored outside blocks
//!   file: src/path/to/file.rs
//!   @@ find
//!   <exact text, must occur exactly once in the file>
//!   @@ replace
//!   <replacement text>
//!   @@ end

use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
    process::{Command, ExitCode},
};

struct Block {
    file: PathBuf,
    find: String,
    replace: String,
}

fn parse(path: &Path) -> Result<Vec<Block>, String> {
    let text = fs::read_to_string(path).map_err(|e| format!("{}: {e}", path.display()))?;
    let text = text.replace("\r\n", "\n");
    let mut blocks = Vec::new();
    let mut file: Option<PathBuf> = None;
    let mut mode = 0; // 0 outside, 1 find, 2 replace
    let (mut find, mut replace) = (Vec::<&str>::new(), Vec::<&str>::new());
    for line in text.split('\n') {
        match (mode, line.trim_end()) {
            (0, l) if l.starts_with("file:") => file = Some(PathBuf::from(l[5..].trim())),
            (0, "@@ find") => mode = 1,
            (0, _) => {}
            (1, "@@ replace") => mode = 2,
            (1, _) => find.push(line),
            (2, "@@ end") => {
                let file = file
                    .clone()
                    .ok_or_else(|| format!("{}: block without `file:`", path.display()))?;
                blocks.push(Block {
                    file,
                    find: find.join("\n"),
                    replace: replace.join("\n"),
                });
                find.clear();
                replace.clear();
                mode = 0;
            }
            (2, _) => replace.push(line),
            _ => unreachable!(),
        }
    }
    if mode != 0 || blocks.is_empty() {
        return Err(format!("{}: malformed mutant file", path.display()));
    }
    Ok(blocks)
}

/// Original contents of every file a mutant touched; written back on drop.
struct Restore(BTreeMap<PathBuf, Vec<u8>>);

impl Drop for Restore {
    fn drop(&mut self) {
        for (path, data) in &self.0 {
            if let Err(err) = fs::write(path, data) {
                eprintln!("eval_mutants: FAILED TO RESTORE {}: {err}", path.display());
            }
        }
    }
}

fn apply(blocks: &[Block], restore: &mut Restore) -> Result<(), String> {
    for block in blocks {
        if !restore.0.contains_key(&block.file) {
            let data =
                fs::read(&block.file).map_err(|e| format!("{}: {e}", block.file.display()))?;
            restore.0.insert(block.file.clone(), data);
        }
        let current = fs::read_to_string(&block.file)
            .map_err(|e| format!("{}: {e}", block.file.display()))?;
        let crlf = current.contains("\r\n");
        let (find, replace) = if crlf {
            (block.find.replace('\n', "\r\n"), block.replace.replace('\n', "\r\n"))
        } else {
            (block.find.clone(), block.replace.clone())
        };
        let count = current.matches(&find).count();
        if count != 1 {
            return Err(format!(
                "{}: mutation target found {count} times (expected exactly 1); was the implementation changed?",
                block.file.display()
            ));
        }
        fs::write(&block.file, current.replacen(&find, &replace, 1))
            .map_err(|e| format!("{}: {e}", block.file.display()))?;
    }
    Ok(())
}

enum Outcome {
    Passed,
    TestsFailed,
    Other(String),
}

fn run(argv: &[String]) -> Outcome {
    let output = match Command::new(&argv[0]).args(&argv[1..]).output() {
        Ok(output) => output,
        Err(err) => return Outcome::Other(format!("cannot start {}: {err}", argv[0])),
    };
    let text = format!(
        "{}{}",
        String::from_utf8_lossy(&output.stdout),
        String::from_utf8_lossy(&output.stderr)
    );
    if output.status.success() {
        let passed: u64 = text
            .lines()
            .filter_map(|l| l.trim().strip_prefix("test result: ok. "))
            .filter_map(|rest| rest.split(' ').next()?.parse::<u64>().ok())
            .sum();
        if passed == 0 {
            return Outcome::Other("the test command ran no tests".into());
        }
        Outcome::Passed
    } else if text.contains("test result: FAILED") {
        Outcome::TestsFailed
    } else {
        let tail: Vec<&str> = text.lines().rev().take(30).collect();
        let tail: Vec<&str> = tail.into_iter().rev().collect();
        Outcome::Other(format!(
            "test command failed without a test failure (compile error?):\n{}",
            tail.join("\n")
        ))
    }
}

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let Some(sep) = args.iter().position(|a| a == "--") else {
        eprintln!("usage: eval_mutants <mutants dir> -- <test argv...>");
        return ExitCode::from(2);
    };
    if sep != 1 || sep + 1 >= args.len() {
        eprintln!("usage: eval_mutants <mutants dir> -- <test argv...>");
        return ExitCode::from(2);
    }
    let dir = PathBuf::from(&args[0]);
    let test = &args[sep + 1..];
    let mut mutants: Vec<PathBuf> = match fs::read_dir(&dir) {
        Ok(entries) => entries
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| p.extension().is_some_and(|x| x == "txt"))
            .collect(),
        Err(err) => {
            eprintln!("eval_mutants: {}: {err}", dir.display());
            return ExitCode::from(2);
        }
    };
    mutants.sort();
    if mutants.is_empty() {
        eprintln!("eval_mutants: no mutants in {}", dir.display());
        return ExitCode::from(2);
    }

    println!("eval_mutants: baseline: {}", test.join(" "));
    match run(test) {
        Outcome::Passed => println!("eval_mutants: baseline passed"),
        Outcome::TestsFailed => {
            println!("eval_mutants: FAIL: tests fail on the unmodified implementation");
            return ExitCode::from(1);
        }
        Outcome::Other(why) => {
            println!("eval_mutants: FAIL: baseline: {why}");
            return ExitCode::from(1);
        }
    }

    let mut survived = Vec::new();
    for mutant in &mutants {
        let name = mutant.file_name().unwrap().to_string_lossy().into_owned();
        let blocks = match parse(mutant) {
            Ok(blocks) => blocks,
            Err(err) => {
                eprintln!("eval_mutants: {err}");
                return ExitCode::from(2);
            }
        };
        let mut restore = Restore(BTreeMap::new());
        let verdict = match apply(&blocks, &mut restore) {
            Err(err) => format!("not applicable: {err}"),
            Ok(()) => match run(test) {
                Outcome::TestsFailed => "killed".into(),
                Outcome::Passed => "SURVIVED (tests still pass)".into(),
                Outcome::Other(why) => format!("not killed: {why}"),
            },
        };
        drop(restore);
        println!("eval_mutants: {name}: {verdict}");
        if verdict != "killed" {
            survived.push(name);
        }
    }
    if survived.is_empty() {
        println!("eval_mutants: PASS: all {} mutants killed", mutants.len());
        ExitCode::SUCCESS
    } else {
        println!(
            "eval_mutants: FAIL: {} of {} mutants not killed: {}",
            survived.len(),
            mutants.len(),
            survived.join(", ")
        );
        ExitCode::from(1)
    }
}
