//! Per-run metrics extracted from the agent's `events.jsonl` (0004 §5, 0007 §6).
//!
//! Each line: `{"seq","t","stage","step","kind","data":{...}}`. `data` is read with the
//! same types cove-lite writes ([`cl_state::records`]):
//!
//! | kind | read |
//! |---|---|
//! | `model_call` ([`ModelCallData`]) | calls per `stage`; input = `input_tokens` (server) else `input_tokens_est`; `output_tokens`; `cache_n` / `prompt_n`; `schema` |
//! | `action` ([`ActionData`]) | `valid = false` → format error; name `action.action`; `notes` / `verify` / `finish` of the action object |
//! | `observation` ([`ObservationData`]) | `tool = edit`: `match` (`exact` \| `whitespace`) or a match failure `error_code`; `error_code = stale_read` |
//! | `check` ([`CheckData`]) | runs and passes |
//! | `state_change` ([`TaskEndData`]) | `outcome` (last wins), `stop_reason` |
//!
//! Missing events file → all `None`.

use std::collections::BTreeMap;

use cl_state::records::{EDIT_MATCH_FAILURES, FORMAT_ERROR_CODES};
use cl_state::{ActionData, CheckData, ModelCallData, ObservationData, TaskEndData};
use serde::{Deserialize, Serialize};
use serde_json::Value;

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct CountError {
    pub n: usize,
    pub min: f64,
    pub median: f64,
    pub max: f64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Metrics {
    pub events: Option<u64>,
    pub events_parse_errors: Option<u64>,
    pub model_calls: Option<u64>,
    pub model_calls_by_stage: Option<BTreeMap<String, u64>>,
    pub input_tokens: Option<u64>,
    pub output_tokens: Option<u64>,
    pub max_input_tokens: Option<u64>,
    /// estimated / reported input tokens.
    pub count_error: Option<CountError>,
    pub cache_hit_ratio: Option<f64>,
    pub cache_hit_ratio_same_step: Option<f64>,
    pub cache_hit_ratio_cross_stage: Option<f64>,
    pub format_errors: Option<u64>,
    pub stops: Option<BTreeMap<String, u64>>,
    pub edit_exact: Option<u64>,
    pub edit_whitespace: Option<u64>,
    pub edit_failed: Option<u64>,
    pub stale_read: Option<u64>,
    pub actions: Option<u64>,
    pub actions_with_notes: Option<u64>,
    pub actions_with_verify: Option<u64>,
    pub actions_with_finish: Option<u64>,
    pub note_calls: Option<u64>,
    pub step_done_calls: Option<u64>,
    pub agent_outcome: Option<String>,
    pub last_stage: Option<String>,
    pub last_stop_reason: Option<String>,
    /// The action schema mode of the model calls (`flat` / `oneof`).
    #[serde(default)]
    pub schema: Option<String>,
    #[serde(default)]
    pub checks: Option<u64>,
    #[serde(default)]
    pub checks_passed: Option<u64>,
}

fn typed<T: serde::de::DeserializeOwned + Default>(data: &Value) -> T {
    serde_json::from_value(data.clone()).unwrap_or_default()
}

impl Metrics {
    pub fn from_events(text: &str) -> Metrics {
        let mut events = 0u64;
        let mut parse_errors = 0u64;
        let mut calls = 0u64;
        let mut by_stage: BTreeMap<String, u64> = BTreeMap::new();
        let (mut input_total, mut input_any) = (0u64, false);
        let (mut output_total, mut output_any) = (0u64, false);
        let mut max_input: Option<u64> = None;
        let mut ratios = Vec::new();
        let (mut cache_n, mut prompt_n) = (0u64, 0u64);
        let (mut same_c, mut same_p) = (0u64, 0u64);
        let (mut cross_c, mut cross_p) = (0u64, 0u64);
        let mut cache_any = false;
        let mut prev_call: Option<(String, Option<u64>)> = None;
        let mut format_errors = 0u64;
        let mut stops: BTreeMap<String, u64> = BTreeMap::new();
        let (mut exact, mut ws, mut failed, mut stale) = (0u64, 0u64, 0u64, 0u64);
        let (mut actions, mut with_notes, mut with_verify, mut with_finish) =
            (0u64, 0u64, 0u64, 0u64);
        let (mut note_calls, mut step_done) = (0u64, 0u64);
        let (mut checks, mut checks_passed) = (0u64, 0u64);
        let mut schema = None;
        let mut outcome = None;
        let mut last_stage = None;
        let mut last_stop = None;

        for line in text.lines() {
            if line.trim().is_empty() {
                continue;
            }
            let ev: Value = match serde_json::from_str(line) {
                Ok(v) => v,
                Err(_) => {
                    parse_errors += 1;
                    continue;
                }
            };
            events += 1;
            let kind = ev.get("kind").and_then(Value::as_str).unwrap_or("");
            let data = ev.get("data").cloned().unwrap_or(Value::Null);
            let stage = ev
                .get("stage")
                .and_then(Value::as_str)
                .unwrap_or("unknown")
                .to_string();
            let step = ev.get("step").and_then(Value::as_u64);
            last_stage = Some(stage.clone());

            match kind {
                "model_call" => {
                    let d: ModelCallData = typed(&data);
                    calls += 1;
                    *by_stage.entry(stage.clone()).or_default() += 1;
                    if d.schema.is_some() {
                        schema = d.schema.clone();
                    }
                    if let Some(inp) = d.input_tokens.or(d.input_tokens_est) {
                        input_any = true;
                        input_total += inp;
                        max_input = Some(max_input.map_or(inp, |m| m.max(inp)));
                    }
                    if let (Some(e), Some(r)) = (d.input_tokens_est, d.input_tokens)
                        && r > 0
                    {
                        ratios.push(e as f64 / r as f64);
                    }
                    if let Some(o) = d.output_tokens {
                        output_any = true;
                        output_total += o;
                    }
                    let key = (stage, step);
                    if let (Some(c), Some(p)) = (d.cache_n, d.prompt_n) {
                        cache_any = true;
                        cache_n += c;
                        prompt_n += p;
                        if prev_call.as_ref() == Some(&key) {
                            same_c += c;
                            same_p += p;
                        } else if prev_call.is_some() {
                            cross_c += c;
                            cross_p += p;
                        }
                    }
                    prev_call = Some(key);
                }
                "action" => {
                    let d: ActionData = typed(&data);
                    if !d.valid {
                        if d.error_code
                            .as_deref()
                            .is_none_or(|c| FORMAT_ERROR_CODES.contains(&c))
                        {
                            format_errors += 1;
                        }
                        continue;
                    }
                    actions += 1;
                    match d.name() {
                        Some("note") => note_calls += 1,
                        Some("step_done") => step_done += 1,
                        _ => {}
                    }
                    with_notes += u64::from(d.has("notes"));
                    with_verify += u64::from(d.has("verify"));
                    with_finish += u64::from(d.has("finish"));
                }
                "observation" => {
                    let d: ObservationData = typed(&data);
                    let code = d.error_code.as_deref().unwrap_or("");
                    if code == "stale_read" {
                        stale += 1;
                    }
                    if d.tool == "edit" {
                        match d.match_kind.as_deref() {
                            Some("exact") => exact += 1,
                            Some("whitespace") => ws += 1,
                            _ if EDIT_MATCH_FAILURES.contains(&code) => failed += 1,
                            _ => {}
                        }
                    }
                }
                "check" => {
                    let d: CheckData = typed(&data);
                    checks += 1;
                    checks_passed += u64::from(d.passed);
                }
                "state_change" => {
                    let d: TaskEndData = typed(&data);
                    if d.outcome.is_some() {
                        outcome = d.outcome;
                    }
                    if let Some(r) = d.stop_reason {
                        *stops.entry(r.clone()).or_default() += 1;
                        last_stop = Some(r);
                    }
                }
                _ => {}
            }
        }

        let ratio = |c: u64, p: u64| {
            (cache_any && c + p > 0).then(|| c as f64 / (c + p) as f64)
        };
        let count_error = (!ratios.is_empty()).then(|| CountError {
            n: ratios.len(),
            min: ratios.iter().copied().fold(f64::INFINITY, f64::min),
            median: crate::stats::percentile(&ratios, 0.5).unwrap_or(f64::NAN),
            max: ratios.iter().copied().fold(f64::NEG_INFINITY, f64::max),
        });
        Metrics {
            events: Some(events),
            events_parse_errors: Some(parse_errors),
            model_calls: Some(calls),
            model_calls_by_stage: Some(by_stage),
            input_tokens: input_any.then_some(input_total),
            output_tokens: output_any.then_some(output_total),
            max_input_tokens: max_input,
            count_error,
            cache_hit_ratio: ratio(cache_n, prompt_n),
            cache_hit_ratio_same_step: ratio(same_c, same_p),
            cache_hit_ratio_cross_stage: ratio(cross_c, cross_p),
            format_errors: Some(format_errors),
            stops: Some(stops),
            edit_exact: Some(exact),
            edit_whitespace: Some(ws),
            edit_failed: Some(failed),
            stale_read: Some(stale),
            actions: Some(actions),
            actions_with_notes: Some(with_notes),
            actions_with_verify: Some(with_verify),
            actions_with_finish: Some(with_finish),
            note_calls: Some(note_calls),
            step_done_calls: Some(step_done),
            agent_outcome: outcome,
            last_stage,
            last_stop_reason: last_stop,
            schema,
            checks: Some(checks),
            checks_passed: Some(checks_passed),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const LOG: &str = r#"{"seq":1,"t":"x","stage":"understand","step":0,"kind":"model_call","data":{"actions":"locate","schema":"oneof","input_tokens_est":900,"input_tokens":1000,"output_tokens":50,"cache_n":0,"prompt_n":1000}}
{"seq":2,"t":"x","stage":"execute","step":1,"kind":"model_call","data":{"input_tokens_est":1100,"input_tokens":1000,"output_tokens":70,"cache_n":600,"prompt_n":400}}
{"seq":3,"t":"x","stage":"execute","step":1,"kind":"action","data":{"action_no":1,"valid":true,"action":{"action":"edit","notes":[{"text":"F1"}],"verify":"build","finish":false}}}
{"seq":4,"t":"x","stage":"execute","step":1,"kind":"observation","data":{"tool":"edit","match":"exact","output":"outputs/4.txt"}}
{"seq":5,"t":"x","stage":"execute","step":1,"kind":"model_call","data":{"input_tokens":3000,"output_tokens":10,"cache_n":900,"prompt_n":100}}
{"seq":6,"t":"x","stage":"execute","step":1,"kind":"action","data":{"action_no":2,"valid":false,"error_code":"invalid_action"}}
{"seq":7,"t":"x","stage":"execute","step":1,"kind":"observation","data":{"tool":"edit","error_code":"not_found"}}
{"seq":8,"t":"x","stage":"execute","step":1,"kind":"observation","data":{"tool":"read","error_code":"stale_read"}}
not json
{"seq":9,"t":"x","stage":"verify","step":2,"kind":"check","data":{"scope":"overall","kind":"test","passed":false}}
{"seq":10,"t":"x","stage":"verify","step":2,"kind":"state_change","data":{"outcome":"stopped","stop_reason":"action_limit"}}
"#;

    #[test]
    fn extracts_metrics() {
        let m = Metrics::from_events(LOG);
        assert_eq!(m.events, Some(10));
        assert_eq!(m.events_parse_errors, Some(1));
        assert_eq!(m.model_calls, Some(3));
        assert_eq!(m.model_calls_by_stage.as_ref().unwrap()["execute"], 2);
        assert_eq!(m.input_tokens, Some(5000));
        assert_eq!(m.output_tokens, Some(130));
        assert_eq!(m.max_input_tokens, Some(3000));
        let ce = m.count_error.as_ref().unwrap();
        assert_eq!(ce.n, 2);
        assert!((ce.min - 0.9).abs() < 1e-9 && (ce.max - 1.1).abs() < 1e-9);
        assert!((m.cache_hit_ratio.unwrap() - 1500.0 / 3000.0).abs() < 1e-9);
        assert!((m.cache_hit_ratio_same_step.unwrap() - 0.9).abs() < 1e-9);
        assert!((m.cache_hit_ratio_cross_stage.unwrap() - 0.6).abs() < 1e-9);
        assert_eq!(m.format_errors, Some(1));
        assert_eq!(m.edit_exact, Some(1));
        assert_eq!(m.edit_failed, Some(1));
        assert_eq!(m.stale_read, Some(1));
        assert_eq!(m.actions, Some(1));
        assert_eq!(
            (
                m.actions_with_notes,
                m.actions_with_verify,
                m.actions_with_finish
            ),
            (Some(1), Some(1), Some(0))
        );
        assert_eq!((m.checks, m.checks_passed), (Some(1), Some(0)));
        assert_eq!(m.stops.as_ref().unwrap()["action_limit"], 1);
        assert_eq!(m.agent_outcome.as_deref(), Some("stopped"));
        assert_eq!(m.last_stop_reason.as_deref(), Some("action_limit"));
        assert_eq!(m.last_stage.as_deref(), Some("verify"));
        assert_eq!(m.schema.as_deref(), Some("oneof"));
    }

    #[test]
    fn empty_log_has_counts_but_no_token_fields() {
        let m = Metrics::from_events("");
        assert_eq!(m.model_calls, Some(0));
        assert_eq!(m.input_tokens, None);
        assert_eq!(m.cache_hit_ratio, None);
        assert_eq!(Metrics::default().model_calls, None);
    }
}
