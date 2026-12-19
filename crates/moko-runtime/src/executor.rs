use async_trait::async_trait;
use moko_protocol::{Action, Observation, ObservationQuery};
use thiserror::Error;

#[derive(Debug, Error)]
#[error("{message}")]
pub struct ExecutorError {
    message: String,
    requires_human: bool,
}

impl ExecutorError {
    pub fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
            requires_human: false,
        }
    }

    pub fn human(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
            requires_human: true,
        }
    }

    pub fn requires_human(&self) -> bool {
        self.requires_human
    }
}

/// The only runtime boundary allowed to observe a browser or perform OS input.
#[async_trait]
pub trait EffectExecutor: Send + Sync {
    async fn before_task(&self, entry_url: Option<&str>) -> Result<(), ExecutorError> {
        let _ = entry_url;
        Ok(())
    }

    async fn observe(&self) -> Result<Observation, ExecutorError>;

    async fn observe_with_query(
        &self,
        query: &ObservationQuery,
    ) -> Result<Observation, ExecutorError> {
        let _ = query;
        self.observe().await
    }

    async fn execute(
        &self,
        action: &Action,
        observation: &Observation,
    ) -> Result<(), ExecutorError>;

    async fn after_action(&self) -> Result<(), ExecutorError> {
        Ok(())
    }
}
