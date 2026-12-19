use async_trait::async_trait;
use chrono::Utc;
use moko_protocol::{
    Action, ActionKind, AdapterState, Decision, Observation, PlatformDescriptor, PlatformDraft,
    PlatformId, TaskStatus, ValidationIssue,
};
use moko_runtime::{
    AdapterError, EffectExecutor, ExecutorError, PlatformAdapter, SerialRunner, PROTOCOL_VERSION,
};
use serde_json::{json, Value};
use std::collections::{BTreeMap, VecDeque};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio_util::sync::CancellationToken;

struct FixtureAdapter {
    descriptor: PlatformDescriptor,
}

impl FixtureAdapter {
    fn new() -> Self {
        Self {
            descriptor: PlatformDescriptor {
                id: PlatformId::from("fixture"),
                display_name: "Fixture".to_owned(),
                adapter_version: "1.0.0".to_owned(),
                protocol_version: PROTOCOL_VERSION,
                capabilities: vec!["image_text".to_owned()],
            },
        }
    }
}

impl PlatformAdapter for FixtureAdapter {
    fn descriptor(&self) -> &PlatformDescriptor {
        &self.descriptor
    }

    fn validate(&self, draft: &PlatformDraft) -> Vec<ValidationIssue> {
        if draft.body.trim().is_empty() {
            vec![ValidationIssue {
                code: "body_required".to_owned(),
                message: "Body is required".to_owned(),
                field: Some("body".to_owned()),
            }]
        } else {
            Vec::new()
        }
    }

    fn initial_state(&self, _draft: &PlatformDraft) -> AdapterState {
        AdapterState::new("edit")
    }

    fn next(
        &self,
        state: &AdapterState,
        observation: &Observation,
    ) -> Result<Decision, AdapterError> {
        match state.step.as_str() {
            "edit" => Ok(Decision::Act {
                next_state: AdapterState::new("confirm"),
                action: Action::committing(ActionKind::Click {
                    target: "publish".to_owned(),
                }),
            }),
            "confirm" if observation.page_state.get("published") == Some(&Value::Bool(true)) => {
                Ok(Decision::Succeeded {
                    state: state.clone(),
                    summary: "Fixture flow completed".to_owned(),
                })
            }
            "confirm" => Ok(Decision::NeedsHuman {
                state: state.clone(),
                reason: "Publication was not confirmed".to_owned(),
            }),
            step => Err(AdapterError::new(format!("Unknown step: {step}"))),
        }
    }
}

struct ScriptedExecutor {
    observations: Mutex<VecDeque<Observation>>,
    actions: Mutex<Vec<Action>>,
    fail_commit: bool,
    delay: Duration,
    active: AtomicUsize,
    max_active: AtomicUsize,
}

impl ScriptedExecutor {
    fn new(observations: Vec<Observation>) -> Self {
        Self {
            observations: Mutex::new(observations.into()),
            actions: Mutex::new(Vec::new()),
            fail_commit: false,
            delay: Duration::ZERO,
            active: AtomicUsize::new(0),
            max_active: AtomicUsize::new(0),
        }
    }

    fn failing_commit(observation: Observation) -> Self {
        Self {
            fail_commit: true,
            ..Self::new(vec![observation])
        }
    }

    fn with_delay(mut self, delay: Duration) -> Self {
        self.delay = delay;
        self
    }

    fn actions(&self) -> Vec<Action> {
        self.actions.lock().expect("actions lock").clone()
    }

    fn max_active(&self) -> usize {
        self.max_active.load(Ordering::SeqCst)
    }
}

struct ActiveGuard<'a>(&'a AtomicUsize);

impl Drop for ActiveGuard<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::SeqCst);
    }
}

#[async_trait]
impl EffectExecutor for ScriptedExecutor {
    async fn observe(&self) -> Result<Observation, ExecutorError> {
        self.observations
            .lock()
            .expect("observations lock")
            .pop_front()
            .ok_or_else(|| ExecutorError::new("No scripted observation remains"))
    }

    async fn execute(
        &self,
        action: &Action,
        _observation: &Observation,
    ) -> Result<(), ExecutorError> {
        self.actions
            .lock()
            .expect("actions lock")
            .push(action.clone());
        let active = self.active.fetch_add(1, Ordering::SeqCst) + 1;
        self.max_active.fetch_max(active, Ordering::SeqCst);
        let _active_guard = ActiveGuard(&self.active);
        tokio::time::sleep(self.delay).await;

        if self.fail_commit && action.committing {
            Err(ExecutorError::new("Scripted commit failure"))
        } else {
            Ok(())
        }
    }
}

fn observation(published: bool) -> Observation {
    Observation {
        url: "https://fixture.local/editor".to_owned(),
        title: "Fixture".to_owned(),
        captured_at: Utc::now(),
        elements: Vec::new(),
        page_state: BTreeMap::from([("published".to_owned(), Value::Bool(published))]),
        viewport: None,
        window: None,
        query: Default::default(),
        tab_id: None,
        storage: Default::default(),
    }
}

fn draft(id: &str) -> PlatformDraft {
    PlatformDraft {
        id: id.to_owned(),
        platform_id: PlatformId::from("fixture"),
        source_revision: 1,
        revision: 1,
        title: Some("Title".to_owned()),
        body: "Body".to_owned(),
        asset_ids: vec!["asset-1".to_owned()],
        tags: Vec::new(),
        config: json!({}),
    }
}

#[tokio::test]
async fn completes_a_committing_flow() {
    let runner = SerialRunner::default();
    let adapter = FixtureAdapter::new();
    let executor = ScriptedExecutor::new(vec![observation(false), observation(true)]);

    let result = runner
        .run(&adapter, &executor, draft("one"), CancellationToken::new())
        .await;

    assert_eq!(result.status, TaskStatus::Succeeded);
    assert_eq!(executor.actions().len(), 1);
    assert_eq!(result.events.len(), 4);
}

