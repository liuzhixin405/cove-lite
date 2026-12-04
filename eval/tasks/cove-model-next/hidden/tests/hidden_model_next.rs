//! Hidden judge for eval task cove-model-next: `/model next` pins one task's model.

use std::sync::Arc;

use cove::config::Protocol;
use cove::model::provider::HttpProvider;
use cove::model::routing::{ModelPolicy, ModelRouter, Purpose};

fn router(fast: Option<&str>) -> ModelRouter {
    let provider = HttpProvider::new(
        Protocol::Openai,
        "http://127.0.0.1:9/v1",
        "premium".into(),
        "key",
    )
    .unwrap();
    ModelRouter::new(Arc::new(provider), fast.map(str::to_owned), None)
}

fn task_model(router: &ModelRouter) -> String {
    router.model_for(Purpose::Task).unwrap()
}

#[test]
fn pinning_fast_overrides_routing_for_one_task_only() {
    let router = router(Some("fast"));
    assert_eq!(router.pin_next_task("fast").unwrap(), "fast");
    router.begin_task("refactor the parser", None);
    assert_eq!(task_model(&router), "fast");
    router.end_task(true);
    // Automatic routing resumes: "refactor" goes to the main model again.
    router.begin_task("refactor the parser", None);
    assert_eq!(task_model(&router), "premium");
}

#[test]
fn pinning_main_and_named_models() {
    let router = router(Some("fast"));
    assert_eq!(router.pin_next_task(" Main ").unwrap(), "premium");
    router.begin_task("rename a variable", None);
    assert_eq!(task_model(&router), "premium");
    router.end_task(true);

    assert_eq!(router.pin_next_task("other-model").unwrap(), "other-model");
    router.begin_task("refactor the parser", None);
    assert_eq!(task_model(&router), "other-model");
    router.end_task(true);
}

#[test]
fn auto_clears_a_pin() {
    let router = router(Some("fast"));
    router.pin_next_task("main").unwrap();
    assert!(router.pin_next_task("auto").is_ok());
    router.begin_task("list the files in this directory please", None);
    assert_eq!(task_model(&router), "fast");
    router.end_task(true);

    router.pin_next_task("main").unwrap();
    assert!(router.pin_next_task("").is_ok());
    router.begin_task("list the files in this directory please", None);
    assert_eq!(task_model(&router), "fast");
}

#[test]
fn pinning_fast_without_a_fast_model_is_an_error() {
    let router = router(None);
    assert!(router.pin_next_task("fast").is_err());
    router.begin_task("anything", None);
    assert_eq!(task_model(&router), "premium");
    router.end_task(true);
    // A named model still works on a single-model router.
    router.pin_next_task("other-model").unwrap();
    router.begin_task("anything", None);
    assert_eq!(task_model(&router), "other-model");
    router.end_task(true);
    router.begin_task("anything", None);
    assert_eq!(task_model(&router), "premium");
}
