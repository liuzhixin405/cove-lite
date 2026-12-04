//! Deterministic statistics: bootstrap over tasks (0007 §6), percentiles.

/// Fixed seed so that reports are reproducible.
pub const BOOTSTRAP_SEED: u64 = 0x5EED_C0FE_2026_1204;
pub const BOOTSTRAP_RESAMPLES: usize = 1000;

/// SplitMix64: tiny, well-distributed, reproducible across platforms.
#[derive(Debug, Clone)]
pub struct Rng(u64);

impl Rng {
    pub fn new(seed: u64) -> Rng {
        Rng(seed)
    }

    pub fn next_u64(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^ (z >> 31)
    }

    /// Uniform index in `0..n` (n > 0), rejection-sampled to avoid modulo bias.
    pub fn below(&mut self, n: usize) -> usize {
        let n = n as u64;
        let zone = u64::MAX - (u64::MAX % n);
        loop {
            let x = self.next_u64();
            if x < zone {
                return (x % n) as usize;
            }
        }
    }
}

pub fn mean(v: &[f64]) -> Option<f64> {
    if v.is_empty() {
        None
    } else {
        Some(v.iter().sum::<f64>() / v.len() as f64)
    }
}

/// Linear-interpolated percentile (`q` in 0..=1) of an unsorted slice.
pub fn percentile(v: &[f64], q: f64) -> Option<f64> {
    if v.is_empty() {
        return None;
    }
    let mut s = v.to_vec();
    s.sort_by(|a, b| a.total_cmp(b));
    let pos = q.clamp(0.0, 1.0) * (s.len() - 1) as f64;
    let lo = pos.floor() as usize;
    let hi = pos.ceil() as usize;
    Some(s[lo] + (s[hi] - s[lo]) * (pos - lo as f64))
}

#[derive(Debug, Clone, Copy, PartialEq, serde::Serialize, serde::Deserialize)]
pub struct Ci {
    pub mean: f64,
    pub lo: f64,
    pub hi: f64,
    pub n: usize,
}

impl Ci {
    pub fn excludes_zero(&self) -> bool {
        self.lo > 0.0 || self.hi < 0.0
    }
}

/// Percentile bootstrap 95% CI of the mean of per-task values (resampling tasks).
pub fn bootstrap_mean_ci(values: &[f64], resamples: usize, seed: u64) -> Option<Ci> {
    let m = mean(values)?;
    let n = values.len();
    let mut rng = Rng::new(seed);
    let mut means = Vec::with_capacity(resamples);
    for _ in 0..resamples {
        let mut sum = 0.0;
        for _ in 0..n {
            sum += values[rng.below(n)];
        }
        means.push(sum / n as f64);
    }
    Some(Ci {
        mean: m,
        lo: percentile(&means, 0.025)?,
        hi: percentile(&means, 0.975)?,
        n,
    })
}

pub fn bootstrap_default(values: &[f64]) -> Option<Ci> {
    bootstrap_mean_ci(values, BOOTSTRAP_RESAMPLES, BOOTSTRAP_SEED)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bootstrap_is_deterministic() {
        let v = [0.0, 1.0, 1.0, 0.333, 0.667, 1.0, 0.0, 0.5];
        assert_eq!(bootstrap_default(&v), bootstrap_default(&v));
        assert_ne!(
            bootstrap_mean_ci(&v, 1000, 1),
            bootstrap_mean_ci(&v, 1000, 2)
        );
    }

    #[test]
    fn bootstrap_known_answers() {
        let c = bootstrap_default(&[0.5; 10]).unwrap();
        assert_eq!((c.mean, c.lo, c.hi), (0.5, 0.5, 0.5));
        assert!(!bootstrap_default(&[0.0; 10]).unwrap().excludes_zero());
        // 50 zeros + 50 ones: mean 0.5, SE = 0.05, so the 95% CI is about 0.5 ± 0.098.
        let mut v = vec![0.0; 50];
        v.extend(vec![1.0; 50]);
        let c = bootstrap_default(&v).unwrap();
        assert!((c.mean - 0.5).abs() < 1e-12);
        assert!((c.lo - 0.402).abs() < 0.03, "{c:?}");
        assert!((c.hi - 0.598).abs() < 0.03, "{c:?}");
        assert!(c.excludes_zero());
        assert!(bootstrap_default(&[]).is_none());
    }

    #[test]
    fn percentiles() {
        let v = [5.0, 1.0, 3.0, 2.0, 4.0];
        assert_eq!(percentile(&v, 0.5), Some(3.0));
        assert_eq!(percentile(&v, 0.9), Some(4.6));
        assert_eq!(percentile(&[7.0], 0.9), Some(7.0));
    }

    #[test]
    fn rng_below_in_range() {
        let mut r = Rng::new(1);
        let mut seen = [0usize; 3];
        for _ in 0..3000 {
            seen[r.below(3)] += 1;
        }
        assert!(seen.iter().all(|c| *c > 900), "{seen:?}");
    }
}
