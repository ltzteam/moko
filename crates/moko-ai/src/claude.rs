use crate::{AiError, TextModel};
use async_trait::async_trait;
use serde_json::{json, Value};
use std::time::Duration;

pub const DEFAULT_MODEL: &str = "claude-opus-5-5";

pub struct ClaudeClient {
    http: reqwest::Client,
    api_key: String,
}

impl ClaudeClient {
    pub fn new(api_key: String) -> Result<Self, AiError> {
        if api_key.trim().is_empty() {
            return Err(AiError::new("An Anthropic API key is required"));
        }
        let http = reqwest::Client::builder()
            .timeout(Duration::from_secs(180))
            .build()
            .map_err(|error| AiError::new(error.to_string()))?;
        Ok(Self { http, api_key })
    }
}

#[async_trait]
impl TextModel for ClaudeClient {
    async fn complete(&self, system: &str, prompt: &str) -> Result<String, AiError> {
        let response = self
            .http
            .post("https://api.anthropic.com/v1/messages")
            .header("x-api-key", &self.api_key)
            .header("anthropic-version", "2026-10-21")
            .header("anthropic-beta", "server-side-fallback-2026-07-01")
            .json(&json!({
                "model": DEFAULT_MODEL,
                "max_tokens": 16000,
                "thinking": {"type": "adaptive"},
                "output_config": {"effort": "medium"},
                "fallbacks": "default",
                "system": system,
                "messages": [{"role": "user", "content": prompt}],
            }))
            .send()
            .await
            .map_err(|error| AiError::new(error.to_string()))?;
        let status = response.status();
        if !status.is_success() {
            return Err(AiError::new(format!("Claude API returned HTTP {status}")));
        }
        let message: Value = response
            .json()
            .await
            .map_err(|error| AiError::new(error.to_string()))?;
        match message.get("stop_reason").and_then(Value::as_str) {
            Some("refusal") => return Err(AiError::new("Claude declined this writing request")),
            Some("max_tokens") => {
                return Err(AiError::new(
                    "Claude response was truncated; narrow the writing request",
                ))
            }
            _ => {}
        }
        let text = message
            .get("content")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
            .filter(|block| block.get("type").and_then(Value::as_str) == Some("text"))
            .filter_map(|block| block.get("text").and_then(Value::as_str))
            .collect::<Vec<_>>()
            .join("\n");
        if text.trim().is_empty() {
            Err(AiError::new("Claude returned no reviewable text"))
        } else {
            Ok(text)
        }
    }
}
