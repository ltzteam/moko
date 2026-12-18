use async_trait::async_trait;
use moko_adapter_xiaohongshu::XiaohongshuAdapter;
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
        platform_id: PlatformId::from("xiaohongshu"),
        source_revision: 1,
        revision: 1,
        title: Some("测试标题".into()),
        body: "测试正文".into(),
        asset_ids: vec!["/tmp/one.png".into()],
        tags: vec!["共创".into()],
        config: json!({}),
    }
}

#[tokio::test]
async fn completes_the_synthetic_image_text_flow() {
    let adapter = XiaohongshuAdapter::new();
    let mut observations = (0..5).map(|_| editor()).collect::<Vec<_>>();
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
    assert_eq!(actions.len(), 5);
    assert!(actions.last().expect("publish").committing);
}

#[test]
fn login_page_requires_human_before_any_action() {
    let adapter = XiaohongshuAdapter::new();
    let state = adapter.initial_state(&draft());
    let mut login = editor();
    login.url = "https://creator.xiaohongshu.com/login".into();
    let decision = adapter.next(&state, &login).expect("decision");
    assert!(matches!(
        decision,
        moko_protocol::Decision::NeedsHuman { .. }
    ));
}

#[test]
fn dialogs_interrupt_midflow_and_unchanged_editor_is_not_success() {
    let adapter = XiaohongshuAdapter::new();
    let state = adapter.initial_state(&draft());
    let first = adapter.next(&state, &editor()).expect("title action");
    let moko_protocol::Decision::Act { next_state, .. } = first else {
        panic!("expected action")
    };
    let mut dialog = editor();
    dialog
        .page_state
        .insert("dialog_text".into(), json!("安全验证"));
    assert!(matches!(
        adapter.next(&next_state, &dialog),
        Ok(moko_protocol::Decision::NeedsHuman { .. })
    ));

    let confirm = moko_protocol::AdapterState {
        step: "confirm".into(),
        data: state.data,
    };
    assert!(matches!(
        adapter.next(&confirm, &editor()),
        Ok(moko_protocol::Decision::NeedsHuman { .. })
    ));
}
