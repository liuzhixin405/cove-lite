//! Priority slot table and fill algorithm (0002 §4).

use std::fmt;

use serde::{Deserialize, Serialize};

use crate::text::CostFn;

/// Slot priority; P0 must fit entirely or the call is refused.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
pub enum Priority {
    /// Layout segments 1, 2, 3, 6 and the task card's goal and current step.
    P0,
    /// Latest observation.
    P1,
    /// Facts referenced by the current step.
    P2,
    /// Target code regions (execute stage) / repo map.
    P3,
    /// Earlier observations in this step.
    P4,
    /// Other facts, failure records.
    P5,
}

/// One candidate item with progressively shorter forms (`forms[0]` is the full form).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Slot {
    pub priority: Priority,
    pub forms: Vec<String>,
    /// Extra tokens charged when the slot is placed (separator / message framing).
    pub overhead: usize,
}

impl Slot {
    pub fn new(priority: Priority, forms: Vec<String>, overhead: usize) -> Self {
        Self {
            priority,
            forms,
            overhead,
        }
    }
}

/// P0 content alone exceeds the budget: don't call the model (0002 §4 "任务过大").
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct TaskTooLarge {
    pub p0_tokens: usize,
    pub budget: usize,
}

impl fmt::Display for TaskTooLarge {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "task too large: mandatory content needs {} tokens, budget is {}",
            self.p0_tokens, self.budget
        )
    }
}

impl std::error::Error for TaskTooLarge {}

/// Outcome of [`fill`]: chosen form per slot (index-aligned with the input).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Fill {
    /// `Some(i)` = `forms[i]` placed; `None` = omitted.
    pub choices: Vec<Option<usize>>,
    /// Total estimated tokens of placed forms (including overheads).
    pub used: usize,
    /// Tokens used by P0 alone.
    pub p0: usize,
}

impl Fill {
    /// Number of non-P0 slots that were omitted entirely.
    pub fn omitted(&self) -> usize {
        self.choices.iter().filter(|c| c.is_none()).count()
    }
}

/// Fills `budget`: all P0 slots in full form first, then P1..P5 (input order within a
/// priority), each taking the first form that still fits, or omitted if none fits.
pub fn fill(slots: &[Slot], budget: usize, cost: CostFn) -> Result<Fill, TaskTooLarge> {
    let mut choices = vec![None; slots.len()];
    let mut used = 0;
    for (i, s) in slots.iter().enumerate() {
        if s.priority == Priority::P0
            && let Some(form) = s.forms.first()
        {
            used += cost(form) + s.overhead;
            choices[i] = Some(0);
        }
    }
    let p0 = used;
    if p0 > budget {
        return Err(TaskTooLarge {
            p0_tokens: p0,
            budget,
        });
    }
    for prio in [
        Priority::P1,
        Priority::P2,
        Priority::P3,
        Priority::P4,
        Priority::P5,
    ] {
        for (i, s) in slots.iter().enumerate().filter(|(_, s)| s.priority == prio) {
            for (fi, form) in s.forms.iter().enumerate() {
                let c = cost(form) + s.overhead;
                if used + c <= budget {
                    used += c;
                    choices[i] = Some(fi);
                    break;
                }
            }
        }
    }
    Ok(Fill { choices, used, p0 })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn chars(s: &str) -> usize {
        s.chars().count()
    }

    fn slot(p: Priority, forms: &[&str]) -> Slot {
        Slot::new(p, forms.iter().map(|s| s.to_string()).collect(), 1)
    }

    #[test]
    fn p0_over_budget_is_task_too_large() {
        let err = fill(&[slot(Priority::P0, &["0123456789"])], 5, &chars).unwrap_err();
        assert_eq!(
            err,
            TaskTooLarge {
                p0_tokens: 11,
                budget: 5
            }
        );
    }

    #[test]
    fn higher_priority_gets_fuller_forms() {
        let slots = [
            slot(Priority::P5, &["5555555555", "5"]),
            slot(Priority::P0, &["000"]),
            slot(Priority::P1, &["1111111111", "11"]),
        ];
        let f = fill(&slots, 20, &chars).unwrap();
        // P0: 4, P1 full: 11, P5 short: 2.
        assert_eq!(f.choices, vec![Some(1), Some(0), Some(0)]);
        assert_eq!(f.used, 17);
    }

    #[test]
    fn never_exceeds_budget_across_combinations() {
        let forms = [
            vec!["x".repeat(40), "x".repeat(10), "x".to_string()],
            vec!["y".repeat(25), "y".repeat(5)],
            vec!["z".repeat(7)],
        ];
        let prios = [Priority::P1, Priority::P3, Priority::P4, Priority::P5];
        for budget in [10usize, 20, 33, 50, 80, 200] {
            for seed in 0..64usize {
                let mut slots = vec![slot(Priority::P0, &["pppp"])];
                for j in 0..6 {
                    let f = &forms[(seed + j) % forms.len()];
                    slots.push(Slot::new(prios[(seed / 3 + j) % prios.len()], f.clone(), 1));
                }
                let f = fill(&slots, budget, &chars).unwrap();
                let total: usize = slots
                    .iter()
                    .zip(&f.choices)
                    .filter_map(|(s, c)| c.map(|i| chars(&s.forms[i]) + s.overhead))
                    .sum();
                assert_eq!(total, f.used);
                assert!(total <= budget);
            }
        }
    }
}
