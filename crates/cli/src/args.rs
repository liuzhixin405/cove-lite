//! Command-line parsing (no external parser: the option set is small).

use std::path::PathBuf;

/// Splits a check command given as one string: a JSON array (`["cargo","test"]`) or
/// words separated by whitespace, double quotes grouping a word.
pub fn split_argv(text: &str) -> Result<Vec<String>, String> {
    let text = text.trim();
    if text.starts_with('[') {
        return serde_json::from_str(text).map_err(|e| format!("bad JSON argv {text:?}: {e}"));
    }
    let mut out = Vec::new();
    let mut current = String::new();
    let (mut quoted, mut in_word) = (false, false);
    for c in text.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                in_word = true;
            }
            c if c.is_whitespace() && !quoted => {
                if in_word {
                    out.push(std::mem::take(&mut current));
                    in_word = false;
                }
            }
            c => {
                current.push(c);
                in_word = true;
            }
        }
    }
    if quoted {
        return Err(format!("unterminated quote in {text:?}"));
    }
    if in_word {
        out.push(current);
    }
    Ok(out)
}

/// An optional check argv.
pub type Check = Option<Vec<String>>;

/// The build and test checks from `$CL_EVAL_CHECK` (cl-eval passes a task's `check`
/// list as JSON `[[argv...], ...]`): an argv with a `test` word is the test check, the
/// first other one the build check.
pub fn eval_checks(json: &str) -> Result<(Check, Check), String> {
    let list: Vec<Vec<String>> =
        serde_json::from_str(json).map_err(|e| format!("bad CL_EVAL_CHECK {json:?}: {e}"))?;
    let (mut build, mut test) = (None, None);
    for argv in list.into_iter().filter(|a| !a.is_empty()) {
        if argv.iter().any(|w| w == "test") {
            test.get_or_insert(argv);
        } else {
            build.get_or_insert(argv);
        }
    }
    Ok((build, test))
}

/// Options shared by the commands; each command reads what it needs.
#[derive(Debug, Default, Clone)]
pub struct Opts {
    pub positional: Vec<String>,
    pub workspace: Option<PathBuf>,
    pub data_dir: Option<PathBuf>,
    pub prompt: Option<String>,
    pub prompt_file: Option<PathBuf>,
    pub base_url: Option<String>,
    pub window: Option<usize>,
    pub seed: Option<u64>,
    pub slot: Option<i64>,
    pub mode: Option<String>,
    pub non_interactive: bool,
    pub check_build: Option<Vec<String>>,
    pub check_test: Option<Vec<String>>,
    pub conventions: Option<String>,
    pub clarify: Option<String>,
    pub summary: Option<String>,
    pub temperature: Option<f32>,
    pub thinking: Option<String>,
    pub schema: Option<String>,
    pub execute_actions: Option<u32>,
    pub save_config: bool,
    pub note: Option<String>,
    pub step: Option<u32>,
    pub restore_shell_from_head: bool,
    pub yes: bool,
    pub help: bool,
}

fn number<T: std::str::FromStr>(name: &str, value: &str) -> Result<T, String> {
    value
        .parse()
        .map_err(|_| format!("{name} expects a number, got {value:?}"))
}

impl Opts {
    pub fn parse(args: &[String]) -> Result<Self, String> {
        let mut opts = Self::default();
        let mut i = 0;
        while i < args.len() {
            let arg = &args[i];
            let (name, inline) = match arg.split_once('=') {
                Some((n, v)) if n.starts_with("--") => (n.to_owned(), Some(v.to_owned())),
                _ => (arg.clone(), None),
            };
            let flag = |opts: &mut Self| -> Result<bool, String> {
                Ok(match name.as_str() {
                    "--non-interactive" => {
                        opts.non_interactive = true;
                        true
                    }
                    "--save-config" => {
                        opts.save_config = true;
                        true
                    }
                    "--restore-shell-from-head" => {
                        opts.restore_shell_from_head = true;
                        true
                    }
                    "--yes" | "-y" => {
                        opts.yes = true;
                        true
                    }
                    "--help" | "-h" => {
                        opts.help = true;
                        true
                    }
                    _ => false,
                })
            };
            if flag(&mut opts)? {
                i += 1;
                continue;
            }
            if !name.starts_with('-') {
                opts.positional.push(arg.clone());
                i += 1;
                continue;
            }
            let value = match inline {
                Some(v) => v,
                None => {
                    i += 1;
                    args.get(i)
                        .cloned()
                        .ok_or_else(|| format!("{name} needs a value"))?
                }
            };
            match name.as_str() {
                "--workspace" | "--workdir" | "-C" => opts.workspace = Some(value.into()),
                "--data-dir" | "--data" => opts.data_dir = Some(value.into()),
                "--prompt" | "-p" => opts.prompt = Some(value),
                "--prompt-file" => opts.prompt_file = Some(value.into()),
                "--base-url" => opts.base_url = Some(value),
                "--window" => opts.window = Some(number(&name, &value)?),
                "--seed" => opts.seed = Some(number(&name, &value)?),
                "--slot" => opts.slot = Some(number(&name, &value)?),
                "--mode" => opts.mode = Some(value),
                "--check-build" => opts.check_build = Some(split_argv(&value)?),
                "--check-test" => opts.check_test = Some(split_argv(&value)?),
                "--conventions" => opts.conventions = Some(value),
                "--clarify" => opts.clarify = Some(value),
                "--summary" => opts.summary = Some(value),
                "--temperature" => opts.temperature = Some(number(&name, &value)?),
                "--thinking" => opts.thinking = Some(value),
                "--schema" => opts.schema = Some(value),
                "--execute-actions" => opts.execute_actions = Some(number(&name, &value)?),
                "--note" => opts.note = Some(value),
                "--step" => opts.step = Some(number(&name, &value)?),
                other => return Err(format!("unknown option {other}")),
            }
            i += 1;
        }
        Ok(opts)
    }
}

