//! Facts (0004 §3): recording, staleness and the task card input (0004 §4).

use std::fmt;

use cl_budget::{CardFact, CardFailure, CardPlanLine, CardStep, FactLoc, TaskCardInput};
use cl_infra::Result;

use crate::{
    events::EventKind,
    schema::{Fact, FactKind, Loc, Stage, TaskState},
    session::Session,
    util,
};

/// Longest fact text accepted, in characters.
pub const FACT_MAX_CHARS: usize = 300;

/// A fact to record.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NewFact {
    pub kind: FactKind,
    pub text: String,
    /// Required for `code` facts.
    pub loc: Option<Loc>,
    pub snippet: Option<String>,
    pub symbol: Option<String>,
}

/// Why a fact was not recorded; the message is meant for the model's next instruction.
#[derive(Debug)]
pub enum FactError {
    TooLong {
        chars: usize,
    },
    Empty,
    /// A `code` fact without `loc`.
    MissingLoc,
    /// `loc.file` is not a file inside the workspace.
    BadFile(String),
    State(cl_infra::Error),
}

impl fmt::Display for FactError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            FactError::TooLong { chars } => write!(
                f,
                "事实有 {chars} 个字符，超过 {FACT_MAX_CHARS} 字符上限，请缩短后重试"
            ),
            FactError::Empty => write!(f, "事实内容为空"),
            FactError::MissingLoc => write!(f, "code 类事实必须带文件和行号"),
            FactError::BadFile(file) => write!(f, "事实引用的文件不存在或不在工作区内：{file}"),
            FactError::State(err) => write!(f, "{err}"),
        }
    }
}

impl std::error::Error for FactError {}

impl From<cl_infra::Error> for FactError {
    fn from(err: cl_infra::Error) -> Self {
        FactError::State(err)
    }
}

/// Result of a staleness pass.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct FactCheck {
    /// Facts newly marked stale in this pass.
    pub newly_stale: usize,
    /// Facts whose location was re-anchored through their snippet.
    pub relocated: usize,
    /// All stale facts after the pass.
    pub stale_total: usize,
}

/// What the staleness check decided for one `code` fact.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FactStatus {
    Valid,
    /// Re-anchored: new lines and file hash.
    Relocated {
        start: u32,
        end: u32,
        hash: String,
    },
    Stale,
}

/// The staleness rule (0004 §3), in order: same file hash -> valid; changed by this task
/// and the snippet still matches exactly once -> relocated; otherwise (no snippet, no
/// unique match, or an external change) -> stale. `content` is the file now (`None` if
/// it is gone).
pub fn judge_fact(fact: &Fact, content: Option<&[u8]>, changed_by_task: bool) -> FactStatus {
    let hash = content.map_or_else(|| util::ABSENT.to_owned(), util::hash_bytes);
    if fact.file_hash.as_deref() == Some(hash.as_str()) {
        return FactStatus::Valid;
    }
    if !changed_by_task {
        return FactStatus::Stale;
    }
    let (Some(snippet), Some(content)) = (fact.snippet.as_deref(), content) else {
        return FactStatus::Stale;
    };
    let Ok(text) = std::str::from_utf8(content) else {
        return FactStatus::Stale;
    };
    if snippet.trim().is_empty() {
        return FactStatus::Stale;
    }
    let mut found = text.match_indices(snippet);
    let (Some((at, _)), None) = (found.next(), found.next()) else {
        return FactStatus::Stale;
    };
    let start = text[..at].matches('\n').count() as u32 + 1;
    let end = start + snippet.trim_end_matches('\n').matches('\n').count() as u32;
    FactStatus::Relocated { start, end, hash }
}

fn changed_by_task(state: &TaskState, file: &str, current_hash: &str) -> bool {
    state.task_hash(file) == Some(current_hash)
}

