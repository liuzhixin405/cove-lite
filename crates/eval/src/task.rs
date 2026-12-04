//! Task format (0007 §1) and the repo alias file.
//!
//! ```text
//! eval/repos.toml            [repos] alias = "D:/path/to/repo"
//! eval/tasks/<id>/task.toml  metadata + argv-array commands
//! eval/tasks/<id>/prompt.md  what the user would say
//! eval/tasks/<id>/hidden/    copied into the worktree root after the agent finishes
//! eval/tasks/<id>/patch.diff reference answer, `git apply`-able at `commit`
//! ```

use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::util::{Error, Result, err};

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Category {
    Bugfix,
    Feature,
    Refactor,
    Test,
}

impl Category {
    pub fn as_str(self) -> &'static str {
        match self {
            Category::Bugfix => "bugfix",
            Category::Feature => "feature",
            Category::Refactor => "refactor",
            Category::Test => "test",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Split {
    Dev,
    Holdout,
}

impl Split {
    pub fn as_str(self) -> &'static str {
        match self {
            Split::Dev => "dev",
            Split::Holdout => "holdout",
        }
    }

    pub fn parse(s: &str) -> Result<Split> {
        match s {
            "dev" => Ok(Split::Dev),
            "holdout" => Ok(Split::Holdout),
            _ => err(format!("unknown split `{s}` (expected dev|holdout)")),
        }
    }
}

pub type Argv = Vec<String>;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TaskSpec {
    pub id: String,
    pub repo: String,
    pub commit: String,
    pub category: Category,
    pub files_touched: u32,
    pub split: Split,
    #[serde(default)]
    pub setup: Vec<Argv>,
    pub check: Vec<Argv>,
    pub judge: Vec<Argv>,
    pub timeout_minutes: f64,
}

impl TaskSpec {
    pub fn parse(text: &str) -> Result<TaskSpec> {
        let spec: TaskSpec = toml::from_str(text).map_err(|e| {
            Error(format!(
                "task.toml: {e}(commands `setup`/`check`/`judge` must be arrays of argv arrays, e.g. [[\"cargo\", \"test\"]])"
            ))
        })?;
        spec.validate()?;
        Ok(spec)
    }

    pub fn validate(&self) -> Result<()> {
        let mut problems = Vec::new();
        if self.id.trim().is_empty() {
            problems.push("`id` is empty".to_string());
        }
        if self.repo.trim().is_empty() {
            problems.push("`repo` is empty".to_string());
        }
        if self.commit.trim().is_empty() {
            problems.push("`commit` is empty".to_string());
        }
        if self.files_touched == 0 {
            problems.push("`files_touched` must be >= 1".to_string());
        }
        if !(self.timeout_minutes.is_finite() && self.timeout_minutes > 0.0) {
            problems.push("`timeout_minutes` must be > 0".to_string());
        }
        if self.judge.is_empty() {
            problems.push("`judge` must contain at least one command".to_string());
        }
        for (field, cmds) in [
            ("setup", &self.setup),
            ("check", &self.check),
            ("judge", &self.judge),
        ] {
            for (i, argv) in cmds.iter().enumerate() {
                if argv.is_empty() || argv[0].trim().is_empty() {
                    problems.push(format!("`{field}[{i}]` has an empty program"));
                } else if argv.len() == 1 && argv[0].contains(' ') {
                    problems.push(format!(
                        "`{field}[{i}]` = {:?} looks like a shell string; split it into an argv array",
                        argv[0]
                    ));
                }
            }
        }
        if problems.is_empty() {
            Ok(())
        } else {
            err(problems.join("; "))
        }
    }

    pub fn timeout(&self) -> std::time::Duration {
        std::time::Duration::from_secs_f64(self.timeout_minutes * 60.0)
    }
}

/// A task with its on-disk resources resolved.
#[derive(Debug, Clone)]
pub struct Task {
    pub spec: TaskSpec,
    pub dir: PathBuf,
    pub prompt_file: PathBuf,
    pub patch_file: PathBuf,
    pub hidden_dir: Option<PathBuf>,
}

impl Task {
    pub fn load(dir: &Path) -> Result<Task> {
        let toml_path = dir.join("task.toml");
        let text = fs::read_to_string(&toml_path)
            .map_err(|e| Error(format!("{}: {e}", toml_path.display())))?;
        let spec =
            TaskSpec::parse(&text).map_err(|e| Error(format!("{}: {e}", toml_path.display())))?;
        let dir_name = dir
            .file_name()
            .map(|s| s.to_string_lossy().into_owned())
            .unwrap_or_default();
        if dir_name != spec.id {
            return err(format!(
                "{}: id `{}` does not match directory name `{dir_name}`",
                toml_path.display(),
                spec.id
            ));
        }
        let prompt_file = dir.join("prompt.md");
        if !prompt_file.is_file() {
            return err(format!("{}: missing prompt.md", dir.display()));
        }
        let patch_file = dir.join("patch.diff");
        if !patch_file.is_file() {
            return err(format!("{}: missing patch.diff", dir.display()));
        }
        let hidden = dir.join("hidden");
        let hidden_dir = hidden.is_dir().then_some(hidden);
        Ok(Task {
            spec,
            dir: dir.to_path_buf(),
            prompt_file,
            patch_file,
            hidden_dir,
        })
    }
}

/// Load every `<tasks_dir>/*/task.toml`, sorted by id. All errors are reported together.
pub fn load_tasks(tasks_dir: &Path) -> Result<Vec<Task>> {
    let entries =
        fs::read_dir(tasks_dir).map_err(|e| Error(format!("{}: {e}", tasks_dir.display())))?;
    let mut tasks = Vec::new();
    let mut problems = Vec::new();
    for entry in entries {
        let entry = entry?;
        let path = entry.path();
        if !path.is_dir() || !path.join("task.toml").is_file() {
            continue;
        }
        match Task::load(&path) {
            Ok(t) => tasks.push(t),
            Err(e) => problems.push(e.0),
        }
    }
    if !problems.is_empty() {
        return err(format!("invalid tasks:\n  {}", problems.join("\n  ")));
    }
    tasks.sort_by(|a, b| a.spec.id.cmp(&b.spec.id));
    Ok(tasks)
}

#[derive(Debug, Clone, Default, Deserialize, Serialize)]
pub struct Repos {
    #[serde(default)]
    pub repos: BTreeMap<String, String>,
}

impl Repos {
    pub fn parse(text: &str) -> Result<Repos> {
        toml::from_str(text).map_err(|e| Error(format!("repos.toml: {e}")))
    }

