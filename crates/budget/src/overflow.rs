//! Overflow and truncation decisions (0002 §7) as a pure function.

use serde::{Deserialize, Serialize};

use crate::formula::Budget;

/// Signals from one model call (sources: 0006).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct CallSignals {
    /// HTTP status; `None` or 2xx = success.
    pub http_status: Option<u16>,
    /// Raw error text (empty on success).
    pub error_text: String,
    /// The error matched a pattern recorded (tested) for this server.
    pub known_overflow_pattern: bool,
    /// Actual window parsed from a known-pattern error, if any.
    pub parsed_window: Option<usize>,
    /// Server-reported prompt tokens (`prompt_tokens` / Ollama `prompt_eval_count`).
    pub reported_prompt_tokens: Option<usize>,
    /// Local count of the prompt.
    pub local_count: usize,
    /// Whether `local_count` is exact.
    pub local_exact: bool,
    pub finish_reason: Option<String>,
    /// Consecutive `finish_reason = length` responses, including this one.
    pub consecutive_length_truncations: u32,
    /// This call already was the one-time retry for an overflow/truncation condition.
    pub is_retry: bool,
}

/// What the caller should do.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum OverflowAction {
    /// Nothing wrong.
    Proceed,
    /// Known overflow: set W to `new_window`, recompute T, retry once.
    Overflow { new_window: usize },
    /// Generic overflow keywords only: keep W, reassemble at `retry_target` (75% T), retry once.
    SuspectedOverflow { retry_target: usize },
    /// Exact count shows the server truncated input: discard result, set W ≈ `new_window`
    /// (reported + R + M), retry once and tell the user the window is smaller than expected.
    SilentTruncation { new_window: usize },
    /// Estimated count deviates > 30% from the report: log and ask the user to check the window.
    WarnOnly { reported: usize, local: usize },
    /// Reply cut by `max_tokens`: ask the model for a smaller action.
    ResponseTruncated,
    /// Give up and report `reason` (original error text where applicable).
    Fail { reason: String },
}

/// Generic overflow keywords (context, length, token, exceed …).
pub fn mentions_overflow_keywords(text: &str) -> bool {
    let t = text.to_ascii_lowercase();
    ["context", "length", "token", "exceed"]
        .iter()
        .any(|k| t.contains(k))
}

/// Decides how to handle a call outcome.
///
/// Precedence on success: silent truncation > response truncation > estimate warning.
pub fn decide(sig: &CallSignals, budget: &Budget) -> OverflowAction {
    let failed = sig.http_status.is_some_and(|s| !(200..300).contains(&s));
    if failed {
        let fail = || OverflowAction::Fail {
            reason: format!("HTTP {}: {}", sig.http_status.unwrap_or(0), sig.error_text),
        };
        if sig.http_status != Some(400) || sig.is_retry {
            return fail();
        }
        if sig.known_overflow_pattern
            && let Some(w) = sig.parsed_window
        {
            return OverflowAction::Overflow { new_window: w };
        }
        if sig.known_overflow_pattern || mentions_overflow_keywords(&sig.error_text) {
            return OverflowAction::SuspectedOverflow {
                retry_target: budget.target * 3 / 4,
            };
        }
        return fail();
    }

    if let Some(reported) = sig.reported_prompt_tokens
        && sig.local_exact
        && reported * 10 < sig.local_count * 9
    {
        return if sig.is_retry {
            OverflowAction::Fail {
                reason: format!(
                    "server still truncates input: reported {reported} < local {}",
                    sig.local_count
                ),
            }
        } else {
            OverflowAction::SilentTruncation {
                new_window: reported + budget.reply_reserve + budget.margin,
            }
        };
    }

    if sig.finish_reason.as_deref() == Some("length") {
        return if sig.consecutive_length_truncations >= 2 {
            OverflowAction::Fail {
                reason: "response truncated twice in a row".into(),
            }
        } else {
            OverflowAction::ResponseTruncated
        };
    }

    if let Some(reported) = sig.reported_prompt_tokens
        && !sig.local_exact
        && sig.local_count > 0
        && reported.abs_diff(sig.local_count) * 10 > sig.local_count * 3
    {
        return OverflowAction::WarnOnly {
            reported,
            local: sig.local_count,
        };
    }
    OverflowAction::Proceed
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formula::BudgetParams;

    fn budget() -> Budget {
        Budget::new(32_000, &BudgetParams::default())
    }

    fn err400(text: &str, known: bool, window: Option<usize>) -> CallSignals {
        CallSignals {
            http_status: Some(400),
            error_text: text.into(),
            known_overflow_pattern: known,
            parsed_window: window,
            ..Default::default()
        }
    }

    fn ok(reported: usize, local: usize, exact: bool) -> CallSignals {
        CallSignals {
            http_status: Some(200),
            reported_prompt_tokens: Some(reported),
            local_count: local,
            local_exact: exact,
            finish_reason: Some("stop".into()),
            ..Default::default()
        }
    }

    #[test]
    fn decision_table() {
        let b = budget();
        let rows: Vec<(CallSignals, OverflowAction)> = vec![
            (
                err400("n_ctx 8192 exceeded", true, Some(8_192)),
                OverflowAction::Overflow { new_window: 8_192 },
            ),
            (
                err400("prompt exceeds context length", false, None),
                OverflowAction::SuspectedOverflow {
                    retry_target: 12_675,
                },
            ),
            (
                CallSignals {
                    is_retry: true,
                    ..err400("too many tokens", false, None)
                },
                OverflowAction::Fail {
                    reason: "HTTP 400: too many tokens".into(),
                },
            ),
            (
                err400("bad json", false, None),
                OverflowAction::Fail {
                    reason: "HTTP 400: bad json".into(),
                },
            ),
            (
                CallSignals {
                    http_status: Some(500),
                    ..err400("context", true, Some(1))
                },
                OverflowAction::Fail {
                    reason: "HTTP 500: context".into(),
                },
            ),
            (
                ok(4_096, 10_000, true),
                OverflowAction::SilentTruncation { new_window: 10_096 },
            ),
            (ok(9_100, 10_000, true), OverflowAction::Proceed),
            (
                ok(4_096, 10_000, false),
                OverflowAction::WarnOnly {
                    reported: 4_096,
                    local: 10_000,
                },
            ),
            (ok(8_000, 10_000, false), OverflowAction::Proceed),
            (
                CallSignals {
                    finish_reason: Some("length".into()),
                    consecutive_length_truncations: 1,
                    ..ok(9_500, 10_000, true)
                },
                OverflowAction::ResponseTruncated,
            ),
            (
                CallSignals {
                    finish_reason: Some("length".into()),
                    consecutive_length_truncations: 2,
                    ..ok(9_500, 10_000, true)
                },
                OverflowAction::Fail {
                    reason: "response truncated twice in a row".into(),
                },
            ),
        ];
        for (i, (sig, want)) in rows.into_iter().enumerate() {
            assert_eq!(decide(&sig, &b), want, "row {i}");
        }
        assert!(matches!(
            decide(
                &CallSignals {
                    is_retry: true,
                    ..ok(4_096, 10_000, true)
                },
                &b
            ),
            OverflowAction::Fail { .. }
        ));
    }
}
