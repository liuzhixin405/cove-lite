//! Budget formula (0002 §1) and per-tier parameters (0002 §5, §6, §9).
//!
//! All quantities are in tokens; "1k" is 1000.

use serde::{Deserialize, Serialize};

/// Window used when nothing else is known (0002 §1 item 4).
pub const DEFAULT_WINDOW: usize = 32_000;
/// Default speed cap S (0002 §8, MVP fixed value).
pub const DEFAULT_SPEED_CAP: usize = 60_000;
/// Default occupancy coefficient applied to U (0002 §1).
pub const DEFAULT_OCCUPANCY: f64 = 0.65;

/// Where the effective window W came from.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum WindowSource {
    Configured,
    Reported,
    ModelTable,
    Default,
}

/// Picks W: configured > server-reported > model-table default > 32k.
/// Zero values are treated as absent.
pub fn select_window(
    configured: Option<usize>,
    reported: Option<usize>,
    model_default: Option<usize>,
) -> (usize, WindowSource) {
    let pick = |v: Option<usize>| v.filter(|&w| w > 0);
    if let Some(w) = pick(configured) {
        (w, WindowSource::Configured)
    } else if let Some(w) = pick(reported) {
        (w, WindowSource::Reported)
    } else if let Some(w) = pick(model_default) {
        (w, WindowSource::ModelTable)
    } else {
        (DEFAULT_WINDOW, WindowSource::Default)
    }
}

/// Tunable inputs of the formula.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct BudgetParams {
    /// Coefficient applied to U (0.65 initially; calibrated by evaluation).
    pub occupancy: f64,
    /// Speed cap S.
    pub speed_cap: usize,
}

impl Default for BudgetParams {
    fn default() -> Self {
        Self {
            occupancy: DEFAULT_OCCUPANCY,
            speed_cap: DEFAULT_SPEED_CAP,
        }
    }
}

/// Parameter bucket chosen by T (not by window name): `<24k`, `24k..48k`, `>=48k`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Tier {
    Small,
    Medium,
    Large,
}

impl Tier {
    /// Bucket for a target occupancy T.
    pub fn from_target(target: usize) -> Self {
        if target < 24_000 {
            Tier::Small
        } else if target < 48_000 {
            Tier::Medium
        } else {
            Tier::Large
        }
    }

    /// Per-tier defaults (0002 §5 masking, §6 read/search).
    pub fn params(self) -> TierParams {
        match self {
            Tier::Small => TierParams {
                mask_keep: 2,
                mask_batch: 2,
                read_lines: 100,
                search_max_hits: 20,
            },
            Tier::Medium => TierParams {
                mask_keep: 4,
                mask_batch: 2,
                read_lines: 150,
                search_max_hits: 30,
            },
            Tier::Large => TierParams {
                mask_keep: 6,
                mask_batch: 3,
                read_lines: 200,
                search_max_hits: 50,
            },
        }
    }
}

/// Tier-dependent parameters.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct TierParams {
    /// K: raw observations kept per step.
    pub mask_keep: usize,
    /// Observations masked per masking batch.
    pub mask_batch: usize,
    /// Default `read` line count.
    pub read_lines: usize,
    /// Max search matches shown before falling back to per-file counts.
    pub search_max_hits: usize,
}

/// Result of the budget formula for one effective window.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct Budget {
    /// W.
    pub window: usize,
    /// R = clamp(W/8, 4k, 12k); also the request's `max_tokens`.
    pub reply_reserve: usize,
    /// M = clamp(W/16, 1k, 4k).
    pub margin: usize,
    /// U = W - R - M (saturating).
    pub usable: usize,
    /// T = min(occupancy * U, S).
    pub target: usize,
    /// L = clamp(T/8, 1.5k, 12k): per-tool-result cap.
    pub tool_limit: usize,
    pub tier: Tier,
    pub params: TierParams,
}

impl Budget {
    /// Applies the 0002 §1 formula to window `window`.
    pub fn new(window: usize, params: &BudgetParams) -> Self {
        let reply_reserve = (window / 8).clamp(4_000, 12_000);
        let margin = (window / 16).clamp(1_000, 4_000);
        let usable = window.saturating_sub(reply_reserve + margin);
        // Small epsilon guards against 0.65 * 52000 = 33799.999...
        let scaled = (params.occupancy * usable as f64 + 1e-6).floor().max(0.0) as usize;
        let target = scaled.min(params.speed_cap);
        Self::with_target(window, reply_reserve, margin, usable, target)
    }