pub const USAGE: &str = "\
cove-lite: a coding agent for small-context local models (llama.cpp)

USAGE:
  cove-lite run [--workspace DIR] (--prompt TEXT | --prompt-file FILE) [options]
  cove-lite resume [ID] [--note TEXT] [options]
  cove-lite sessions [--workspace DIR]
  cove-lite undo [ID] [--step N] [--restore-shell-from-head] [--workspace DIR]
  cove-lite drop ID [--yes]

OPTIONS (run / resume):
  --workspace DIR        the repository (default: current directory; alias --workdir)
  --data-dir DIR         state, logs, checkpoints (default: $COVE_LITE_DATA_DIR or ~/.cove-lite)
  --base-url URL         llama.cpp server (default http://127.0.0.1:8080)
  --window N             context window W (default: the server's n_ctx)
  --seed N               sampling seed sent with every request
  --slot N               llama.cpp id_slot pinned for every call (default 0; -1 = any)
  --mode ask|auto|eval   permission mode (default ask; $CL_EVAL_PERMISSION)
  --non-interactive      never ask; questions become assumptions, confirmations denials
  --check-build ARGV     build check, one string (\"cargo build\") or a JSON array
  --check-test ARGV      test check; `test:<filter>` appends the filter as one argument
                         (for `cargo test`: after `--`; not when the argv already has it)
  --conventions TEXT     one line of project conventions for the prompts
  --clarify auto|always|never   --summary auto|on|off   --temperature F
  --thinking auto|on|off thinking for locate/execute (auto: off; clarify always on)
  --schema flat|oneof    action schema for constrained decoding (default flat, 0006 D2)
  --execute-actions N    execute actions per step (default: by window tier, 0003 §4)
  --save-config          store the check commands and model settings in the project config

EVALUATION (cl-eval): without --check-build/--check-test or a project config, the checks
  come from $CL_EVAL_CHECK (a JSON list of argv lists): an argv with a `test` word is the
  test check, the first other one the build check.

PROJECT CONFIG (nothing is written into the workspace):
  <data-dir>/projects/<workspace hash>.toml, e.g.
    check_build = [\"cargo\", \"build\"]
    check_test = [\"cargo\", \"test\"]
    conventions = \"Rust 2024; keep functions small\"
    base_url = \"http://127.0.0.1:8080\"
    window = 32768
    slot = 0
    schema = \"flat\"
  Command-line options override it; `run --save-config` writes it. `cove-lite run` prints
  its path.

EXIT CODES: 0 passed, 2 unverified (no check configured), 3 stopped, 1 error,
            130 interrupted (Ctrl-C; continue with `cove-lite resume`).
";

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn argv_strings_and_options() {
        assert_eq!(split_argv("cargo test --quiet").unwrap(), ["cargo", "test", "--quiet"]);
        assert_eq!(split_argv("\"my tool\" x").unwrap(), ["my tool", "x"]);
        assert_eq!(split_argv(r#"["a b","c"]"#).unwrap(), ["a b", "c"]);
        let args: Vec<String> = [
            "--workdir", "C:/w", "--prompt-file", "p.md", "--window=32768", "--check-test",
            "cargo test", "--non-interactive", "id1",
        ]
        .map(str::to_owned)
        .to_vec();
        let opts = Opts::parse(&args).unwrap();
        assert_eq!(opts.workspace.unwrap(), PathBuf::from("C:/w"));
        assert_eq!(opts.window, Some(32768));
        assert_eq!(opts.check_test.unwrap(), ["cargo", "test"]);
        assert!(opts.non_interactive);
        assert_eq!(opts.positional, ["id1"]);
        assert!(Opts::parse(&["--bogus".to_owned(), "x".to_owned()]).is_err());
    }

    #[test]
    fn eval_check_list_maps_to_build_and_test() {
        let (build, test) = eval_checks(
            r#"[["cargo","build","--offline"],["cargo","test","--offline","--lib","config::"]]"#,
        )
        .unwrap();
        assert_eq!(build.unwrap(), ["cargo", "build", "--offline"]);
        assert_eq!(test.unwrap(), ["cargo", "test", "--offline", "--lib", "config::"]);
        let (build, test) = eval_checks(r#"[["cargo","test","--lib","x"]]"#).unwrap();
        assert!(build.is_none() && test.is_some());
        assert!(eval_checks("cargo test").is_err());
    }
}
