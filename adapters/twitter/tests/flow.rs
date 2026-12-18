use async_trait::async_trait;
use moko_adapter_twitter::{weighted_post_length, TwitterAdapter};
use moko_protocol::{Action, Observation, PlatformDraft, PlatformId, TaskStatus};
use moko_runtime::{EffectExecutor, ExecutorError, PlatformAdapter, SerialRunner};
use serde_json::json;
use std::collections::VecDeque;
use std::sync::Mutex;
use tokio_util::sync::CancellationToken;

struct FixtureExecutor {
    observations: Mutex<VecDeque<Observation>>,
    actions: Mutex<Vec<Action>>,
}

#[async_trait]
impl EffectExecutor for FixtureExecutor {
    async fn observe(&self) -> Result<Observation, ExecutorError> {
        self.observations
            .lock()
            .unwrap()
            .pop_front()
            .ok_or_else(|| ExecutorError::new("No observation"))
    }
    async fn execute(
        &self,
        action: &Action,
        _observation: &Observation,
    ) -> Result<(), ExecutorError> {
        self.actions.lock().unwrap().push(action.clone());
        Ok(())
    }
}

fn editor() -> Observation {
    serde_json::from_str(include_str!("../fixtures/synthetic-editor.json")).expect("fixture")
}

fn draft() -> PlatformDraft {
    PlatformDraft {
        id: "draft-1".into(),
        platform_id: PlatformId::from("twitter"),
        source_revision: 1,
        revision: 1,
        title: Some("Ignored title".into()),
        body: "A concise post".into(),
        asset_ids: vec!["/tmp/one.png".into()],
        tags: Vec::new(),
        config: json!({}),
    }
}

#[tokio::test]
async fn completes_a_single_image_text_post() {
    let adapter = TwitterAdapter::new();
    let mut observations = (0..4).map(|_| editor()).collect::<Vec<_>>();
    let mut success = editor();
    success
        .page_state
        .insert("submission_succeeded".into(), json!(true));
    observations.push(success);
    let executor = FixtureExecutor {
        observations: Mutex::new(observations.into()),
        actions: Mutex::new(Vec::new()),
    };
    let result = SerialRunner::default()
        .run(&adapter, &executor, draft(), CancellationToken::new())
        .await;
    assert_eq!(result.status, TaskStatus::Succeeded);
    let actions = executor.actions.lock().unwrap();
    assert_eq!(actions.len(), 4);
    assert!(actions.last().expect("post").committing);
}

#[test]
fn unchanged_editor_after_post_is_not_success() {
    let adapter = TwitterAdapter::new();
    let state = moko_protocol::AdapterState {
        step: "confirm".into(),
        data: json!({}),
    };
    assert!(matches!(
        adapter.next(&state, &editor()),
        Ok(moko_protocol::Decision::NeedsHuman { .. })
    ));
}

#[test]
fn enforces_four_images_and_conservative_weighted_length() {
    let adapter = TwitterAdapter::new();
    let mut invalid = draft();
    invalid.asset_ids = (0..5).map(|index| format!("/tmp/{index}.png")).collect();
    assert!(adapter
        .validate(&invalid)
        .iter()
        .any(|issue| issue.code == "too_many_images"));
    assert_eq!(weighted_post_length("ab中"), 4);
    invalid.asset_ids.truncate(1);
    invalid.body = "中".repeat(141);
    assert!(adapter
        .validate(&invalid)
        .iter()
        .any(|issue| issue.code == "post_too_long"));
    let mut tagged = draft();
    tagged.body = "a".repeat(278);
    tagged.tags = vec!["ab".into()];
    assert!(adapter
        .validate(&tagged)
        .iter()
        .any(|issue| issue.code == "post_too_long"));
}
