//! Verdicts (0007 §4) and the void rule.

use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Verdict {
    Pass,
    Fail,
    Invalid,
}

impl Verdict {
    pub fn as_str(self) -> &'static str {
        match self {
            Verdict::Pass => "pass",
            Verdict::Fail => "fail",
            Verdict::Invalid => "invalid",
        }
    }
}

/// What the pipeline observed for one run.
#[derive(Debug, Clone, Default)]
pub struct Observed {
    /// Infra error (repo missing, worktree/setup failure, command could not start, IO error).
    pub infra_error: Option<String>,
    pub agent_timed_out: bool,
    /// One entry per judge command that ran: succeeded?
    pub judge_ok: Vec<bool>,
    pub judge_expected: usize,
    pub check_ok: Vec<bool>,
    pub check_expected: usize,
}

/// pass = every judge and check command ran and succeeded and the agent finished in time;
/// invalid = infrastructure error; otherwise fail.
pub fn decide(o: &Observed) -> Verdict {
    if o.infra_error.is_some() {
        return Verdict::Invalid;
    }
    let all = |ok: &[bool], expected: usize| ok.len() == expected && ok.iter().all(|b| *b);
    if !o.agent_timed_out
        && all(&o.judge_ok, o.judge_expected)
        && all(&o.check_ok, o.check_expected)
    {
        Verdict::Pass
    } else {
        Verdict::Fail
    }
}

pub const VOID_INVALID_RATIO: f64 = 0.10;

/// Fraction of invalid runs, and whether that makes the whole evaluation void (> 10%).
pub fn void_rule(verdicts: &[Verdict]) -> (f64, bool) {
    if verdicts.is_empty() {
        return (0.0, true);
    }
    let invalid = verdicts.iter().filter(|v| **v == Verdict::Invalid).count();
    let ratio = invalid as f64 / verdicts.len() as f64;
    (ratio, ratio > VOID_INVALID_RATIO)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn obs(judge: &[bool], check: &[bool]) -> Observed {
        Observed {
            judge_ok: judge.to_vec(),
            judge_expected: judge.len(),
            check_ok: check.to_vec(),
            check_expected: check.len(),
            ..Default::default()
        }
    }

    #[test]
    fn verdicts() {
        assert_eq!(decide(&obs(&[true], &[true, true])), Verdict::Pass);
        assert_eq!(decide(&obs(&[true], &[])), Verdict::Pass);
        assert_eq!(decide(&obs(&[false], &[true])), Verdict::Fail);
        assert_eq!(decide(&obs(&[true], &[true, false])), Verdict::Fail);
        let mut o = obs(&[true], &[true]);
        o.agent_timed_out = true;
        assert_eq!(decide(&o), Verdict::Fail);
        let mut o = obs(&[true], &[true]);
        o.infra_error = Some("setup failed".into());
        assert_eq!(decide(&o), Verdict::Invalid);
        // A command group stopped early (not all ran) cannot pass.
        let mut o = obs(&[true], &[true]);
        o.check_expected = 2;
        assert_eq!(decide(&o), Verdict::Fail);
    }

    #[test]
    fn void_threshold() {
        use Verdict::*;
        let mut v = vec![Pass; 9];
        v.push(Invalid);
        assert_eq!(void_rule(&v), (0.1, false));
        let mut v = vec![Fail; 8];
        v.extend([Invalid, Invalid]);
        assert!(void_rule(&v).1);
        assert!(void_rule(&[]).1);
    }
}
