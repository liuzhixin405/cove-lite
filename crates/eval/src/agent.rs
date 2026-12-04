//! Agent kinds (0007 "评测系统验收") and argv templates for external agent CLIs.

use std::path::{Path, PathBuf};

use crate::util::{Error, Result, err};

/// Placeholders accepted in `command:<template>`.
pub const PLACEHOLDERS: &[&str] = &[
    "workdir",
    "prompt_file",
    "data_dir",
    "seed",
    "window",
    "tier",
];

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AgentKind {
    /// Does nothing.
    Empty,
    /// Applies the task's `patch.diff` with `git apply`. Never a model baseline.
    Reference,
    /// Sleeps (and keeps a grandchild alive) past the timeout to exercise tree kill + cleanup.
    Timeout,
    /// Exits non-zero immediately.
    Crash,
    /// External agent: argv template with placeholders substituted per argument.
    Command(Vec<String>),
}

impl AgentKind {
    pub fn parse(s: &str) -> Result<AgentKind> {
        match s {
            "empty" => Ok(AgentKind::Empty),
            "reference" => Ok(AgentKind::Reference),
            "timeout" => Ok(AgentKind::Timeout),
            "crash" => Ok(AgentKind::Crash),
            _ => match s.strip_prefix("command:") {
                Some(t) => {
                    let argv = parse_template(t)?;
                    Ok(AgentKind::Command(argv))
                }
                None => err(format!(
                    "unknown agent `{s}` (expected empty|reference|timeout|crash|command:<template>)"
                )),
            },
        }
    }

    pub fn label(&self) -> String {
        match self {
            AgentKind::Empty => "empty".into(),
            AgentKind::Reference => "reference".into(),
            AgentKind::Timeout => "timeout".into(),
            AgentKind::Crash => "crash".into(),
            AgentKind::Command(argv) => format!(
                "command:{}",
                serde_json::to_string(argv).unwrap_or_default()
            ),
        }
    }

    pub fn is_fake(&self) -> bool {
        !matches!(self, AgentKind::Command(_))
    }
}

/// Values substituted into the template.
#[derive(Debug, Clone)]
pub struct AgentCtx {
    pub workdir: PathBuf,
    pub prompt_file: PathBuf,
    pub data_dir: PathBuf,
    pub seed: String,
    pub window: u64,
    pub tier: String,
    pub patch_file: PathBuf,
    /// The `cl-eval` executable (fake agents re-enter it via hidden subcommands).
    pub self_exe: PathBuf,
}

/// Seconds the `timeout` agent sleeps; always far beyond any test timeout.
pub const TIMEOUT_AGENT_SLEEP_SECS: u64 = 3600;
pub const CRASH_EXIT_CODE: i32 = 3;

/// The argv to run for this agent, or `None` for the empty agent.
pub fn invocation(kind: &AgentKind, ctx: &AgentCtx) -> Option<Vec<String>> {
    let s = |p: &Path| p.to_string_lossy().into_owned();
    match kind {
        AgentKind::Empty => None,
        AgentKind::Reference => Some(vec![
            "git".into(),
            "apply".into(),
            "--whitespace=nowarn".into(),
            s(&ctx.patch_file),
        ]),
        AgentKind::Timeout => Some(vec![
            s(&ctx.self_exe),
            "__sleep".into(),
            TIMEOUT_AGENT_SLEEP_SECS.to_string(),
            "--spawn-child".into(),
        ]),
        AgentKind::Crash => Some(vec![s(&ctx.self_exe), "__crash".into()]),
        AgentKind::Command(t) => Some(substitute(t, ctx)),
    }
}

pub fn substitute(template: &[String], ctx: &AgentCtx) -> Vec<String> {
    let s = |p: &Path| p.to_string_lossy().into_owned();
    template
        .iter()
        .map(|arg| {
            arg.replace("{workdir}", &s(&ctx.workdir))
                .replace("{prompt_file}", &s(&ctx.prompt_file))
                .replace("{data_dir}", &s(&ctx.data_dir))
                .replace("{seed}", &ctx.seed)
                .replace("{window}", &ctx.window.to_string())
                .replace("{tier}", &ctx.tier)
        })
        .collect()
}

