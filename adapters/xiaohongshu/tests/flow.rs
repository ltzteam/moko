use async_trait::async_trait;
use moko_adapter_xiaohongshu::XiaohongshuAdapter;
use moko_protocol::{
    Action, ActionKind, Decision, ElementSnapshot, Observation, PlatformDraft, PlatformId,
    TaskStatus,
};
use moko_runtime::{EffectExecutor, ExecutorError, PlatformAdapter, SerialRunner};
use serde_json::json;
use std::collections::VecDeque;
use std::sync::Mutex;
use tokio_util::sync::CancellationToken;

struct FixtureExecutor {
    observations: Mutex<VecDeque<Observation>>,
    actions: Mutex<Vec<Action>>,
}

#[async_trait]
impl EffectExecutor for FixtureExecutor {
    async fn observe(&self) -> Result<Observation, ExecutorError> {
        self.observations
            .lock()
            .unwrap()
            .pop_front()
            .ok_or_else(|| ExecutorError::new("No observation"))
    }
    async fn execute(
        &self,
        action: &Action,
        _observation: &Observation,
    ) -> Result<(), ExecutorError> {
        self.actions.lock().unwrap().push(action.clone());
        Ok(())
    }
}

fn editor() -> Observation {
    serde_json::from_str(include_str!("../fixtures/synthetic-editor.json")).expect("fixture")
}

fn draft() -> PlatformDraft {
    PlatformDraft {
        id: "draft-1".into(),
        platform_id: PlatformId::from("xiaohongshu"),
        source_revision: 1,
        revision: 1,
        title: Some("测试标题".into()),
        body: "测试正文".into(),
        asset_ids: vec!["/tmp/one.png".into()],
        tags: Vec::new(),
        config: json!({}),
    }
}

fn set_value(observation: &mut Observation, key: &str, value: &str) {
    for element in &mut observation.elements {
        if element.key == key {
            element.value = Some(value.into());
        }
    }
}

fn add_node(observation: &mut Observation, key: &str, text: &str) {
    let node: ElementSnapshot = serde_json::from_value(json!({
        "key": key, "role": "button", "text": text, "value": "",
        "bounds": {"x": 100.0, "y": 100.0, "width": 100.0, "height": 40.0},
        "visible": true, "enabled": true,
    }))
    .expect("node");
    observation.elements.push(node);
}

#[tokio::test]
async fn completes_readback_preview_and_explicit_success_flow() {
    let adapter = XiaohongshuAdapter::new();
    let mut observations = vec![editor(), editor(), editor(), editor()];
    let mut uploaded = editor();
    add_node(&mut uploaded, "xhs.preview", "image 1");
    observations.push(uploaded.clone());
    observations.push(uploaded.clone());
    observations.push(uploaded.clone());
    observations.push(uploaded.clone());
    let mut titled = uploaded.clone();
    set_value(&mut titled, "xhs.title", "测试标题");
    observations.push(titled);
    observations.push(uploaded.clone());
    let mut body = uploaded.clone();
    set_value(&mut body, "xhs.body", "测试正文");
    observations.push(body.clone());
    let mut review = body;
    set_value(&mut review, "xhs.title", "测试标题");
    observations.push(review);
    let mut success = editor();
    success.url = "https://creator.xiaohongshu.com/publish/success".into();
    observations.push(success);

    let executor = FixtureExecutor {
        observations: Mutex::new(observations.into()),
        actions: Mutex::new(Vec::new()),
    };
    let image = std::env::temp_dir().join(format!("moko-xhs-{}.png", uuid::Uuid::new_v4()));
    std::fs::write(&image, b"test image").expect("image fixture");
    let mut draft = draft();
    draft.asset_ids = vec![image.to_string_lossy().into_owned()];
    let result = SerialRunner::default()
        .run(&adapter, &executor, draft, CancellationToken::new())
        .await;
    let _ = std::fs::remove_file(image);
    assert_eq!(
        result.status,
        TaskStatus::Succeeded,
        "{}",
        result.message.unwrap_or_default()
    );
    let actions = executor.actions.lock().unwrap();
    assert!(actions
        .iter()
        .any(|action| matches!(action.kind, ActionKind::UploadFiles { .. })));
    assert!(actions.iter().any(|action| matches!(&action.kind, ActionKind::PasteText { target, .. } if target == "xhs.title")));
    assert!(actions.last().expect("publish").committing);
}

#[test]
fn validates_real_xiaohongshu_limits() {
    let adapter = XiaohongshuAdapter::new();
    let mut invalid = draft();
    invalid.title = Some("标".repeat(21));
    invalid.asset_ids.clear();
    invalid.tags = vec!["共创".into(), "共创".into()];
    let issues = adapter.validate(&invalid);
    assert!(issues.iter().any(|issue| issue.code == "title_too_long"));
    assert!(issues
        .iter()
        .any(|issue| issue.code == "image_count_invalid"));
    assert!(issues.iter().any(|issue| issue.code == "topic_invalid"));
}

#[test]
fn existing_draft_and_upload_count_mismatch_require_human() {
    let adapter = XiaohongshuAdapter::new();
    let mut existing = editor();
    set_value(&mut existing, "xhs.title", "用户已有草稿");
    let mut state = adapter.initial_state(&draft());
    state.step = "preflight".into();
    assert!(matches!(
        adapter.next(&state, &existing),
        Ok(Decision::NeedsHuman { .. })
    ));

    state.step = "upload".into();
    state.data["upload_index"] = json!(1);
    assert!(matches!(
        adapter.next(&state, &editor()),
        Ok(Decision::NeedsHuman { .. })
    ));
}