impl Session {
    /// Records a fact and returns its id (`F<n>`, never reused). Text over
    /// [`FACT_MAX_CHARS`] characters is rejected, not cut. A `code` fact must have a
    /// `loc` inside the workspace; the file's hash is stored with it.
    pub fn add_fact(&mut self, fact: NewFact) -> std::result::Result<String, FactError> {
        let chars = fact.text.chars().count();
        if chars > FACT_MAX_CHARS {
            return Err(FactError::TooLong { chars });
        }
        if fact.text.trim().is_empty() {
            return Err(FactError::Empty);
        }
        let file_hash = match (&fact.loc, fact.kind) {
            (None, FactKind::Code) => return Err(FactError::MissingLoc),
            (None, _) => None,
            (Some(loc), _) => {
                let path = self
                    .workspace
                    .resolve(&loc.file)
                    .map_err(|_| FactError::BadFile(loc.file.clone()))?;
                if !path.abs().is_file() {
                    return Err(FactError::BadFile(loc.file.clone()));
                }
                Some(util::hash_file(path.abs())?)
            }
        };
        let id = self.update(|state| {
            let next = state
                .facts
                .iter()
                .filter_map(|f| f.id.strip_prefix('F')?.parse::<u32>().ok())
                .max()
                .unwrap_or(0)
                + 1;
            let id = format!("F{next}");
            state.facts.push(Fact {
                id: id.clone(),
                kind: fact.kind,
                text: fact.text.clone(),
                loc: fact.loc.clone(),
                snippet: fact.snippet.clone(),
                symbol: fact.symbol.clone(),
                file_hash: file_hash.clone(),
                step: state.step,
                stale: false,
            });
            id
        })?;
        self.log(
            EventKind::StateChange,
            serde_json::json!({ "fact": id, "kind": fact.kind, "text": fact.text, "loc": fact.loc }),
        )?;
        Ok(id)
    }

    /// Re-checks every live `code` fact (0004 §3) before a task card is built or a
    /// session resumes; updates relocated facts and marks stale ones.
    pub fn check_facts(&mut self) -> Result<FactCheck> {
        let mut verdicts = Vec::new();
        for (index, fact) in self.state.facts.iter().enumerate() {
            if fact.stale || fact.kind != FactKind::Code {
                continue;
            }
            let Some(loc) = &fact.loc else { continue };
            let path = util::join_rel(self.workspace.root(), &loc.file);
            let content = match std::fs::read(&path) {
                Ok(bytes) => Some(bytes),
                Err(err) if err.kind() == std::io::ErrorKind::NotFound => None,
                Err(err) => return Err(cl_infra::persist::io_context("read", &path, err)),
            };
            let hash = content
                .as_deref()
                .map_or_else(|| util::ABSENT.to_owned(), util::hash_bytes);
            let by_task = changed_by_task(&self.state, &loc.file, &hash);
            match judge_fact(fact, content.as_deref(), by_task) {
                FactStatus::Valid => {}
                verdict => verdicts.push((index, fact.id.clone(), verdict)),
            }
        }
        let mut check = FactCheck::default();
        if !verdicts.is_empty() {
            self.update(|state| {
                for (index, id, verdict) in &verdicts {
                    let Some(fact) = state.facts.get_mut(*index).filter(|f| &f.id == id) else {
                        continue;
                    };
                    match verdict {
                        FactStatus::Relocated { start, end, hash } => {
                            if let Some(loc) = &mut fact.loc {
                                loc.start = *start;
                                loc.end = *end;
                            }
                            fact.file_hash = Some(hash.clone());
                            check.relocated += 1;
                        }
                        FactStatus::Stale => {
                            fact.stale = true;
                            check.newly_stale += 1;
                        }
                        FactStatus::Valid => {}
                    }
                }
            })?;
        }
        check.stale_total = self.state.facts.iter().filter(|f| f.stale).count();
        Ok(check)
    }

    /// Marks every `code` fact about one of `files` stale (after a shell command changed
    /// them); returns how many were marked.
    pub fn invalidate_facts(&mut self, files: &[String]) -> Result<usize> {
        if files.is_empty() {
            return Ok(0);
        }
        self.update(|state| {
            let mut marked = 0;
            for fact in &mut state.facts {
                if !fact.stale
                    && fact
                        .loc
                        .as_ref()
                        .is_some_and(|loc| files.contains(&loc.file))
                {
                    fact.stale = true;
                    marked += 1;
                }
            }
            marked
        })
    }

