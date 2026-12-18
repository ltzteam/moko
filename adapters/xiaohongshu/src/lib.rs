use moko_protocol::{
    Action, ActionKind, AdapterState, Decision, Observation, PlatformDescriptor, PlatformDraft,
    PlatformId, ValidationIssue,
};
use moko_runtime::{AdapterError, PlatformAdapter, PROTOCOL_VERSION};
use serde_json::{json, Value};
use std::path::Path;

pub struct XiaohongshuAdapter {
    descriptor: PlatformDescriptor,
}

impl XiaohongshuAdapter {
    pub fn new() -> Self {
        Self {
            descriptor: PlatformDescriptor {
                id: PlatformId::from("xiaohongshu"),
                display_name: "小红书图文".into(),
                adapter_version: "0.1.0".into(),
                protocol_version: PROTOCOL_VERSION,
                capabilities: vec![
                    "image_text".into(),
                    "ordered_upload".into(),
                    "human_takeover".into(),
                ],
            },
        }
    }

    fn start_action(&self, state: &AdapterState, observation: &Observation) -> Decision {
        if requires_human(observation) {
            return human(
                state,
                "Login, verification, or an unrecognized dialog requires attention",
            );
        }
        if editor_ready(observation) {
            return title_action(state, observation);
        }
        Decision::Act {
            next_state: with_step(state, "await_editor"),
            action: Action::new(ActionKind::Navigate {
                url: state
                    .data
                    .get("editor_url")
                    .and_then(Value::as_str)
                    .unwrap_or("https://creator.xiaohongshu.com/publish/publish")
                    .into(),
            }),
        }
    }
}

impl Default for XiaohongshuAdapter {
    fn default() -> Self {
        Self::new()
    }
}

impl PlatformAdapter for XiaohongshuAdapter {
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
        if draft.asset_ids.is_empty() {
            issues.push(issue(
                "images_required",
                "At least one image is required",
                "asset_ids",
            ));
        }
        if draft
            .asset_ids
            .iter()
            .any(|path| !Path::new(path).is_absolute())
        {
            issues.push(issue(
                "local_images_required",
                "Images must use resolved absolute local paths",
                "asset_ids",
            ));
        }
        if let Some(max_assets) = draft.config.get("max_assets").and_then(Value::as_u64) {
            if draft.asset_ids.len() as u64 > max_assets {
                issues.push(issue(
                    "too_many_images",
                    "Image count exceeds the configured platform limit",
                    "asset_ids",
                ));
            }
        }
        issues
    }

    fn initial_state(&self, draft: &PlatformDraft) -> AdapterState {
        let tags = draft
            .tags
            .iter()
            .map(|tag| format!("#{}", tag.trim_start_matches('#')))
            .collect::<Vec<_>>()
            .join(" ");
        let body = if tags.is_empty() {
            draft.body.clone()
        } else {
            format!("{}\n\n{}", draft.body, tags)
        };
        AdapterState {
            step: "start".into(),
            data: json!({
                "title": draft.title,
                "body": body,
                "assets": draft.asset_ids,
                "upload_index": 0,
                "editor_url": draft.config.get("editor_url").and_then(Value::as_str).unwrap_or("https://creator.xiaohongshu.com/publish/publish"),
            }),
        }
    }

    fn next(
        &self,
        state: &AdapterState,
        observation: &Observation,
    ) -> Result<Decision, AdapterError> {
        if !matches!(state.step.as_str(), "start" | "await_editor") && requires_human(observation) {
            return Ok(human(
                state,
                "A dialog or verification interrupted the publishing flow",
            ));
        }
        match state.step.as_str() {
            "start" => Ok(self.start_action(state, observation)),
            "await_editor" => {
                if requires_human(observation) {
                    Ok(human(state, "Login or verification requires attention"))
                } else if editor_ready(observation) {
                    Ok(title_action(state, observation))
                } else {
                    Ok(act(
                        "await_editor",
                        state,
                        Action::new(ActionKind::Wait { duration_ms: 750 }),
                    ))
                }
            }
            "title" => Ok(title_action(state, observation)),
            "body" => {
                let target = target(observation, "xhs.body", "textbox", &["正文", "描述"])
                    .ok_or_else(|| AdapterError::new("Body editor is unavailable"))?;
                Ok(act(
                    "upload",
                    state,
                    Action::new(ActionKind::PasteText {
                        target,
                        text: text(state, "body"),
                    }),
                ))
            }
            "upload" => {
                let index = state
                    .data
                    .get("upload_index")
                    .and_then(Value::as_u64)
                    .unwrap_or(0) as usize;
                let assets = state
                    .data
                    .get("assets")
                    .and_then(Value::as_array)
                    .cloned()
                    .unwrap_or_default();
                if index >= assets.len() {
                    let target = target(observation, "xhs.publish", "button", &["发布"])
                        .ok_or_else(|| AdapterError::new("Publish button is unavailable"))?;
                    return Ok(act(
                        "confirm",
                        state,
                        Action::committing(ActionKind::Click { target }),
                    ));
                }
                let target = upload_target(observation)
                    .ok_or_else(|| AdapterError::new("Image upload input is unavailable"))?;
                let path = assets[index]
                    .as_str()
                    .ok_or_else(|| AdapterError::new("Invalid asset path"))?;
                let mut next_state = with_step(state, "upload_settle");
                next_state.data["upload_index"] = json!(index + 1);
                Ok(Decision::Act {
                    next_state,
                    action: Action::new(ActionKind::UploadFiles {
                        target,
                        paths: vec![Path::new(path).to_path_buf()],
                    })
                    .with_timeout(120_000),
                })
            }
            "upload_settle" => Ok(act(
                "upload",
                state,
                Action::new(ActionKind::Wait { duration_ms: 1_000 }),
            )),
            "confirm" => {
                let confirmed = observation
                    .page_state
                    .get("submission_succeeded")
                    .and_then(Value::as_bool)
                    == Some(true)
                    || observation
                        .page_state
                        .get("published")
                        .and_then(Value::as_bool)
                        == Some(true);
                if confirmed {
                    Ok(Decision::Succeeded {
                        state: state.clone(),
                        summary: "Xiaohongshu adapter flow completed".into(),
                    })
                } else {
                    Ok(human(
                        state,
                        "Submission success was not observed; review the platform before retrying",
                    ))
                }
            }
            step => Err(AdapterError::new(format!(
                "Unknown Xiaohongshu step: {step}"
            ))),
        }
    }
}