#[test]
fn topic_candidate_is_hovered_then_clicked() {
    let adapter = XiaohongshuAdapter::new();
    let mut state = adapter.initial_state(&draft());
    state.step = "topic_candidates".into();
    state.data["tags"] = json!(["共创"]);
    let mut candidate = editor();
    add_node(&mut candidate, "xhs.topic_candidate", "#共创");
    let decision = adapter.next(&state, &candidate).expect("hover");
    assert!(matches!(
        decision,
        Decision::Act {
            action: Action {
                kind: ActionKind::Hover { .. },
                ..
            },
            ..
        }
    ));
    let Decision::Act { next_state, .. } = decision else {
        unreachable!()
    };
    assert!(matches!(
        adapter.next(&next_state, &candidate),
        Ok(Decision::Act {
            action: Action {
                kind: ActionKind::Click { .. },
                ..
            },
            ..
        })
    ));
}

#[test]
fn missing_topic_candidate_falls_back_to_verified_plain_text() {
    let adapter = XiaohongshuAdapter::new();
    let mut state = adapter.initial_state(&draft());
    state.step = "topic_candidates".into();
    state.data["tags"] = json!(["共创"]);
    state.data["attempts"] = json!(20);
    let decision = adapter.next(&state, &editor()).expect("plain text");
    assert!(matches!(
        decision,
        Decision::Act {
            action: Action {
                kind: ActionKind::InsertText { .. },
                ..
            },
            ..
        }
    ));
    let Decision::Act { next_state, .. } = decision else {
        unreachable!()
    };
    let mut written = editor();
    set_value(&mut written, "xhs.body", "测试正文\n\n#共创 ");
    assert!(
        matches!(adapter.next(&next_state, &written), Ok(Decision::Act { next_state, .. }) if next_state.step == "review")
    );
}

#[test]
fn upload_page_does_not_require_title_and_body_before_first_image() {
    let adapter = XiaohongshuAdapter::new();
    let mut state = adapter.initial_state(&draft());
    state.step = "await_editor".into();
    let mut upload_only = editor();
    upload_only
        .elements
        .retain(|element| !matches!(element.key.as_str(), "xhs.title" | "xhs.body"));
    let ready = adapter.next(&state, &upload_only).expect("upload ready");
    let Decision::Act { next_state, .. } = ready else {
        unreachable!()
    };
    assert_eq!(next_state.step, "preflight");
    let upload = adapter
        .next(&next_state, &upload_only)
        .expect("upload action");
    assert!(matches!(
        upload,
        Decision::Act {
            action: Action {
                kind: ActionKind::UploadFiles { .. },
                ..
            },
            ..
        }
    ));
}

#[test]
fn hidden_file_input_uses_the_innermost_visible_upload_surface() {
    let adapter = XiaohongshuAdapter::new();
    let mut state = adapter.initial_state(&draft());
    state.step = "upload".into();
    let mut page = editor();
    for element in &mut page.elements {
        if element.key == "xhs.file" {
            element.visible = false;
        }
    }
    for (text, width, height) in [
        ("上传图片 外层", 1072.0, 720.0),
        ("上传图片 中层", 1040.0, 704.0),
        ("上传图片，或写文字生成图片", 974.0, 422.0),
    ] {
        add_node(&mut page, "xhs.upload_surface", text);
        let surface = page.elements.last_mut().expect("surface");
        surface.bounds.width = width;
        surface.bounds.height = height;
    }
    let decision = adapter.next(&state, &page).expect("upload action");
    let Decision::Act {
        action:
            Action {
                kind: ActionKind::UploadFiles { target, .. },
                ..
            },
        ..
    } = decision
    else {
        unreachable!()
    };
    let index = target
        .split('#')
        .nth(1)
        .expect("indexed target")
        .parse::<usize>()
        .expect("index");
    assert_eq!(page.elements[index].bounds.width, 974.0);
}

#[test]
fn binds_tab_only_after_editor_is_ready() {
    let adapter = XiaohongshuAdapter::new();
    let mut state = adapter.initial_state(&draft());
    let mut early = editor();
    early.url = "https://creator.xiaohongshu.com/".into();
    early.tab_id = Some(99);
    let decision = adapter.next(&state, &early).expect("navigate");
    let Decision::Act { next_state, .. } = decision else {
        unreachable!()
    };
    assert!(next_state.data.get("tab_id").is_none());

    state.step = "await_editor".into();
    let ready = adapter.next(&state, &editor()).expect("ready");
    let Decision::Act { next_state, .. } = ready else {
        unreachable!()
    };
    assert_eq!(next_state.data.get("tab_id"), Some(&json!(7)));
}

#[test]
fn unchanged_editor_after_submit_is_unconfirmed() {
    let adapter = XiaohongshuAdapter::new();
    let mut state = adapter.initial_state(&draft());
    state.step = "confirm".into();
    state.data["attempts"] = json!(90);
    assert!(matches!(
        adapter.next(&state, &editor()),
        Ok(Decision::NeedsHuman { .. })
    ));
}

#[test]
fn login_page_requires_human_before_any_action() {
    let adapter = XiaohongshuAdapter::new();
    let state = adapter.initial_state(&draft());
    let mut login = editor();
    login.url = "https://creator.xiaohongshu.com/login".into();
    assert!(matches!(
        adapter.next(&state, &login),
        Ok(Decision::NeedsHuman { .. })
    ));
}