/// Template syntax: either a JSON array (`["cove-lite","run","--dir","{workdir}"]`) or
/// whitespace-separated words where double quotes group a word. Substitution happens per
/// argument after splitting, so substituted values are never re-split.
pub fn parse_template(t: &str) -> Result<Vec<String>> {
    let t = t.trim();
    let argv: Vec<String> = if t.starts_with('[') {
        serde_json::from_str(t).map_err(|e| Error(format!("agent template JSON: {e}")))?
    } else {
        split_words(t)?
    };
    if argv.is_empty() || argv[0].is_empty() {
        return err("agent template has no program");
    }
    for arg in &argv {
        for name in placeholders_in(arg) {
            if !PLACEHOLDERS.contains(&name.as_str()) {
                return err(format!(
                    "unknown placeholder `{{{name}}}` in agent template (known: {})",
                    PLACEHOLDERS.join(", ")
                ));
            }
        }
    }
    Ok(argv)
}

fn split_words(t: &str) -> Result<Vec<String>> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut in_word = false;
    let mut quoted = false;
    for c in t.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                in_word = true;
            }
            c if c.is_whitespace() && !quoted => {
                if in_word {
                    out.push(std::mem::take(&mut cur));
                    in_word = false;
                }
            }
            c => {
                cur.push(c);
                in_word = true;
            }
        }
    }
    if quoted {
        return err("unterminated quote in agent template");
    }
    if in_word {
        out.push(cur);
    }
    Ok(out)
}

fn placeholders_in(arg: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut rest = arg;
    while let Some(open) = rest.find('{') {
        let after = &rest[open + 1..];
        match after.find('}') {
            Some(close) => {
                let name = &after[..close];
                if !name.is_empty() && name.chars().all(|c| c.is_ascii_alphanumeric() || c == '_') {
                    out.push(name.to_string());
                }
                rest = &after[close + 1..];
            }
            None => break,
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ctx() -> AgentCtx {
        AgentCtx {
            workdir: PathBuf::from("C:/wt dir"),
            prompt_file: PathBuf::from("C:/p/prompt.md"),
            data_dir: PathBuf::from("C:/data"),
            seed: "7".into(),
            window: 32768,
            tier: "32k".into(),
            patch_file: PathBuf::from("C:/t/patch.diff"),
            self_exe: PathBuf::from("cl-eval"),
        }
    }

    #[test]
    fn template_words_and_substitution() {
        let k = AgentKind::parse(
            r#"command:cove-lite run --workdir {workdir} --prompt-file "{prompt_file}" --data={data_dir} --seed {seed} -c {window} --tier {tier}"#,
        )
        .unwrap();
        let argv = invocation(&k, &ctx()).unwrap();
        assert_eq!(
            argv,
            vec![
                "cove-lite",
                "run",
                "--workdir",
                "C:/wt dir",
                "--prompt-file",
                "C:/p/prompt.md",
                "--data=C:/data",
                "--seed",
                "7",
                "-c",
                "32768",
                "--tier",
                "32k"
            ]
        );
    }

    #[test]
    fn template_json_form_keeps_spaces() {
        let k = AgentKind::parse(r#"command:["my agent.exe", "--dir", "{workdir}"]"#).unwrap();
        assert_eq!(
            invocation(&k, &ctx()).unwrap(),
            vec!["my agent.exe", "--dir", "C:/wt dir"]
        );
    }

    #[test]
    fn template_errors() {
        assert!(
            AgentKind::parse("command:x {wrokdir}")
                .unwrap_err()
                .0
                .contains("wrokdir")
        );
        assert!(AgentKind::parse("command:").is_err());
        assert!(AgentKind::parse("command:x \"unterminated").is_err());
        assert!(AgentKind::parse("bogus").is_err());
    }

    #[test]
    fn fake_agents() {
        assert_eq!(invocation(&AgentKind::Empty, &ctx()), None);
        let r = invocation(&AgentKind::Reference, &ctx()).unwrap();
        assert_eq!(r[0], "git");
        assert_eq!(r.last().unwrap(), "C:/t/patch.diff");
        assert_eq!(invocation(&AgentKind::Crash, &ctx()).unwrap()[1], "__crash");
    }
}