fn title_action(state: &AdapterState, observation: &Observation) -> Decision {
    match target(observation, "xhs.title", "textbox", &["标题"]) {
        Some(target) => act(
            "body",
            state,
            Action::new(ActionKind::PasteText {
                target,
                text: text(state, "title"),
            }),
        ),
        None => human(state, "Title editor was not recognized"),
    }
}

fn editor_ready(observation: &Observation) -> bool {
    target(observation, "xhs.title", "textbox", &["标题"]).is_some()
        && target(observation, "xhs.body", "textbox", &["正文", "描述"]).is_some()
        && upload_target(observation).is_some()
        && target(observation, "xhs.publish", "button", &["发布"]).is_some()
}

fn target(observation: &Observation, explicit: &str, role: &str, terms: &[&str]) -> Option<String> {
    observation
        .elements
        .iter()
        .find(|element| element.key == explicit && element.visible && element.enabled)
        .or_else(|| {
            observation.elements.iter().find(|element| {
                element.visible
                    && element.enabled
                    && element.role.as_deref() == Some(role)
                    && terms
                        .iter()
                        .any(|term| element.text.as_deref().unwrap_or_default().contains(term))
            })
        })
        .map(|element| element.key.clone())
}

fn upload_target(observation: &Observation) -> Option<String> {
    target(observation, "xhs.images", "file", &["上传", "图片"])
        .or_else(|| target(observation, "xhs.upload", "button", &["上传", "图片"]))
}

fn requires_human(observation: &Observation) -> bool {
    observation.url.contains("login")
        || observation
            .page_state
            .get("challenge")
            .and_then(Value::as_bool)
            .unwrap_or(false)
        || observation
            .page_state
            .get("logged_in")
            .and_then(Value::as_bool)
            == Some(false)
        || observation
            .page_state
            .get("error")
            .and_then(Value::as_str)
            .is_some_and(|text| !text.is_empty())
        || observation
            .page_state
            .get("dialog_text")
            .and_then(Value::as_str)
            .is_some_and(|text| !text.is_empty())
}

fn act(step: &str, state: &AdapterState, action: Action) -> Decision {
    Decision::Act {
        next_state: with_step(state, step),
        action,
    }
}

fn with_step(state: &AdapterState, step: &str) -> AdapterState {
    AdapterState {
        step: step.into(),
        data: state.data.clone(),
    }
}

fn human(state: &AdapterState, reason: &str) -> Decision {
    Decision::NeedsHuman {
        state: state.clone(),
        reason: reason.into(),
    }
}

fn text(state: &AdapterState, key: &str) -> String {
    state
        .data
        .get(key)
        .and_then(Value::as_str)
        .unwrap_or_default()
        .into()
}

fn issue(code: &str, message: &str, field: &str) -> ValidationIssue {
    ValidationIssue {
        code: code.into(),
        message: message.into(),
        field: Some(field.into()),
    }
}
