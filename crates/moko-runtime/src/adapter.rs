use moko_protocol::{
    AdapterState, Decision, Observation, ObservationQuery, PlatformDescriptor, PlatformDraft,
    ValidationIssue,
};
use thiserror::Error;

pub const PROTOCOL_VERSION: u32 = 1;

#[derive(Debug, Error)]
#[error("{message}")]
pub struct AdapterError {
    message: String,
}

impl AdapterError {
    pub fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
        }
    }
}

/// A platform-owned pure state machine. Implementations must not perform I/O.
pub trait PlatformAdapter: Send + Sync {
    fn descriptor(&self) -> &PlatformDescriptor;

    fn validate(&self, draft: &PlatformDraft) -> Vec<ValidationIssue>;

    fn initial_state(&self, draft: &PlatformDraft) -> AdapterState;

    fn entry_url(&self, _state: &AdapterState) -> Option<String> {
        None
    }

    fn observation_query(&self, _state: &AdapterState) -> ObservationQuery {
        ObservationQuery::default()
    }

    fn next(
        &self,
        state: &AdapterState,
        observation: &Observation,
    ) -> Result<Decision, AdapterError>;
}
