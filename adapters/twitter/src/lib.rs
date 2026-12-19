use moko_protocol::{
    Action, ActionKind, AdapterState, Decision, Observation, PlatformDescriptor, PlatformDraft,
    PlatformId, ValidationIssue,
};
use moko_runtime::{AdapterError, PlatformAdapter, PROTOCOL_VERSION};
use serde_json::{json, Value};
use std::path::Path;

pub struct TwitterAdapter {
    descriptor: PlatformDescriptor,
}

impl TwitterAdapter {
    pub fn new() -> Self {
        Self {
            descriptor: PlatformDescriptor {
                id: PlatformId::from("twitter"),
                display_name: "Twitter 单条 Post".into(),
                adapter_version: "0.1.0".into(),
                protocol_version: PROTOCOL_VERSION,
                capabilities: vec![
                    "image_text".into(),
                    "single_post".into(),
                    "human_takeover".into(),
                ],
            },
        }
    }
}

impl Default for TwitterAdapter {
    fn default() -> Self {
        Self::new()
    }
}

impl PlatformAdapter for TwitterAdapter {
    fn descriptor(&self) -> &PlatformDescriptor {
        &self.descriptor
    }

    fn validate(&self, draft: &PlatformDraft) -> Vec<ValidationIssue> {
        let mut issues = Vec::new();
        if draft.body.trim().is_empty() {
            issues.push(issue("body_required", "Post body is required", "body"));
        }
        if draft.asset_ids.len() > 4 {
            issues.push(issue(
                "too_many_images",
                "A single post supports at most four images",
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
        let max = draft
            .config
            .get("max_weighted_chars")
            .and_then(Value::as_u64)
            .unwrap_or(280);
        let length = weighted_post_length(&combined_body(draft)) as u64;
        if length > max {
            issues.push(issue(
                "post_too_long",
                format!("Post weighted length {length} exceeds {max}"),
                "body",
            ));
        }
        issues
    }

    fn initial_state(&self, draft: &PlatformDraft) -> AdapterState {
        AdapterState {
            step: "start".into(),
            data: json!({
                "body": combined_body(draft),
                "assets": draft.asset_ids,
                "upload_index": 0,
                "editor_url": draft.config.get("editor_url").and_then(Value::as_str).unwrap_or("https://x.com/compose/post"),
            }),
        }
    }

    fn entry_url(&self, state: &AdapterState) -> Option<String> {
        Some(text(state, "editor_url"))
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
            "start" | "await_editor" => {
                if requires_human(observation) {
                    return Ok(human(
                        state,
                        "Login, verification, or a dialog requires attention",
                    ));
                }
                if editor_ready(observation) {
                    return Ok(body_action(state, observation));
                }
                if state.step == "start" {
                    Ok(act(
                        "await_editor",
                        state,
                        Action::new(ActionKind::Navigate {
                            url: text(state, "editor_url"),
                        }),
                    ))
                } else {
                    Ok(act(
                        "await_editor",
                        state,
                        Action::new(ActionKind::Wait { duration_ms: 750 }),
                    ))
                }
            }
            "body" => Ok(body_action(state, observation)),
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
                    let target = target(
                        observation,
                        "twitter.publish",
                        "button",
                        &["Post", "发布", "发帖"],
                    )
                    .ok_or_else(|| AdapterError::new("Post button is unavailable"))?;
                    return Ok(act(
                        "confirm",
                        state,
                        Action::committing(ActionKind::Click { target }),
                    ));
                }
                let target = upload_target(observation)
                    .ok_or_else(|| AdapterError::new("Image upload is unavailable"))?;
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
                        summary: "Twitter adapter flow completed".into(),
                    })
                } else {
                    Ok(human(
                        state,
                        "Submission success was not observed; review the platform before retrying",
                    ))
                }
            }
            step => Err(AdapterError::new(format!("Unknown Twitter step: {step}"))),
        }
    }
}

fn combined_body(draft: &PlatformDraft) -> String {
    let tags = draft
        .tags
        .iter()
        .map(|tag| format!("#{}", tag.trim_start_matches('#')))
        .collect::<Vec<_>>()
        .join(" ");
    if tags.is_empty() {
        draft.body.clone()
    } else {
        format!("{}\n\n{}", draft.body, tags)
    }
}

pub fn weighted_post_length(text: &str) -> usize {
    // Conservative validation: non-ASCII code points count as two. Account-specific
    // limits can be lowered or raised in config; this is not a claim of parity with X's internal tokenizer.
    text.chars()
        .map(|character| if character.is_ascii() { 1 } else { 2 })
        .sum()
}

fn body_action(state: &AdapterState, observation: &Observation) -> Decision {
    match target(
        observation,
        "twitter.body",
        "textbox",
        &["happening", "新鲜事", "帖子"],
    ) {
        Some(target) => act(
            "upload",
            state,
            Action::new(ActionKind::PasteText {
                target,
                text: text(state, "body"),
            }),
        ),
        None => human(state, "Post editor was not recognized"),
    }
}

fn editor_ready(observation: &Observation) -> bool {
    target(
        observation,
        "twitter.body",
        "textbox",
        &["happening", "新鲜事", "帖子"],
    )
    .is_some()
        && upload_target(observation).is_some()
        && target(
            observation,
            "twitter.publish",
            "button",
            &["Post", "发布", "发帖"],
        )
        .is_some()
}

fn upload_target(observation: &Observation) -> Option<String> {
    target(
        observation,
        "twitter.images",
        "file",
        &["Photo", "图片", "Media"],
    )
    .or_else(|| {
        target(
            observation,
            "twitter.upload",
            "button",
            &["Photo", "图片", "Media"],
        )
    })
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
                    && terms.iter().any(|term| {
                        element
                            .text
                            .as_deref()
                            .unwrap_or_default()
                            .to_lowercase()
                            .contains(&term.to_lowercase())
                    })
            })
        })
        .map(|element| element.key.clone())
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

fn issue(code: &str, message: impl Into<String>, field: &str) -> ValidationIssue {
    ValidationIssue {
        code: code.into(),
        message: message.into(),
        field: Some(field.into()),
    }
}