#[tokio::test]
async fn commit_failure_requires_human_and_is_not_retried() {
    let runner = SerialRunner::default();
    let adapter = FixtureAdapter::new();
    let executor = ScriptedExecutor::failing_commit(observation(false));

    let result = runner
        .run(&adapter, &executor, draft("one"), CancellationToken::new())
        .await;

    assert_eq!(result.status, TaskStatus::NeedsHuman);
    assert_eq!(executor.actions().len(), 1);
    assert!(result
        .message
        .expect("failure message")
        .contains("requires review"));
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn input_execution_is_globally_serial() {
    let runner = Arc::new(SerialRunner::default());
    let adapter = Arc::new(FixtureAdapter::new());
    let executor = Arc::new(
        ScriptedExecutor::new(vec![
            observation(false),
            observation(true),
            observation(false),
            observation(true),
        ])
        .with_delay(Duration::from_millis(30)),
    );

    let first = tokio::spawn({
        let runner = runner.clone();
        let adapter = adapter.clone();
        let executor = executor.clone();
        async move {
            runner
                .run(
                    adapter.as_ref(),
                    executor.as_ref(),
                    draft("one"),
                    CancellationToken::new(),
                )
                .await
        }
    });
    let second = tokio::spawn({
        let runner = runner.clone();
        let adapter = adapter.clone();
        let executor = executor.clone();
        async move {
            runner
                .run(
                    adapter.as_ref(),
                    executor.as_ref(),
                    draft("two"),
                    CancellationToken::new(),
                )
                .await
        }
    });

    let first = first.await.expect("first task");
    let second = second.await.expect("second task");
    assert_eq!(first.status, TaskStatus::Succeeded);
    assert_eq!(second.status, TaskStatus::Succeeded);
    assert_eq!(executor.max_active(), 1);
    assert_eq!(executor.actions().len(), 2);
}

#[tokio::test]
async fn cancellation_after_commit_requires_review() {
    let runner = Arc::new(SerialRunner::default());
    let adapter = FixtureAdapter::new();
    let executor = Arc::new(
        ScriptedExecutor::new(vec![observation(false)]).with_delay(Duration::from_millis(100)),
    );
    let cancellation = CancellationToken::new();

    let running = tokio::spawn({
        let runner = runner.clone();
        let executor = executor.clone();
        let cancellation = cancellation.clone();
        async move {
            runner
                .run(&adapter, executor.as_ref(), draft("one"), cancellation)
                .await
        }
    });

    tokio::time::sleep(Duration::from_millis(20)).await;
    cancellation.cancel();
    let result = running.await.expect("running task");

    assert_eq!(result.status, TaskStatus::NeedsHuman);
    assert_eq!(executor.actions().len(), 1);
}

#[tokio::test]
async fn invalid_draft_never_reaches_the_executor() {
    let runner = SerialRunner::default();
    let adapter = FixtureAdapter::new();
    let executor = ScriptedExecutor::new(Vec::new());
    let mut invalid = draft("one");
    invalid.body = "  ".to_owned();

    let result = runner
        .run(&adapter, &executor, invalid, CancellationToken::new())
        .await;

    assert_eq!(result.status, TaskStatus::Failed);
    assert_eq!(result.validation_issues.len(), 1);
    assert!(result.events.is_empty());
}

#[tokio::test]
async fn human_executor_errors_pause_before_commit() {
    struct FocusLost;
    #[async_trait]
    impl EffectExecutor for FocusLost {
        async fn observe(&self) -> Result<Observation, ExecutorError> {
            Err(ExecutorError::human("Chrome focus was lost"))
        }
        async fn execute(
            &self,
            _action: &Action,
            _observation: &Observation,
        ) -> Result<(), ExecutorError> {
            unreachable!()
        }
    }

    let result = SerialRunner::default()
        .run(
            &FixtureAdapter::new(),
            &FocusLost,
            draft("one"),
            CancellationToken::new(),
        )
        .await;
    assert_eq!(result.status, TaskStatus::NeedsHuman);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn cancelled_executor_is_drained_before_the_next_task() {
    let runner = Arc::new(SerialRunner::default());
    let adapter = Arc::new(FixtureAdapter::new());
    let executor = Arc::new(
        ScriptedExecutor::new(vec![
            observation(false),
            observation(false),
            observation(true),
        ])
        .with_delay(Duration::from_millis(100)),
    );
    let first_cancel = CancellationToken::new();
    let first = tokio::spawn({
        let runner = runner.clone();
        let adapter = adapter.clone();
        let executor = executor.clone();
        let cancellation = first_cancel.clone();
        async move {
            runner
                .run(
                    adapter.as_ref(),
                    executor.as_ref(),
                    draft("one"),
                    cancellation,
                )
                .await
        }
    });
    for _ in 0..100 {
        if !executor.actions().is_empty() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(1)).await;
    }
    assert_eq!(executor.actions().len(), 1);
    let second = tokio::spawn({
        let runner = runner.clone();
        let adapter = adapter.clone();
        let executor = executor.clone();
        async move {
            runner
                .run(
                    adapter.as_ref(),
                    executor.as_ref(),
                    draft("two"),
                    CancellationToken::new(),
                )
                .await
        }
    });

    first_cancel.cancel();
    assert_eq!(first.await.expect("first").status, TaskStatus::NeedsHuman);
    assert_eq!(second.await.expect("second").status, TaskStatus::Succeeded);
    assert_eq!(executor.max_active(), 1);
    assert_eq!(executor.actions().len(), 2);
}
