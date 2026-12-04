//! Hidden judge for eval task cove-live-output: the `live_output` setting.

use std::path::Path;

use clap::Parser;
use cove::config::{Cli, Settings};
use serde_json::{Value, json};

fn load(data: &Path, cwd: &Path, config: Value) -> Settings {
    let cli = Cli::parse_from([
        "cove".to_owned(),
        "--data-dir".to_owned(),
        data.to_string_lossy().into_owned(),
        "--cwd".to_owned(),
        cwd.to_string_lossy().into_owned(),
    ]);
    Settings::load_with(cli, Some(config)).unwrap()
}

fn base() -> Value {
    json!({"model": "m", "provider": {"name": "openai", "api_key": "k", "base_url": "http://127.0.0.1:9/v1"}})
}

#[test]
fn live_output_defaults_to_true_and_can_be_turned_off() {
    let data = tempfile::tempdir().unwrap();
    let cwd = tempfile::tempdir().unwrap();
    assert!(load(data.path(), cwd.path(), base()).live_output);

    let mut config = base();
    config["live_output"] = json!(false);
    assert!(!load(data.path(), cwd.path(), config.clone()).live_output);
    config["live_output"] = json!(true);
    assert!(load(data.path(), cwd.path(), config).live_output);
}

#[test]
fn a_profile_can_set_live_output() {
    let data = tempfile::tempdir().unwrap();
    let cwd = tempfile::tempdir().unwrap();
    let mut config = base();
    config["active_profile"] = json!("quiet");
    config["profiles"] = json!({"quiet": {"live_output": false}});
    assert!(!load(data.path(), cwd.path(), config.clone()).live_output);
    // The profile overrides the root value.
    config["live_output"] = json!(true);
    assert!(!load(data.path(), cwd.path(), config).live_output);
}

#[test]
fn an_untrusted_project_config_may_set_live_output() {
    let data = tempfile::tempdir().unwrap();
    let cwd = tempfile::tempdir().unwrap();
    std::fs::write(cwd.path().join(".cove.json"), r#"{"live_output": false}"#).unwrap();
    assert!(!load(data.path(), cwd.path(), base()).live_output);

    let cwd = cwd.path().canonicalize().unwrap();
    let mut raw = json!({});
    let project = cove::config::trust::apply_project_config(
        &mut raw,
        &cwd,
        data.path(),
        &mut Vec::new(),
    )
    .unwrap();
    assert!(!project.trusted);
    assert_eq!(project.applied, ["live_output"]);
    assert!(project.ignored.is_empty() && project.unsupported.is_empty());
}

#[test]
fn the_console_switch_exists() {
    cove::app::ui::set_live_output(false);
    cove::app::ui::set_live_output(true);
}