    /// The task card input for `cl_budget::build_task_card` (0004 §4). Stale facts are
    /// passed flagged, so the card omits them and shows their count. Build the card at
    /// step start and keep it for the whole step (0002 §3).
    pub fn task_card_input(&self) -> TaskCardInput {
        task_card_input(&self.state)
    }
}

/// [`Session::task_card_input`] for a bare state.
pub fn task_card_input(state: &TaskState) -> TaskCardInput {
    let (goal, acceptance) = match &state.goal {
        Some(goal) => (goal.text.clone(), goal.acceptance.clone()),
        None => (state.request.clone(), Vec::new()),
    };
    let planning = matches!(state.stage, Stage::Clarify | Stage::Locate);
    let step = (!planning)
        .then(|| state.current_step())
        .flatten()
        .map(|item| CardStep {
            id: item.id,
            intent: item.intent.clone(),
            files: item.files.clone(),
            fact_ids: item.facts.clone(),
        });
    TaskCardInput {
        goal,
        acceptance,
        stage: state.stage.as_str().to_owned(),
        step,
        plan: state
            .plan
            .iter()
            .map(|item| CardPlanLine {
                id: item.id,
                status: item.status.as_str().to_owned(),
                intent: item.intent.clone(),
            })
            .collect(),
        facts: state
            .facts
            .iter()
            .map(|fact| CardFact {
                id: fact.id.clone(),
                kind: fact.kind,
                text: fact.text.clone(),
                loc: fact.loc.as_ref().map(|loc| FactLoc {
                    file: loc.file.clone(),
                    start: loc.start,
                    end: loc.end,
                }),
                snippet: fact.snippet.clone(),
                stale: fact.stale,
            })
            .collect(),
        failures: state
            .failures
            .iter()
            .map(|failure| CardFailure {
                step: failure.step,
                level: failure.level.clone(),
                what: failure.what.clone(),
                error: failure.error.clone(),
            })
            .collect(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn code_fact(content: &[u8], snippet: Option<&str>) -> Fact {
        Fact {
            id: "F1".into(),
            kind: FactKind::Code,
            text: "parse_config reads the file".into(),
            loc: Some(Loc {
                file: "a.rs".into(),
                start: 2,
                end: 3,
            }),
            snippet: snippet.map(str::to_owned),
            symbol: None,
            file_hash: Some(util::hash_bytes(content)),
            step: 1,
            stale: false,
        }
    }

    #[test]
    fn staleness_three_cases() {
        let old = b"x\nfn parse_config() {\n}\n";
        let fact = code_fact(old, Some("fn parse_config() {\n}"));
        // 1. Same hash: valid, whoever changed what.
        assert_eq!(judge_fact(&fact, Some(old), false), FactStatus::Valid);
        // 2. Changed by this task: re-anchored through the snippet...
        let new = b"// added\n// lines\nx\nfn parse_config() {\n}\n";
        assert_eq!(
            judge_fact(&fact, Some(new), true),
            FactStatus::Relocated {
                start: 4,
                end: 5,
                hash: util::hash_bytes(new)
            }
        );
        // ...unless the snippet is gone, ambiguous, or missing.
        let twice = b"fn parse_config() {\n}\nfn parse_config() {\n}\n";
        assert_eq!(judge_fact(&fact, Some(twice), true), FactStatus::Stale);
        assert_eq!(judge_fact(&fact, Some(b"y"), true), FactStatus::Stale);
        assert_eq!(
            judge_fact(&code_fact(old, None), Some(new), true),
            FactStatus::Stale
        );
        // 3. External change: stale even though the snippet still matches.
        assert_eq!(judge_fact(&fact, Some(new), false), FactStatus::Stale);
        assert_eq!(judge_fact(&fact, None, false), FactStatus::Stale);
    }
}
