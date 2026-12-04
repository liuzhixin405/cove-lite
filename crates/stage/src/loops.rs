//! Loop and no-progress detection (0003 §6).

use std::collections::{BTreeMap, HashMap};

use cl_model::ValidatedAction;
use serde_json::Value;

/// What to do with an action given how often it was repeated in this step.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Repeat {
    /// First time (or the file/workspace changed since): run it.
    Fresh,
    /// 2nd occurrence of a read-only action: do not run it, return the earlier result
    /// with a "repeated action" hint.
    Cached(String),
    /// 3rd occurrence: (cached for read-only actions) and the instruction demands a
    /// different action or `done`/`step_done`.
    Demand(Option<String>),
    /// 4th occurrence: stop.
    Stop,
}

#[derive(Clone, Debug)]
struct Entry {
    count: u32,
    /// Freshness token: file hash for `read`, workspace epoch for `search`.
    token: Option<String>,
    observation: Option<String>,
}

/// Per-step counts of (action name, normalized parameters).
#[derive(Clone, Debug, Default)]
pub struct LoopDetector {
    seen: HashMap<String, Entry>,
}

/// Canonical key: name plus parameters with sorted keys (`reason`/`notes` excluded,
/// strings trimmed).
pub fn action_key(action: &ValidatedAction) -> String {
    fn norm(value: &Value) -> Value {
        match value {
            Value::String(s) => Value::String(s.trim().to_owned()),
            Value::Object(map) => {
                let sorted: BTreeMap<String, Value> =
                    map.iter().map(|(k, v)| (k.clone(), norm(v))).collect();
                serde_json::to_value(sorted).unwrap_or(Value::Null)
            }
            Value::Array(items) => Value::Array(items.iter().map(norm).collect()),
            other => other.clone(),
        }
    }
    format!(
        "{}{}",
        action.action,
        norm(&Value::Object(action.params.clone()))
    )
}

impl LoopDetector {
    pub fn reset(&mut self) {
        self.seen.clear();
    }

    /// Counts `action`. `read_only` actions with a different `token` than last time
    /// (the file or workspace changed) start over.
    pub fn observe(
        &mut self,
        action: &ValidatedAction,
        read_only: bool,
        token: Option<String>,
    ) -> Repeat {
        let entry = self.seen.entry(action_key(action)).or_insert(Entry {
            count: 0,
            token: token.clone(),
            observation: None,
        });
        if read_only && entry.token != token {
            entry.count = 0;
            entry.token = token;
            entry.observation = None;
        }
        entry.count += 1;
        match entry.count {
            1 => Repeat::Fresh,
            2 if read_only => match &entry.observation {
                Some(obs) => Repeat::Cached(obs.clone()),
                None => Repeat::Fresh,
            },
            2 => Repeat::Fresh,
            3 => Repeat::Demand(if read_only {
                entry.observation.clone()
            } else {
                None
            }),
            _ => Repeat::Stop,
        }
    }

    /// Remembers the observation of the latest occurrence of `action`.
    pub fn remember(&mut self, action: &ValidatedAction, observation: &str) {
        if let Some(entry) = self.seen.get_mut(&action_key(action)) {
            entry.observation = Some(observation.to_owned());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn read(path: &str) -> ValidatedAction {
        cl_model::LOCATE_ACTIONS
            .validate(&json!({"action": "read", "path": path, "start": 1}))
            .unwrap()
    }

    #[test]
    fn second_third_fourth_repeat() {
        let mut d = LoopDetector::default();
        let a = read("a.rs");
        assert_eq!(d.observe(&a, true, Some("h1".into())), Repeat::Fresh);
        d.remember(&a, "obs");
        assert_eq!(
            d.observe(&a, true, Some("h1".into())),
            Repeat::Cached("obs".into())
        );
        assert_eq!(
            d.observe(&a, true, Some("h1".into())),
            Repeat::Demand(Some("obs".into()))
        );
        assert_eq!(d.observe(&a, true, Some("h1".into())), Repeat::Stop);
        // A changed file is not a repeat.
        assert_eq!(d.observe(&a, true, Some("h2".into())), Repeat::Fresh);
        // Different parameters are different actions; reason does not matter.
        let mut b = read("b.rs");
        b.reason = Some("x".into());
        assert_eq!(d.observe(&b, true, None), Repeat::Fresh);
    }
}
