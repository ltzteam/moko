mod claude;
mod credentials;
mod service;

pub use claude::{ClaudeClient, DEFAULT_MODEL};
pub use credentials::KeychainCredentials;
pub use service::{AiService, PlatformTransform, SourceAssistance, TextModel};
use thiserror::Error;

#[derive(Debug, Error)]
#[error("{message}")]
pub struct AiError {
    message: String,
}

impl AiError {
    pub fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
        }
    }
}
