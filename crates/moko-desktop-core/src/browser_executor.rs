use async_trait::async_trait;
use moko_input::{element_center_on_screen, InputController, InputError, ScreenPoint};
use moko_protocol::{Action, ActionKind, Observation, ObservationQuery};
use moko_runtime::{EffectExecutor, ExecutorError};
use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration;
use thiserror::Error;

#[derive(Debug, Error)]
#[error("{message}")]
pub struct TransportError {
    message: String,
}

impl TransportError {
    pub fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
        }
    }
}

#[async_trait]
pub trait ObservationTransport: Send + Sync {
    async fn observe(&self) -> Result<Observation, TransportError>;

    async fn observe_with_query(
        &self,
        query: &ObservationQuery,
    ) -> Result<Observation, TransportError> {
        let _ = query;
        self.observe().await
    }
}

pub struct BrowserExecutor {
    transport: Arc<dyn ObservationTransport>,
    input: Arc<dyn InputController>,
}

impl BrowserExecutor {
    pub fn new(transport: Arc<dyn ObservationTransport>, input: Arc<dyn InputController>) -> Self {
        Self { transport, input }
    }

    fn execute_sync(
        input: &dyn InputController,
        action: &Action,
        observation: &Observation,
    ) -> Result<(), ExecutorError> {
        match &action.kind {
            ActionKind::Navigate { url } => input.open_url(url).map_err(input_error),
            ActionKind::Click { target } => input
                .click(target_point(observation, target)?)
                .map_err(input_error),
            ActionKind::TypeText { target, text } => {
                input
                    .click(target_point(observation, target)?)
                    .map_err(input_error)?;
                input.select_all().map_err(input_error)?;
                input.type_text(text).map_err(input_error)
            }
            ActionKind::PasteText { target, text } => {
                input
                    .click(target_point(observation, target)?)
                    .map_err(input_error)?;
                input.select_all().map_err(input_error)?;
                input.paste_text(text).map_err(input_error)
            }
            ActionKind::Scroll { target, delta_y } => {
                if let Some(target) = target {
                    input
                        .move_to(target_point(observation, target)?)
                        .map_err(input_error)?;
                }
                if !delta_y.is_finite() || *delta_y < i32::MIN as f64 || *delta_y > i32::MAX as f64
                {
                    return Err(ExecutorError::new("Scroll delta is invalid"));
                }
                input.scroll(delta_y.round() as i32).map_err(input_error)
            }
            ActionKind::UploadFiles { target, paths } => {
                input
                    .click(target_point(observation, target)?)
                    .map_err(input_error)?;
                std::thread::sleep(Duration::from_millis(300));
                let owned: Vec<PathBuf> = paths.clone();
                let refs: Vec<_> = owned.iter().map(PathBuf::as_path).collect();
                input.select_files(&refs).map_err(input_error)
            }
            ActionKind::Wait { .. } => Err(ExecutorError::new("Wait actions are asynchronous")),
        }
    }
}

#[async_trait]
impl EffectExecutor for BrowserExecutor {
    async fn before_task(&self) -> Result<(), ExecutorError> {
        let input = self.input.clone();
        tokio::task::spawn_blocking(move || input.activate_chrome())
            .await
            .map_err(|error| ExecutorError::new(error.to_string()))?
            .map_err(input_error)
    }

    async fn observe(&self) -> Result<Observation, ExecutorError> {
        self.transport.observe().await.map_err(executor_error)
    }

    async fn observe_with_query(
        &self,
        query: &ObservationQuery,
    ) -> Result<Observation, ExecutorError> {
        self.transport
            .observe_with_query(query)
            .await
            .map_err(executor_error)
    }

    async fn after_action(&self) -> Result<(), ExecutorError> {
        let input = self.input.clone();
        tokio::task::spawn_blocking(move || input.restore_clipboard_after_paste())
            .await
            .map_err(|error| ExecutorError::new(error.to_string()))?
            .map_err(executor_error)
    }

    async fn execute(
        &self,
        action: &Action,
        observation: &Observation,
    ) -> Result<(), ExecutorError> {
        if let ActionKind::Wait { duration_ms } = &action.kind {
            tokio::time::sleep(Duration::from_millis(*duration_ms)).await;
            return Ok(());
        }
        let input = self.input.clone();
        let action = action.clone();
        let observation = observation.clone();
        tokio::task::spawn_blocking(move || {
            Self::execute_sync(input.as_ref(), &action, &observation)
        })
        .await
        .map_err(|error| ExecutorError::new(error.to_string()))?
    }
}

fn target_point(observation: &Observation, key: &str) -> Result<ScreenPoint, ExecutorError> {
    let element = observation
        .elements
        .iter()
        .find(|element| element.key == key)
        .ok_or_else(|| ExecutorError::new(format!("Element not found: {key}")))?;
    if !element.visible || !element.enabled {
        return Err(ExecutorError::new(format!(
            "Element is not actionable: {key}"
        )));
    }
    let window = observation
        .window
        .ok_or_else(|| ExecutorError::new("Missing window metrics"))?;
    element_center_on_screen(element.bounds, window).map_err(executor_error)
}

fn input_error(error: InputError) -> ExecutorError {
    if matches!(error, InputError::FocusLost) {
        ExecutorError::human(error.to_string())
    } else {
        ExecutorError::new(error.to_string())
    }
}

fn executor_error(error: impl std::fmt::Display) -> ExecutorError {
    ExecutorError::new(error.to_string())
}
