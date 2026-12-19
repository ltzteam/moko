use async_trait::async_trait;
use moko_input::{element_center_on_screen, InputController, InputError, ScreenPoint};
use moko_protocol::{Action, ActionKind, ElementSnapshot, Observation, ObservationQuery};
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

    async fn verify_target(
        &self,
        _query: &ObservationQuery,
        _target: &str,
        _x: f64,
        _y: f64,
    ) -> Result<bool, TransportError> {
        Ok(true)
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

    async fn verified_click(
        &self,
        target: &str,
        observation: &Observation,
    ) -> Result<(), ExecutorError> {
        let (element, point) = target_element(observation, target)?;
        self.verify_hit(observation, target, element).await?;
        self.move_input(point).await?;

        let fresh = self
            .transport
            .observe_with_query(&observation.query)
            .await
            .map_err(executor_error)?;
        let (fresh_element, fresh_point) = target_element(&fresh, target)?;
        if element.text != fresh_element.text
            || element.role != fresh_element.role
            || (point.x - fresh_point.x).abs() > 1.0
            || (point.y - fresh_point.y).abs() > 1.0
        {
            return Err(ExecutorError::human(
                "Target changed after pointer movement",
            ));
        }
        self.verify_hit(&fresh, target, fresh_element).await?;
        let input = self.input.clone();
        tokio::task::spawn_blocking(move || input.click_current())
            .await
            .map_err(|error| ExecutorError::new(error.to_string()))?
            .map_err(input_error)
    }

    async fn verify_hit(
        &self,
        observation: &Observation,
        target: &str,
        element: &ElementSnapshot,
    ) -> Result<(), ExecutorError> {
        let x = element.bounds.x + element.bounds.width / 2.0;
        let y = element.bounds.y + element.bounds.height / 2.0;
        let hit = self
            .transport
            .verify_target(&observation.query, target, x, y)
            .await
            .map_err(executor_error)?;
        if hit {
            Ok(())
        } else {
            Err(ExecutorError::human("Target hit-test failed"))
        }
    }

    async fn move_input(&self, point: ScreenPoint) -> Result<(), ExecutorError> {
        let input = self.input.clone();
        tokio::task::spawn_blocking(move || input.move_to(point))
            .await
            .map_err(|error| ExecutorError::new(error.to_string()))?
            .map_err(input_error)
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
            ActionKind::InsertText { text } => input.type_text(text).map_err(input_error),
            ActionKind::KeyPress { key } => input.key_press(key).map_err(input_error),
            ActionKind::Hover {
                target,
                duration_ms,
            } => {
                input
                    .move_to(target_point(observation, target)?)
                    .map_err(input_error)?;
                std::thread::sleep(Duration::from_millis(*duration_ms));
                Ok(())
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
    async fn before_task(&self, entry_url: Option<&str>) -> Result<(), ExecutorError> {
        let input = self.input.clone();
        let entry_url = entry_url.map(str::to_owned);
        tokio::task::spawn_blocking(move || {
            input.activate_chrome()?;
            if let Some(url) = entry_url {
                input.open_url(&url)?;
                std::thread::sleep(Duration::from_millis(750));
            }
            Ok(())
        })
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
        if let ActionKind::Click { target } = &action.kind {
            return self.verified_click(target, observation).await;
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
    target_element(observation, key).map(|(_, point)| point)
}

fn target_element<'a>(
    observation: &'a Observation,
    key: &str,
) -> Result<(&'a ElementSnapshot, ScreenPoint), ExecutorError> {
    let element = if let Some((base, index)) = key.split_once('#') {
        let index = index
            .parse::<usize>()
            .map_err(|_| ExecutorError::new("Invalid indexed element target"))?;
        observation
            .elements
            .get(index)
            .filter(|element| element.key == base)
            .ok_or_else(|| ExecutorError::new(format!("Element not found: {key}")))?
    } else {
        let mut matches = observation
            .elements
            .iter()
            .filter(|element| element.key == key);
        let element = matches
            .next()
            .ok_or_else(|| ExecutorError::new(format!("Element not found: {key}")))?;
        if matches.next().is_some() {
            return Err(ExecutorError::human(format!(
                "Element target is not unique: {key}"
            )));
        }
        element
    };
    if !element.visible || !element.enabled || !element.safe {
        return Err(ExecutorError::new(format!(
            "Element is not actionable: {key}"
        )));
    }
    let window = observation
        .window
        .ok_or_else(|| ExecutorError::new("Missing window metrics"))?;
    let point = element_center_on_screen(element.bounds, window).map_err(executor_error)?;
    Ok((element, point))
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
