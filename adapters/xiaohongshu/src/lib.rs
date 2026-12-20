use moko_protocol::{
    Action, ActionKind, AdapterState, Decision, ElementSnapshot, Observation, ObservationQuery,
    PlatformDescriptor, PlatformDraft, PlatformId, SelectorQuery, ValidationIssue,
};
use moko_runtime::{AdapterError, PlatformAdapter, PROTOCOL_VERSION};
use serde_json::{json, Value};
use std::path::Path;
use std::sync::OnceLock;

static SELECTORS: OnceLock<Vec<SelectorQuery>> = OnceLock::new();
const EDITOR_URL: &str =
    "https://creator.xiaohongshu.com/publish/publish?source=official&target=image";
const STORAGE_KEYS: [&str; 3] = ["USER_INFO_FOR_BIZ", "USER_INFO", "snsWebPublishCurrentUser"];

pub struct XiaohongshuAdapter {
    descriptor: PlatformDescriptor,
}

impl XiaohongshuAdapter {
    pub fn new() -> Self {
        Self {
            descriptor: PlatformDescriptor {
                id: PlatformId::from("xiaohongshu"),
                display_name: "小红书图文".into(),
                adapter_version: "0.2.0".into(),
                protocol_version: PROTOCOL_VERSION,
                capabilities: vec![
                    "image_text".into(),
                    "ordered_upload".into(),
                    "readback".into(),
                    "human_takeover".into(),
                ],
            },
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
        let title = draft.title.as_deref().unwrap_or_default().trim();
        if title.is_empty() {
            issues.push(issue("title_required", "标题不能为空", "title"));
        } else if title.encode_utf16().count() > 20 {
            issues.push(issue(
                "title_too_long",
                "标题最多 20 个 UTF-16 码元",
                "title",
            ));
        }
        let mut seen = std::collections::HashSet::new();
        let mut length = draft.body.encode_utf16().count();
        if draft.tags.len() > 10 {
            issues.push(issue("too_many_topics", "话题最多 10 个", "tags"));
        }
        for tag in &draft.tags {
            let tag = tag.trim().trim_start_matches('#').trim();
            if tag.is_empty() || tag.contains(['\r', '\n']) || !seen.insert(tag.to_lowercase()) {
                issues.push(issue(
                    "topic_invalid",
                    "话题不能为空、重复或包含换行",
                    "tags",
                ));
            }
            length += format!(" #{tag}").encode_utf16().count();
        }
        if draft.body.trim().is_empty() || length > 1000 {
            issues.push(issue(
                "content_length_invalid",
                "正文及话题合计需在 1-1000 字以内",
                "body",
            ));
        }
        if !(1..=9).contains(&draft.asset_ids.len()) {
            issues.push(issue("image_count_invalid", "图片需要 1-9 张", "asset_ids"));
        }
        for path in &draft.asset_ids {
            let path = Path::new(path);
            let valid_extension = path
                .extension()
                .and_then(|value| value.to_str())
                .is_some_and(|ext| {
                    matches!(
                        ext.to_ascii_lowercase().as_str(),
                        "jpg" | "jpeg" | "png" | "webp"
                    )
                });
            if !path.is_absolute() || !path.is_file() || !valid_extension {
                issues.push(issue(
                    "image_invalid",
                    format!("图片必须是可读的本地 JPEG/PNG/WebP：{path:?}"),
                    "asset_ids",
                ));
            } else if path
                .metadata()
                .map(|metadata| metadata.len() > 10 * 1024 * 1024)
                .unwrap_or(true)
            {
                issues.push(issue(
                    "image_too_large",
                    "单张图片不能超过 10 MiB",
                    "asset_ids",
                ));
            }
        }
        issues
    }

    fn initial_state(&self, draft: &PlatformDraft) -> AdapterState {
        AdapterState {
            step: "start".into(),
            data: json!({
                "title": draft.title,
                "body": draft.body,
                "filled_body": draft.body,
                "tags": draft.tags,
                "tag_index": 0,
                "assets": draft.asset_ids,
                "upload_index": 0,
                "topic_count": 0,
                "attempts": 0,
                "editor_url": draft.config.get("editor_url").and_then(Value::as_str).unwrap_or(EDITOR_URL),
            }),
        }
    }

    fn entry_url(&self, state: &AdapterState) -> Option<String> {
        Some(text(state, "editor_url"))
    }

    fn observation_query(&self, state: &AdapterState) -> ObservationQuery {
        ObservationQuery {
            tab_id: state.data.get("tab_id").and_then(Value::as_u64),
            selectors: selectors().clone(),
            storage_keys: STORAGE_KEYS.iter().map(|key| (*key).to_owned()).collect(),
        }
    }

    fn next(
        &self,
        state: &AdapterState,
        observation: &Observation,
    ) -> Result<Decision, AdapterError> {
        let mut state = bind_observation(state, observation);
        if guard_present(observation) {
            return Ok(human(&state, "页面需要登录或验证，已停止"));
        }
        if let Some(expected) = expected_account(&state) {
            if let Some(actual) = account(observation) {
                if actual != expected {
                    return Ok(human(&state, "发布账号已变化，已停止"));
                }
            }
        }
        if let Some(account) = account(observation) {
            state.data["account"] = json!(account);
        }
        match state.step.as_str() {
            "start" => {
                if on_editor(observation) {
                    Ok(wait_or(&mut state, "await_editor", 0, 1))
                } else {
                    Ok(act(
                        &state,
                        "await_editor",
                        Action::new(ActionKind::Navigate {
                            url: text(&state, "editor_url"),
                        }),
                    ))
                }
            }
            "await_editor" => {
                if on_editor(observation)
                    && upload_ready(observation)
                    && account(observation).is_some()
                {
                    if let Some(tab_id) = observation.tab_id {
                        state.data["tab_id"] = json!(tab_id);
                    }
                    Ok(act(
                        &state,
                        "preflight",
                        Action::new(ActionKind::Wait { duration_ms: 0 }),
                    ))
                } else {
                    Ok(wait_or(&mut state, "await_editor", 750, 120))
                }
            }
            "preflight" => {
                if expected_account(&state).is_none() {
                    return Ok(human(&state, "创作者账号信息未就绪"));
                }
                let title = field(observation, "xhs.title")?
                    .map(|field| field.value.unwrap_or_default())
                    .unwrap_or_default();
                let body = field(observation, "xhs.body")?
                    .map(|field| field.value.unwrap_or_default())
                    .unwrap_or_default();
                if !title.trim().is_empty()
                    || !body.trim().is_empty()
                    || count(observation, "xhs.preview") != 0
                {
                    return Ok(human(&state, "发布页面已有草稿，未覆盖"));
                }
                upload_decision(&mut state, observation)
            }
            "upload" => upload_decision(&mut state, observation),
            "upload_settle" => upload_settle(&mut state, observation),
            "guide" => guide_decision(&mut state, observation),
            "guide_wait" => {
                if unique(observation, "xhs.guide", true)?.is_some() {
                    Ok(wait_or(&mut state, "guide_wait", 250, 20))
                } else {
                    title_decision(&mut state, observation)
                }
            }
            "title" => title_decision(&mut state, observation),
            "title_verify" => {
                if field(observation, "xhs.title")?
                    .and_then(|field| field.value)
                    .map(|value| normalize(&value))
                    .as_deref()
                    == Some(normalize(&text(&state, "title")).as_str())
                {
                    body_decision(&mut state, observation)
                } else {
                    Ok(wait_or(&mut state, "title_verify", 250, 20))
                }
            }
            "body" => body_decision(&mut state, observation),
            "body_verify" => {
                if field(observation, "xhs.body")?
                    .and_then(|field| field.value)
                    .map(|value| normalize(&value))
                    .as_deref()
                    == Some(normalize(&text(&state, "body")).as_str())
                {
                    after_body(&mut state, observation)
                } else {
                    Ok(wait_or(&mut state, "body_verify", 250, 20))
                }
            }
            "topic_start" => topic_start(&mut state, observation),
            "topic_input" => {
                let editor = required_field(observation, "xhs.body")?;
                if !editor.focused || !editor.caret_at_end {
                    return Ok(human(&state, "话题输入焦点或光标不在正文末尾"));
                }
                let tag = current_tag(&state);
                Ok(act(
                    &state,
                    "topic_candidates",
                    Action::new(ActionKind::InsertText {
                        text: format!("#{tag}"),
                    }),
                ))
            }
            "topic_candidates" => topic_candidates(&mut state, observation),
            "topic_hover" => {
                if topic_candidate(observation, &current_tag(&state))?.is_some() {
                    Ok(act(
                        &state,
                        "topic_verify",
                        Action::new(ActionKind::Click {
                            target: "xhs.topic_candidate".into(),
                        }),
                    ))
                } else {
                    Ok(human(&state, "话题候选已变化，停止选择"))
                }
            }
            "topic_verify" => topic_verify(&mut state, observation),
            "topic_plain_verify" => topic_plain_verify(&mut state, observation),
            "review" => review(&mut state, observation),
            "confirm" => {
                let success_path = observation.url.contains("/publish/success")
                    || observation.url.contains("/publish/publish-success");
                let success = unique(observation, "xhs.success", true)?.is_some_and(|node| {
                    node.text
                        .as_deref()
                        .unwrap_or_default()
                        .contains("发布成功")
                        || node
                            .text
                            .as_deref()
                            .unwrap_or_default()
                            .contains("定时发布设置成功")
                });
                if success_path || success {
                    Ok(Decision::Succeeded {
                        state,
                        summary: "小红书明确发布成功".into(),
                    })
                } else {
                    Ok(wait_or(&mut state, "confirm", 1_000, 90))
                }
            }
            step => Err(AdapterError::new(format!(
                "Unknown Xiaohongshu step: {step}"
            ))),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct Account {
    user_id: String,
    red_id: String,
}

fn selectors() -> &'static Vec<SelectorQuery> {
    SELECTORS.get_or_init(|| {
        serde_json::from_str(include_str!("../selectors.json"))
            .expect("valid Xiaohongshu selectors")
    })
}

fn bind_observation(state: &AdapterState, observation: &Observation) -> AdapterState {
    let mut bound = state.clone();
    if !matches!(state.step.as_str(), "start" | "await_editor") {
        if let Some(tab_id) = observation.tab_id {
            bound.data["tab_id"] = json!(tab_id);
        }
    }
    bound
}

fn upload_decision(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    let index = number(state, "upload_index") as usize;
    if count(observation, "xhs.preview") != index {
        return Ok(human(state, "图片预览数量与上传进度不符"));
    }
    let assets = state
        .data
        .get("assets")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    if index >= assets.len() {
        return Ok(act(
            state,
            "guide",
            Action::new(ActionKind::Wait { duration_ms: 0 }),
        ));
    }
    let files = safe_nodes(observation, "xhs.file", false)
        .into_iter()
        .filter(|node| node.enabled && accepts_image(node.attributes.get("accept")))
        .collect::<Vec<_>>();
    let selected = if index == 0 {
        if files.len() != 1 {
            return Ok(human(state, "首张图片上传控件不唯一"));
        }
        files[0].clone()
    } else {
        let multiple = files
            .iter()
            .filter(|node| node.multiple == Some(true))
            .cloned()
            .collect::<Vec<_>>();
        if multiple.len() == 1 {
            multiple[0].clone()
        } else if files.len() == 1 {
            files[0].clone()
        } else {
            return Ok(human(state, "追加图片上传控件不唯一"));
        }
    };
    let target = match upload_target(observation, &selected) {
        Some(target) => target,
        None => return Ok(human(state, "隐藏上传控件缺少唯一可见上传区域")),
    };
    state.data["pending_count"] = json!(index + 1);
    state.data["attempts"] = json!(0);
    Ok(act(
        state,
        "upload_settle",
        Action::new(ActionKind::UploadFiles {
            target,
            paths: vec![Path::new(
                assets[index]
                    .as_str()
                    .ok_or_else(|| AdapterError::new("Invalid asset"))?,
            )
            .to_path_buf()],
        })
        .with_timeout(120_000),
    ))
}

fn upload_settle(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    let pending = number(state, "pending_count") as usize;
    let actual = count(observation, "xhs.preview");
    if actual == pending {
        state.data["upload_index"] = json!(pending);
        state.data["attempts"] = json!(0);
        return Ok(act(
            state,
            "upload",
            Action::new(ActionKind::Wait { duration_ms: 250 }),
        ));
    }
    if actual > pending {
        return Ok(human(state, "图片数量意外增加"));
    }
    Ok(wait_or(state, "upload_settle", 500, 120))
}

fn guide_decision(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    if let Some(guide) = unique(observation, "xhs.guide", true)? {
        let text = guide.text.unwrap_or_default();
        if !text.contains("图片可以编辑啦") || !text.contains("我知道了") {
            return Ok(human(state, "图片编辑引导内容不符，未关闭"));
        }
        return Ok(act(
            state,
            "guide_wait",
            Action::new(ActionKind::Click {
                target: "xhs.guide_button".into(),
            }),
        ));
    }
    title_decision(state, observation)
}

fn title_decision(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    let field = required_field(observation, "xhs.title")?;
    let expected = text(state, "title");
    let current = field.value.unwrap_or_default();
    if !current.trim().is_empty() && normalize(&current) != normalize(&expected) {
        return Ok(human(state, "标题已有其他内容，未覆盖"));
    }
    if normalize(&current) == normalize(&expected) {
        return body_decision(state, observation);
    }
    Ok(act(
        state,
        "title_verify",
        Action::new(ActionKind::PasteText {
            target: "xhs.title".into(),
            text: expected,
        }),
    ))
}

fn body_decision(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    let field = required_field(observation, "xhs.body")?;
    let expected = text(state, "body");
    let current = field.value.unwrap_or_default();
    if !current.trim().is_empty() && normalize(&current) != normalize(&expected) {
        return Ok(human(state, "正文已有其他内容，未覆盖"));
    }
    if normalize(&current) == normalize(&expected) {
        return after_body(state, observation);
    }
    Ok(act(
        state,
        "body_verify",
        Action::new(ActionKind::PasteText {
            target: "xhs.body".into(),
            text: expected,
        }),
    ))
}

fn after_body(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    if let Some(field) = field(observation, "xhs.body")? {
        state.data["filled_body"] = json!(field.value.unwrap_or_default());
    }
    state.data["topic_count"] = json!(count(observation, "xhs.topic_node"));
    if number(state, "tag_index") >= tags(state).len() as u64 {
        Ok(act(
            state,
            "review",
            Action::new(ActionKind::Wait { duration_ms: 0 }),
        ))
    } else {
        state.data["enter_count"] = json!(0);
        Ok(act(
            state,
            "topic_start",
            Action::new(ActionKind::Wait { duration_ms: 0 }),
        ))
    }
}

fn topic_start(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    let editor = required_field(observation, "xhs.body")?;
    if !editor.focused {
        return Ok(act(
            state,
            "topic_start",
            Action::new(ActionKind::Click {
                target: "xhs.body".into(),
            }),
        ));
    }
    if !editor.caret_at_end {
        if number(state, "arrow_count") >= 20 {
            return Ok(human(state, "无法确认正文末尾光标"));
        }
        state.data["arrow_count"] = json!(number(state, "arrow_count") + 1);
        return Ok(act(
            state,
            "topic_start",
            Action::new(ActionKind::KeyPress {
                key: "ArrowDown".into(),
            }),
        ));
    }
    if number(state, "enter_count") < 2 {
        state.data["enter_count"] = json!(number(state, "enter_count") + 1);
        return Ok(act(
            state,
            "topic_start",
            Action::new(ActionKind::KeyPress {
                key: "Enter".into(),
            }),
        ));
    }
    Ok(act(
        state,
        "topic_input",
        Action::new(ActionKind::Wait { duration_ms: 0 }),
    ))
}

fn topic_candidates(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    if topic_candidate(observation, &current_tag(state))?.is_some() {
        return Ok(act(
            state,
            "topic_hover",
            Action::new(ActionKind::Hover {
                target: "xhs.topic_candidate".into(),
                duration_ms: 2_500,
            }),
        ));
    }
    if number(state, "attempts") < 20 {
        return Ok(wait_or(state, "topic_candidates", 250, 20));
    }
    Ok(act(
        state,
        "topic_plain_verify",
        Action::new(ActionKind::InsertText { text: " ".into() }),
    ))
}

fn topic_verify(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    let previous = number(state, "topic_count") as usize;
    let nodes = safe_nodes(observation, "xhs.topic_node", false);
    if nodes.len() == previous + 1 {
        let data = nodes[previous]
            .attributes
            .get("data-topic")
            .cloned()
            .unwrap_or_default();
        let name = serde_json::from_str::<Value>(&data)
            .ok()
            .and_then(|value| value.get("name").and_then(Value::as_str).map(str::to_owned));
        if name.as_deref().map(str::to_lowercase) != Some(current_tag(state).to_lowercase()) {
            return Ok(human(state, "插入的话题与请求不符"));
        }
        return advance_topic(state, observation, nodes.len());
    }
    if nodes.len() > previous + 1 {
        return Ok(human(state, "话题节点数量异常"));
    }
    Ok(wait_or(state, "topic_verify", 250, 20))
}

fn topic_plain_verify(
    state: &mut AdapterState,
    observation: &Observation,
) -> Result<Decision, AdapterError> {
    let field = required_field(observation, "xhs.body")?;
    let expected = format!("#{} ", current_tag(state));
    if !field.value.unwrap_or_default().ends_with(&expected)
        || count(observation, "xhs.topic_node") != number(state, "topic_count") as usize
    {
        return Ok(human(state, "纯文本话题写入结果不符"));
    }
    let topics = count(observation, "xhs.topic_node");
    advance_topic(state, observation, topics)
}

fn advance_topic(
    state: &mut AdapterState,
    observation: &Observation,
    topic_count: usize,
) -> Result<Decision, AdapterError> {
    state.data["tag_index"] = json!(number(state, "tag_index") + 1);
    state.data["topic_count"] = json!(topic_count);
    state.data["enter_count"] = json!(0);
    state.data["arrow_count"] = json!(0);
    state.data["attempts"] = json!(0);
    if let Some(field) = field(observation, "xhs.body")? {
        state.data["filled_body"] = json!(field.value.unwrap_or_default());
    }
    if number(state, "tag_index") >= tags(state).len() as u64 {
        Ok(act(
            state,
            "review",
            Action::new(ActionKind::Wait { duration_ms: 0 }),
        ))
    } else {
        Ok(act(
            state,
            "topic_start",
            Action::new(ActionKind::Wait { duration_ms: 0 }),
        ))
    }
}

fn review(state: &mut AdapterState, observation: &Observation) -> Result<Decision, AdapterError> {
    if !on_editor(observation) {
        return Ok(human(state, "页面已离开发布编辑器"));
    }
    if expected_account(state)
        .is_some_and(|expected| account(observation).as_ref() != Some(&expected))
    {
        return Ok(human(state, "提交前发布账号无法确认或已变化"));
    }
    let title = required_field(observation, "xhs.title")?
        .value
        .unwrap_or_default();
    let body = required_field(observation, "xhs.body")?
        .value
        .unwrap_or_default();
    if normalize(&title) != normalize(&text(state, "title"))
        || normalize(&body) != normalize(&text(state, "filled_body"))
    {
        return Ok(human(state, "提交前标题或正文与填写结果不符"));
    }
    if count(observation, "xhs.preview")
        != state
            .data
            .get("assets")
            .and_then(Value::as_array)
            .map_or(0, Vec::len)
    {
        return Ok(human(state, "提交前图片数量不符"));
    }
    if unique(observation, "xhs.title_hint", true)?.is_some()
        || unique(observation, "xhs.content_hint", true)?.is_some()
    {
        return Ok(human(state, "页面显示标题或正文长度错误"));
    }
    if unique(observation, "xhs.publish", true)?.is_none() {
        if unique(observation, "xhs.publish", false)?.is_some() && number(state, "attempts") < 8 {
            state.data["attempts"] = json!(number(state, "attempts") + 1);
            return Ok(act(
                state,
                "review",
                Action::new(ActionKind::Scroll {
                    target: None,
                    delta_y: 400.0,
                }),
            ));
        }
        return Ok(human(state, "没有唯一可用的发布按钮"));
    }
    Ok(act(
        state,
        "confirm",
        Action::committing(ActionKind::Click {
            target: "xhs.publish".into(),
        }),
    ))
}

fn topic_candidate(
    observation: &Observation,
    tag: &str,
) -> Result<Option<ElementSnapshot>, AdapterError> {
    let mut candidates = safe_nodes(observation, "xhs.topic_candidate", true)
        .into_iter()
        .filter(|node| {
            node.text
                .as_deref()
                .unwrap_or_default()
                .trim()
                .trim_start_matches('#')
                .eq_ignore_ascii_case(tag)
        });
    let first = candidates.next();
    if candidates.next().is_some() {
        return Err(AdapterError::new("同名话题候选不唯一"));
    }
    Ok(first)
}

fn current_tag(state: &AdapterState) -> String {
    tags(state)
        .get(number(state, "tag_index") as usize)
        .cloned()
        .unwrap_or_default()
        .trim()
        .trim_start_matches('#')
        .trim()
        .to_owned()
}

fn tags(state: &AdapterState) -> Vec<String> {
    state
        .data
        .get("tags")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default()
        .into_iter()
        .filter_map(|value| value.as_str().map(str::to_owned))
        .collect()
}

fn upload_ready(observation: &Observation) -> bool {
    !safe_nodes(observation, "xhs.file", false).is_empty()
}

fn on_editor(observation: &Observation) -> bool {
    observation
        .url
        .starts_with("https://creator.xiaohongshu.com/publish/publish")
}

fn account(observation: &Observation) -> Option<Account> {
    let biz: Value = serde_json::from_str(observation.storage.get("USER_INFO_FOR_BIZ")?).ok()?;
    let user_id = biz.get("userId")?.as_str()?.to_owned();
    let red_id = biz.get("redId")?.as_str()?.to_owned();
    if user_id.is_empty() || red_id.is_empty() {
        return None;
    }
    for other in ["USER_INFO", "snsWebPublishCurrentUser"] {
        let raw = observation
            .storage
            .get(other)
            .map(String::as_str)
            .unwrap_or_default();
        if raw.is_empty() {
            continue;
        }
        let other_id = if other == "USER_INFO" {
            serde_json::from_str::<Value>(raw)
                .ok()?
                .get("user")?
                .get("value")?
                .get("userId")?
                .as_str()?
                .to_owned()
        } else {
            raw.to_owned()
        };
        if other_id != user_id {
            return None;
        }
    }
    Some(Account { user_id, red_id })
}

fn expected_account(state: &AdapterState) -> Option<Account> {
    state
        .data
        .get("account")
        .and_then(|value| serde_json::from_value(value.clone()).ok())
}

fn guard_present(observation: &Observation) -> bool {
    let known_guide = safe_nodes(observation, "xhs.guide", true)
        .into_iter()
        .any(|guide| {
            let text = guide.text.unwrap_or_default();
            text.contains("图片可以编辑啦") && text.contains("我知道了")
        });
    observation.url.contains("login")
        || observation
            .page_state
            .get("challenge")
            .and_then(Value::as_bool)
            .unwrap_or(false)
        || observation
            .page_state
            .get("error")
            .and_then(Value::as_str)
            .is_some_and(|text| !text.is_empty())
        || (observation
            .page_state
            .get("dialog_text")
            .and_then(Value::as_str)
            .is_some_and(|text| !text.is_empty())
            && !known_guide)
        || !safe_nodes(observation, "xhs.guard", true).is_empty()
}

fn accepts_image(accept: Option<&String>) -> bool {
    accept
        .map(|value| {
            value.split(',').any(|part| {
                let part = part.trim().to_lowercase();
                part.starts_with("image/")
                    || matches!(part.as_str(), ".jpg" | ".jpeg" | ".png" | ".webp" | ".heic")
            })
        })
        .unwrap_or(false)
}

fn upload_target(observation: &Observation, file: &ElementSnapshot) -> Option<String> {
    if file.visible {
        let position = observation.elements.iter().position(|node| node == file)?;
        return Some(format!("xhs.file#{position}"));
    }
    let surfaces = safe_nodes(observation, "xhs.upload_surface", true);
    if let Some(id) = file.attributes.get("id") {
        let labels = surfaces
            .iter()
            .filter(|surface| surface.attributes.get("for") == Some(id))
            .cloned()
            .collect::<Vec<_>>();
        if labels.len() == 1 {
            let position = observation
                .elements
                .iter()
                .position(|node| node == &labels[0])?;
            return Some(format!("xhs.upload_surface#{position}"));
        }
    }
    let upload_surfaces = surfaces
        .iter()
        .filter(|surface| {
            surface
                .text
                .as_deref()
                .unwrap_or_default()
                .contains("上传图片")
        })
        .cloned()
        .collect::<Vec<_>>();
    let candidates = if upload_surfaces.is_empty() {
        &surfaces
    } else {
        &upload_surfaces
    };
    let selected = candidates.iter().min_by(|left, right| {
        let left_area = left.bounds.width * left.bounds.height;
        let right_area = right.bounds.width * right.bounds.height;
        left_area.total_cmp(&right_area)
    })?;
    let position = observation
        .elements
        .iter()
        .position(|node| node == selected)?;
    Some(format!("xhs.upload_surface#{position}"))
}

fn required_field(observation: &Observation, key: &str) -> Result<ElementSnapshot, AdapterError> {
    field(observation, key)?
        .ok_or_else(|| AdapterError::new(format!("Required field is unavailable: {key}")))
}

fn field(observation: &Observation, key: &str) -> Result<Option<ElementSnapshot>, AdapterError> {
    unique(observation, key, true)
}

fn unique(
    observation: &Observation,
    key: &str,
    visible: bool,
) -> Result<Option<ElementSnapshot>, AdapterError> {
    let nodes = safe_nodes(observation, key, visible);
    if nodes.len() > 1 {
        return Err(AdapterError::new(format!("Target is not unique: {key}")));
    }
    Ok(nodes.into_iter().next())
}

fn safe_nodes(observation: &Observation, key: &str, visible: bool) -> Vec<ElementSnapshot> {
    observation
        .elements
        .iter()
        .filter(|node| node.key == key && node.safe && node.enabled && (!visible || node.visible))
        .cloned()
        .collect()
}

fn count(observation: &Observation, key: &str) -> usize {
    safe_nodes(observation, key, true).len()
}

fn wait_or(state: &mut AdapterState, step: &str, duration_ms: u64, max_attempts: u64) -> Decision {
    let attempts = number(state, "attempts");
    if attempts >= max_attempts {
        return human(state, "等待页面状态超时，需要人工核对");
    }
    state.data["attempts"] = json!(attempts + 1);
    act(state, step, Action::new(ActionKind::Wait { duration_ms }))
}

fn act(state: &AdapterState, step: &str, action: Action) -> Decision {
    let mut state = state.clone();
    let changed = state.step != step;
    state.step = step.into();
    if changed {
        state.data["attempts"] = json!(0);
    }
    Decision::Act {
        next_state: state,
        action,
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

fn number(state: &AdapterState, key: &str) -> u64 {
    state.data.get(key).and_then(Value::as_u64).unwrap_or(0)
}

fn normalize(value: &str) -> String {
    value
        .replace("\r\n", "\n")
        .replace(' ', " ")
        .trim()
        .to_owned()
}

fn issue(code: &str, message: impl Into<String>, field: &str) -> ValidationIssue {
    ValidationIssue {
        code: code.into(),
        message: message.into(),
        field: Some(field.into()),
    }
}
