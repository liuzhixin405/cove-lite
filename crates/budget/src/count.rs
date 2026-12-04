//! Three-part token counting with cache-validity keys (0002 §2).

use std::fmt;

use serde::{Deserialize, Serialize};

use crate::estimate::Estimator;
use crate::layout::{MESSAGE_OVERHEAD_TOKENS, Message, SYSTEM_SEPARATOR, StepContext};

/// Error from an exact tokenizer backend.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TokenizeError(pub String);

impl fmt::Display for TokenizeError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "tokenize failed: {}", self.0)
    }
}

impl std::error::Error for TokenizeError {}

/// Exact counting backend (e.g. llama.cpp `/apply-template` + `/tokenize`).
pub trait Tokenizer {
    /// Applies the server's chat template to `messages`.
    fn render(&self, messages: &[Message]) -> Result<String, TokenizeError>;
    /// Exact token count of an already rendered prompt (or of a raw text segment).
    fn count(&self, rendered: &str) -> Result<usize, TokenizeError>;
}

/// Stable 64-bit FNV-1a hash used in cache keys.
pub fn stable_hash(s: &str) -> u64 {
    s.bytes().fold(0xcbf2_9ce4_8422_2325, |h, b| {
        (h ^ b as u64).wrapping_mul(0x0100_0000_01b3)
    })
}

/// Environment components of the cache-validity key.
#[derive(Debug, Clone, PartialEq, Eq, Default, Serialize, Deserialize)]
pub struct CountEnv {
    /// Model id/version.
    pub model_id: String,
    /// Tokenizer / chat template version (or its hash as text).
    pub template: String,
    /// Server settings that affect template rendering, serialized.
    pub server_config: String,
}

/// Full cache-validity key; any component change invalidates cached prefix counts.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CacheKey {
    pub model_id: String,
    pub template_hash: u64,
    pub session_prefix_hash: u64,
    pub stage_prompt_hash: u64,
    pub schema_hash: u64,
    pub server_config_hash: u64,
}

impl CacheKey {
    pub fn new(env: &CountEnv, parts: &CountParts) -> Self {
        Self {
            model_id: env.model_id.clone(),
            template_hash: stable_hash(&env.template),
            session_prefix_hash: stable_hash(&parts.session_prefix),
            stage_prompt_hash: stable_hash(&parts.stage_prompt),
            schema_hash: stable_hash(&parts.schema),
            server_config_hash: stable_hash(&env.server_config),
        }
    }
}

/// Input of [`Counter::count`].
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CountParts {
    /// Segment 1.
    pub session_prefix: String,
    /// Segment 2.
    pub stage_prompt: String,
    /// Segment 3.
    pub schema: String,
    /// Segments 4–6 concatenated.
    pub dynamic: String,
    /// The full message list (for exact rendering).
    pub messages: Vec<Message>,
}

impl CountParts {
    /// Builds the parts of the current call of a step.
    pub fn from_step(step: &StepContext) -> Self {
        let messages = step.messages();
        let dynamic = messages[1..]
            .iter()
            .map(|m| m.content.as_str())
            .collect::<Vec<_>>()
            .join("\n");
        let f = step.fixed();
        Self {
            session_prefix: f.common.clone(),
            stage_prompt: f.stage_prompt.clone(),
            schema: f.schema.clone(),
            dynamic,
            messages,
        }
    }
}

/// Count result. With `exact`, `total` is the exact count of the whole rendered prompt and
/// the parts are for budget allocation (dynamic = total - prefixes).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct TokenCount {
    pub session_prefix: usize,
    pub stage_prefix: usize,
    pub dynamic: usize,
    pub total: usize,
    /// `false` = estimate only; the UI should show "计数不精确".
    pub exact: bool,
}

/// Token counter with per-key prefix cache and the dynamic-tail estimator.
#[derive(Debug, Clone)]
pub struct Counter {
    env: CountEnv,
    estimator: Estimator,
    cache: Option<(CacheKey, usize, usize)>,
}

impl Counter {
    pub fn new(env: CountEnv) -> Self {
        Self {
            env,
            estimator: Estimator::new(),
            cache: None,
        }
    }

    pub fn env(&self) -> &CountEnv {
        &self.env
    }

    /// Changes model/template/server config; any change drops cached prefix counts and
    /// resets the estimator calibration.
    pub fn set_env(&mut self, env: CountEnv) {
        if env != self.env {
            self.env = env;
            self.cache = None;
            self.estimator.reset();
        }
    }

    pub fn estimator(&self) -> &Estimator {
        &self.estimator
    }

    pub fn estimator_mut(&mut self) -> &mut Estimator {
        &mut self.estimator
    }

