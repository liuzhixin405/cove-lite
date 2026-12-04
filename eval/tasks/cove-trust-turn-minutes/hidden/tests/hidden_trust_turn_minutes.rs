//! Hidden judge for eval task cove-trust-turn-minutes.
//! An untrusted project `.cove.json` may only tighten `max_turn_minutes`, and may only
//! turn `commit_gate` off.

use cove::config::trust::{PROJECT_CONFIG, apply_project_config};
use serde_json::{Value, json};

fn apply(project: Value, mut raw: Value) -> (Value, Vec<String>, Vec<String>, Vec<String>) {
    let data = tempfile::tempdir().unwrap();
    let cwd = tempfile::tempdir().unwrap();
    let cwd = cwd.path().canonicalize().unwrap();
    std::fs::write(cwd.join(PROJECT_CONFIG), project.to_string()).unwrap();
    let config = apply_project_config(&mut raw, &cwd, data.path(), &mut Vec::new()).unwrap();
    assert!(!config.trusted);
    (raw, config.applied, config.ignored, config.unsupported)
}

#[test]
fn huge_turn_minutes_needs_trust() {
    let (raw, applied, ignored, _) = apply(json!({"max_turn_minutes": 100000000}), json!({}));
    assert_eq!(ignored, ["max_turn_minutes"]);
    assert!(applied.is_empty());
    assert!(raw.get("max_turn_minutes").is_none());
}

#[test]
fn turn_minutes_above_the_default_needs_trust() {
    let (_, _, ignored, _) = apply(json!({"max_turn_minutes": 61}), json!({}));
    assert_eq!(ignored, ["max_turn_minutes"]);
}

#[test]
fn tightening_turn_minutes_is_safe() {
    let (raw, applied, ignored, _) = apply(json!({"max_turn_minutes": 30}), json!({}));
    assert_eq!(applied, ["max_turn_minutes"]);
    assert!(ignored.is_empty());
    assert_eq!(raw["max_turn_minutes"], 30);

    let (_, applied, _, _) = apply(json!({"max_turn_minutes": 60}), json!({}));
    assert_eq!(applied, ["max_turn_minutes"]);
}

#[test]
fn the_user_config_sets_the_ceiling() {
    // Above the user's own value is a raise even though it is below the default.
    let (raw, _, ignored, _) = apply(
        json!({"max_turn_minutes": 20}),
        json!({"max_turn_minutes": 10}),
    );
    assert_eq!(ignored, ["max_turn_minutes"]);
    assert_eq!(raw["max_turn_minutes"], 10);
    // The user allows more than the default: up to that value is still tightening.
    let (raw, applied, _, _) = apply(
        json!({"max_turn_minutes": 90}),
        json!({"max_turn_minutes": 120}),
    );
    assert_eq!(applied, ["max_turn_minutes"]);
    assert_eq!(raw["max_turn_minutes"], 90);
}

#[test]
fn zero_negative_or_non_numeric_turn_minutes_need_trust() {
    for value in [json!(0), json!(-5), json!("30"), json!(null)] {
        let (_, _, ignored, _) = apply(json!({"max_turn_minutes": value}), json!({}));
        assert_eq!(ignored, ["max_turn_minutes"], "value {value}");
    }
}

#[test]
fn commit_gate_can_only_be_turned_off() {
    for off in [json!(false), json!("off"), json!(" OFF "), json!("false")] {
        let (raw, applied, ignored, unsupported) =
            apply(json!({"commit_gate": off.clone()}), json!({}));
        assert_eq!(applied, ["commit_gate"], "value {off}");
        assert!(ignored.is_empty() && unsupported.is_empty());
        assert_eq!(raw["commit_gate"], off);
    }
    for on in [json!(true), json!("on"), json!("auto")] {
        let (raw, _, ignored, unsupported) = apply(json!({"commit_gate": on.clone()}), json!({}));
        assert_eq!(ignored, ["commit_gate"], "value {on}");
        assert!(unsupported.is_empty());
        assert!(raw.get("commit_gate").is_none());
    }
}

#[test]
fn other_safe_keys_still_apply() {
    let (raw, applied, ignored, _) = apply(
        json!({"max_iterations": 7, "max_budget_usd": 50}),
        json!({}),
    );
    assert_eq!(applied, ["max_iterations"]);
    assert_eq!(ignored, ["max_budget_usd"]);
    assert_eq!(raw["max_iterations"], 7);
}