    /// Same W/R/M/U with T scaled by `factor` (e.g. 0.75 for a suspected-overflow retry);
    /// L and tier are recomputed from the new T.
    pub fn scaled_target(&self, factor: f64) -> Self {
        let target = (self.target as f64 * factor + 1e-6).floor().max(0.0) as usize;
        Self::with_target(
            self.window,
            self.reply_reserve,
            self.margin,
            self.usable,
            target,
        )
    }

    fn with_target(
        window: usize,
        reply_reserve: usize,
        margin: usize,
        usable: usize,
        target: usize,
    ) -> Self {
        let tier = Tier::from_target(target);
        Self {
            window,
            reply_reserve,
            margin,
            usable,
            target,
            tool_limit: (target / 8).clamp(1_500, 12_000),
            tier,
            params: tier.params(),
        }
    }

    /// Share cap for segments 1–3 (12% T; exceeding it is only a diagnostic).
    pub fn fixed_prefix_cap(&self) -> usize {
        self.target * 12 / 100
    }

    /// Share cap for the task card (15% T).
    pub fn task_card_cap(&self) -> usize {
        self.target * 15 / 100
    }

    /// Share cap for the trailing instruction (5% T).
    pub fn instruction_cap(&self) -> usize {
        self.target * 5 / 100
    }

    /// "Observations and code" share: T minus the three caps above.
    pub fn observation_share(&self) -> usize {
        self.target - self.fixed_prefix_cap() - self.task_card_cap() - self.instruction_cap()
    }

    /// Repo-map budget in clarify/locate: 1/4 of the observation share (0002 §9).
    pub fn repo_map_budget(&self) -> usize {
        self.observation_share() / 4
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn b(w: usize) -> Budget {
        Budget::new(w, &BudgetParams::default())
    }

    #[test]
    fn window_selection_order() {
        assert_eq!(
            select_window(Some(8_000), Some(16_000), Some(64_000)),
            (8_000, WindowSource::Configured)
        );
        assert_eq!(
            select_window(None, Some(16_000), Some(64_000)),
            (16_000, WindowSource::Reported)
        );
        assert_eq!(
            select_window(Some(0), None, Some(64_000)),
            (64_000, WindowSource::ModelTable)
        );
        assert_eq!(
            select_window(None, None, None),
            (32_000, WindowSource::Default)
        );
    }

    #[test]
    fn matches_0002_tables() {
        // (W, R, M, T, L, tier)
        let rows = [
            (8_000, 4_000, 1_000, 1_950, 1_500, Tier::Small),
            (32_000, 4_000, 2_000, 16_900, 2_112, Tier::Small),
            (32_768, 4_096, 2_048, 17_305, 2_163, Tier::Small),
            (48_000, 6_000, 3_000, 25_350, 3_168, Tier::Medium),
            (64_000, 8_000, 4_000, 33_800, 4_225, Tier::Medium),
            (128_000, 12_000, 4_000, 60_000, 7_500, Tier::Large),
            (1_000_000, 12_000, 4_000, 60_000, 7_500, Tier::Large),
        ];
        for (w, r, m, t, l, tier) in rows {
            let got = b(w);
            assert_eq!(
                (
                    got.reply_reserve,
                    got.margin,
                    got.target,
                    got.tool_limit,
                    got.tier
                ),
                (r, m, t, l, tier),
                "W={w}"
            );
            assert_eq!(got.usable, w - r - m);
        }
        // 0002 §9 share examples (approximate values in the doc).
        let b32 = b(32_000);
        assert_eq!(b32.fixed_prefix_cap(), 2_028);
        assert_eq!(b32.task_card_cap(), 2_535);
        assert_eq!(b32.observation_share(), 11_492);
        assert_eq!(b32.repo_map_budget(), 2_873);
        assert_eq!(b(128_000).task_card_cap(), 9_000);
    }

    #[test]
    fn tiny_window_saturates() {
        let got = b(2_000);
        assert_eq!(got.usable, 0);
        assert_eq!(got.target, 0);
    }

    #[test]
    fn speed_cap_and_coefficient_are_configurable() {
        let p = BudgetParams {
            occupancy: 0.5,
            speed_cap: 20_000,
        };
        assert_eq!(Budget::new(64_000, &p).target, 20_000);
        assert_eq!(Budget::new(32_000, &p).target, 13_000);
    }

    #[test]
    fn scaled_target_recomputes_tier() {
        let s = b(128_000).scaled_target(0.75);
        assert_eq!(s.target, 45_000);
        assert_eq!(s.tier, Tier::Medium);
        assert_eq!(s.window, 128_000);
    }
}