    /// Counts a call. Uses `tokenizer` for an exact whole-prompt count when available and
    /// working; prefix counts are cached under the full [`CacheKey`]. Falls back to the
    /// conservative estimate (`exact = false`) otherwise.
    pub fn count(&mut self, parts: &CountParts, tokenizer: Option<&dyn Tokenizer>) -> TokenCount {
        if let Some(tok) = tokenizer
            && let Ok(c) = self.count_exact(parts, tok)
        {
            return c;
        }
        self.estimate(parts)
    }

    fn count_exact(
        &mut self,
        parts: &CountParts,
        tok: &dyn Tokenizer,
    ) -> Result<TokenCount, TokenizeError> {
        let key = CacheKey::new(&self.env, parts);
        let (session, stage) = match &self.cache {
            Some((k, s, t)) if *k == key => (*s, *t),
            _ => {
                let s = tok.count(&parts.session_prefix)?;
                let t = tok.count(&stage_text(parts))?;
                self.cache = Some((key, s, t));
                (s, t)
            }
        };
        let total = tok.count(&tok.render(&parts.messages)?)?;
        Ok(TokenCount {
            session_prefix: session,
            stage_prefix: stage,
            dynamic: total.saturating_sub(session + stage),
            total,
            exact: true,
        })
    }

    /// Conservative estimate of all three parts (`k * 1.1`, plus per-message framing).
    pub fn estimate(&self, parts: &CountParts) -> TokenCount {
        let e = &self.estimator;
        let session_prefix = e.estimate(&parts.session_prefix) + MESSAGE_OVERHEAD_TOKENS;
        let stage_prefix = e.estimate(SYSTEM_SEPARATOR) + e.estimate(&stage_text(parts));
        let dynamic = e.estimate(&parts.dynamic)
            + MESSAGE_OVERHEAD_TOKENS * parts.messages.len().saturating_sub(1);
        TokenCount {
            session_prefix,
            stage_prefix,
            dynamic,
            total: session_prefix + stage_prefix + dynamic,
            exact: false,
        }
    }
}

fn stage_text(parts: &CountParts) -> String {
    format!("{}{SYSTEM_SEPARATOR}{}", parts.stage_prompt, parts.schema)
}

#[cfg(test)]
mod tests {
    use std::cell::Cell;

    use super::*;
    use crate::layout::{FixedPrefix, render_plain};

    struct CharTok {
        calls: Cell<usize>,
        fail: bool,
    }

    impl Tokenizer for CharTok {
        fn render(&self, messages: &[Message]) -> Result<String, TokenizeError> {
            Ok(render_plain(messages))
        }
        fn count(&self, rendered: &str) -> Result<usize, TokenizeError> {
            if self.fail {
                return Err(TokenizeError("down".into()));
            }
            self.calls.set(self.calls.get() + 1);
            Ok(rendered.chars().count())
        }
    }

    fn step(stage: &str) -> StepContext {
        let mut s = StepContext::new(
            FixedPrefix {
                common: "common".into(),
                stage_prompt: stage.into(),
                schema: "schema".into(),
            },
            "card",
        );
        s.set_instruction("go");
        s
    }

    #[test]
    fn exact_counts_whole_prompt_and_caches_prefixes_by_key() {
        let tok = CharTok {
            calls: Cell::new(0),
            fail: false,
        };
        let mut c = Counter::new(CountEnv::default());
        let parts = CountParts::from_step(&step("stage"));
        let r = c.count(&parts, Some(&tok));
        assert!(r.exact);
        assert_eq!(r.total, render_plain(&parts.messages).chars().count());
        assert_eq!(r.session_prefix + r.stage_prefix + r.dynamic, r.total);
        assert_eq!(tok.calls.get(), 3);
        c.count(&parts, Some(&tok));
        assert_eq!(tok.calls.get(), 4, "prefixes cached");
        c.count(&CountParts::from_step(&step("other stage")), Some(&tok));
        assert_eq!(tok.calls.get(), 7, "stage prompt change invalidates");
        c.set_env(CountEnv {
            model_id: "m2".into(),
            ..Default::default()
        });
        c.count(&parts, Some(&tok));
        assert_eq!(tok.calls.get(), 10, "model change invalidates");
    }

    #[test]
    fn falls_back_to_estimate() {
        let tok = CharTok {
            calls: Cell::new(0),
            fail: true,
        };
        let mut c = Counter::new(CountEnv::default());
        let r = c.count(&CountParts::from_step(&step("stage")), Some(&tok));
        assert!(!r.exact);
        assert_eq!(r.total, r.session_prefix + r.stage_prefix + r.dynamic);
        assert!(!c.count(&CountParts::from_step(&step("s")), None).exact);
    }

    #[test]
    fn env_change_resets_calibration() {
        let mut c = Counter::new(CountEnv::default());
        c.estimator_mut().observe(10_000, 0, &"x".repeat(300));
        assert!(c.estimator().k() > Estimator::INITIAL_K);
        c.set_env(CountEnv {
            template: "v2".into(),
            ..Default::default()
        });
        assert_eq!(c.estimator().k(), Estimator::INITIAL_K);
    }
}
