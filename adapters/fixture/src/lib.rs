use moko_protocol::{
    Action, ActionKind, AdapterState, Decision, Observation, PlatformDescriptor, PlatformDraft,
    PlatformId, ValidationIssue,
};
use moko_runtime::{AdapterError, PlatformAdapter, PROTOCOL_VERSION};
use serde_json::{json, Value};
use std::path::PathBuf;

pub struct LocalFixtureAdapter {
    descriptor: PlatformDescriptor,
}

impl LocalFixtureAdapter {
    pub fn new() -> Self {
        Self {
            descriptor: PlatformDescriptor {
                id: PlatformId::from("local-fixture"),
                display_name: "Local fixture".into(),
                adapter_version: "0.1.0".into(),
                protocol_version: PROTOCOL_VERSION,
                capabilities: vec!["image_text".into(), "fixture".into()],
            },
        }
    }
}

impl Default for LocalFixtureAdapter {
    fn default() -> Self {
        Self::new()
    }
}

impl PlatformAdapter for LocalFixtureAdapter {
    fn descriptor(&self) -> &PlatformDescriptor {
        &self.descriptor
    }

    fn validate(&self, draft: &PlatformDraft) -> Vec<ValidationIssue> {
        let mut issues = Vec::new();
        if draft.title.as_deref().unwrap_or_default().trim().is_empty() {
            issues.push(issue("title_required", "Title is required", "title"));
        }
        if draft.body.trim().is_empty() {
            issues.push(issue("body_required", "Body is required", "body"));
        }
        if draft.asset_ids.len() != 1 {
            issues.push(issue(
                "one_asset_required",
                "The fixture accepts exactly one local image",
                "asset_ids",
            ));
        }
        issues
    }

    fn initial_state(&self, draft: &PlatformDraft) -> AdapterState {
        AdapterState {
            step: "title".into(),
            data: json!({
                "title": draft.title,
                "body": draft.body,
                "asset": draft.asset_ids.first(),
            }),
        }
    }

    fn entry_url(&self, _state: &AdapterState) -> Option<String> {
        Some("http://localhost:8765/fixtures/local-editor.html".into())
    }

    fn next(
        &self,
        state: &AdapterState,
        observation: &Observation,
    ) -> Result<Decision, AdapterError> {
        if observation.page_state.get("published") == Some(&Value::Bool(true)) {
            return Ok(Decision::Succeeded {
                state: state.clone(),
                summary: "Fixture flow completed".into(),
            });
        }
        let title = state
            .data
            .get("title")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_owned();
        let body = state
            .data
            .get("body")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_owned();
        let asset = state
            .data
            .get("asset")
            .and_then(Value::as_str)
            .unwrap_or_default();
        match state.step.as_str() {
            "title" => Ok(act(
                "body",
                state,
                Action::new(ActionKind::PasteText {
                    target: "title".into(),
                    text: title,
                }),
            )),
            "body" => Ok(act(
                "upload",
                state,
                Action::new(ActionKind::PasteText {
                    target: "body".into(),
                    text: body,
                }),
            )),
            "upload" => Ok(act(
                "publish",
                state,
                Action::new(ActionKind::UploadFiles {
                    target: "images".into(),
                    paths: vec![PathBuf::from(asset)],
                }),
            )),
            "publish" => Ok(act(
                "confirm",
                state,
                Action::committing(ActionKind::Click {
                    target: "publish".into(),
                }),
            )),
            "confirm" => Ok(Decision::NeedsHuman {
                state: state.clone(),
                reason: "Fixture did not report a completed flow".into(),
            }),
            step => Err(AdapterError::new(format!("Unknown fixture step: {step}"))),
        }
    }
}

fn act(step: &str, previous: &AdapterState, action: Action) -> Decision {
    Decision::Act {
        next_state: AdapterState {
            step: step.into(),
            data: previous.data.clone(),
        },
        action,
    }
}

fn issue(code: &str, message: &str, field: &str) -> ValidationIssue {
    ValidationIssue {
        code: code.into(),
        message: message.into(),
        field: Some(field.into()),
    }
}