    pub fn load(path: &Path) -> Result<Repos> {
        let text =
            fs::read_to_string(path).map_err(|e| Error(format!("{}: {e}", path.display())))?;
        Repos::parse(&text)
    }

    pub fn resolve(&self, alias: &str) -> Result<PathBuf> {
        let Some(p) = self.repos.get(alias) else {
            return err(format!("repo alias `{alias}` not found in repos.toml"));
        };
        let path = PathBuf::from(p);
        if !path.is_dir() {
            return err(format!("repo `{alias}` path `{p}` does not exist"));
        }
        Ok(path)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const GOOD: &str = r#"
id = "cfg-timeout"
repo = "cove"
commit = "abc123"
category = "feature"
files_touched = 3
split = "dev"
setup = [["cargo", "fetch"]]
check = [["cargo", "build"], ["cargo", "test"]]
judge = [["cargo", "test", "--test", "hidden_cfg_timeout"]]
timeout_minutes = 30
"#;

    #[test]
    fn parses_good_task() {
        let t = TaskSpec::parse(GOOD).unwrap();
        assert_eq!(t.category, Category::Feature);
        assert_eq!(t.split, Split::Dev);
        assert_eq!(
            t.judge[0],
            vec!["cargo", "test", "--test", "hidden_cfg_timeout"]
        );
        assert_eq!(t.timeout().as_secs(), 1800);
    }

    #[test]
    fn setup_is_optional() {
        let text = GOOD.replace("setup = [[\"cargo\", \"fetch\"]]\n", "");
        assert!(TaskSpec::parse(&text).unwrap().setup.is_empty());
    }

    #[test]
    fn rejects_shell_string_commands() {
        let text = GOOD.replace(
            "check = [[\"cargo\", \"build\"], [\"cargo\", \"test\"]]",
            "check = [\"cargo build && cargo test\"]",
        );
        let e = TaskSpec::parse(&text).unwrap_err();
        assert!(e.0.contains("argv"), "{e}");
        let text = GOOD.replace(
            "check = [[\"cargo\", \"build\"], [\"cargo\", \"test\"]]",
            "check = \"cargo test\"",
        );
        assert!(TaskSpec::parse(&text).is_err());
        let text = GOOD.replace("[\"cargo\", \"fetch\"]", "[\"cargo fetch\"]");
        assert!(
            TaskSpec::parse(&text)
                .unwrap_err()
                .0
                .contains("shell string")
        );
    }

    #[test]
    fn rejects_bad_values() {
        let text = GOOD.replace(
            "judge = [[\"cargo\", \"test\", \"--test\", \"hidden_cfg_timeout\"]]",
            "judge = []",
        );
        assert!(TaskSpec::parse(&text).unwrap_err().0.contains("judge"));
        let text = GOOD.replace("category = \"feature\"", "category = \"docs\"");
        assert!(TaskSpec::parse(&text).is_err());
        let text = GOOD.replace("split = \"dev\"", "split = \"train\"");
        assert!(TaskSpec::parse(&text).is_err());
        let text = GOOD.replace("timeout_minutes = 30", "timeout_minutes = 0");
        assert!(TaskSpec::parse(&text).unwrap_err().0.contains("timeout"));
        let text = GOOD.replace("[\"cargo\", \"fetch\"]", "[]");
        assert!(
            TaskSpec::parse(&text)
                .unwrap_err()
                .0
                .contains("empty program")
        );
        let text = GOOD.replace("commit = \"abc123\"\n", "");
        assert!(TaskSpec::parse(&text).is_err());
    }

    #[test]
    fn repos_resolve() {
        let r = Repos::parse("[repos]\ncove = \"D:/definitely/not/here\"\n").unwrap();
        assert!(r.resolve("cove").unwrap_err().0.contains("does not exist"));
        assert!(r.resolve("other").unwrap_err().0.contains("not found"));
    }
}
