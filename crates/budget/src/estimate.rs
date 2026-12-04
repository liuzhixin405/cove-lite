//! Conservative token estimator for the dynamic tail (0002 §2).

use serde::{Deserialize, Serialize};

/// True for CJK ideographs, kana, Hangul and full-width forms (counted as 1 token each).
pub fn is_cjk(c: char) -> bool {
    matches!(c as u32,
        0x3000..=0x303F   // CJK symbols & punctuation
        | 0x3040..=0x30FF // Hiragana, Katakana
        | 0x3400..=0x4DBF // Ext A
        | 0x4E00..=0x9FFF // Unified ideographs
        | 0xAC00..=0xD7AF // Hangul syllables
        | 0xF900..=0xFAFF // Compatibility ideographs
        | 0xFF00..=0xFFEF // Half/full-width forms
        | 0x20000..=0x2FA1F // Ext B.. and compatibility supplement
    )
}

/// Splits `s` into (CJK char count, UTF-8 bytes of all other chars).
pub fn split_cjk(s: &str) -> (usize, usize) {
    s.chars().fold((0, 0), |(cjk, bytes), c| {
        if is_cjk(c) {
            (cjk + 1, bytes)
        } else {
            (cjk, bytes + c.len_utf8())
        }
    })
}

/// Bytes-times-k estimator with EMA calibration.
///
/// `estimate` is the assembly-time count: `ceil(cjk + bytes * k * 1.1)`.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Estimator {
    initial_k: f64,
    k: f64,
}

impl Default for Estimator {
    fn default() -> Self {
        Self::new()
    }
}

impl Estimator {
    /// Conservative starting k (tokens per non-CJK byte).
    pub const INITIAL_K: f64 = 1.0 / 3.0;
    /// EMA weight of a new sample.
    pub const EMA_WEIGHT: f64 = 0.3;
    /// Safety factor applied to k during assembly.
    pub const ASSEMBLE_FACTOR: f64 = 1.1;

    pub fn new() -> Self {
        Self::with_initial(Self::INITIAL_K)
    }

    pub fn with_initial(initial_k: f64) -> Self {
        Self {
            initial_k,
            k: initial_k,
        }
    }

    /// Current k.
    pub fn k(&self) -> f64 {
        self.k
    }

    /// Restores k to its initial value (used when the cache-validity key changes).
    pub fn reset(&mut self) {
        self.k = self.initial_k;
    }

    /// Assembly-time estimate (uses `k * 1.1`; rounds up).
    pub fn estimate(&self, s: &str) -> usize {
        let (cjk, bytes) = split_cjk(s);
        // The epsilon keeps float noise (e.g. 11.000000000000002) from adding a token.
        let other = (bytes as f64 * self.k * Self::ASSEMBLE_FACTOR - 1e-9)
            .ceil()
            .max(0.0);
        cjk + other as usize
    }

    /// Updates k from a server-reported prompt size.
    ///
    /// `sample = (prompt_tokens - prefix_tokens - cjk_chars(dynamic)) / non_cjk_bytes(dynamic)`;
    /// `k = clamp(0.7 k + 0.3 sample, 0.5 k0, 3 k0)`. Returns the new k, or `None` if the
    /// sample is unusable (no non-CJK bytes, or the reported size doesn't exceed the known part).
    pub fn observe(
        &mut self,
        prompt_tokens: usize,
        prefix_tokens: usize,
        dynamic: &str,
    ) -> Option<f64> {
        let (cjk, bytes) = split_cjk(dynamic);
        let known = prefix_tokens + cjk;
        if bytes == 0 || prompt_tokens <= known {
            return None;
        }
        let sample = (prompt_tokens - known) as f64 / bytes as f64;
        let next = (1.0 - Self::EMA_WEIGHT) * self.k + Self::EMA_WEIGHT * sample;
        self.k = next.clamp(0.5 * self.initial_k, 3.0 * self.initial_k);
        Some(self.k)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counts_cjk_as_one_token_each() {
        let e = Estimator::new();
        assert_eq!(e.estimate("中文字符"), 4);
        // 30 ASCII bytes * 1/3 * 1.1 = 11 tokens.
        assert_eq!(e.estimate(&"a".repeat(30)), 11);
        assert_eq!(e.estimate("中a"), 2);
    }

    #[test]
    fn ema_update_and_clamps() {
        let mut e = Estimator::new();
        let text = "x".repeat(300);
        // Sample k = (200 - 100) / 300 = 1/3 -> unchanged.
        assert!((e.observe(200, 100, &text).unwrap() - 1.0 / 3.0).abs() < 1e-9);
        // Sample k = 0.5 -> 0.7/3 + 0.15.
        let k = e.observe(250, 100, &text).unwrap();
        assert!((k - (0.7 / 3.0 + 0.15)).abs() < 1e-9);
        // Huge samples clamp at 3 * k0 = 1.0.
        for _ in 0..50 {
            e.observe(100_000, 0, &text);
        }
        assert!((e.k() - 1.0).abs() < 1e-9);
        // Tiny samples clamp at 0.5 * k0.
        for _ in 0..50 {
            e.observe(101, 100, &text);
        }
        assert!((e.k() - 1.0 / 6.0).abs() < 1e-9);
        e.reset();
        assert!((e.k() - 1.0 / 3.0).abs() < 1e-9);
    }

    #[test]
    fn unusable_samples_are_ignored() {
        let mut e = Estimator::new();
        assert_eq!(e.observe(10, 100, "abc"), None);
        assert_eq!(e.observe(500, 100, "全是中文"), None);
        assert!((e.k() - Estimator::INITIAL_K).abs() < 1e-12);
    }
}
