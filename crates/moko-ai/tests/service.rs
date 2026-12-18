use async_trait::async_trait;
use moko_ai::{AiError, AiService, SourceAssistance, TextModel};
use moko_protocol::{PlatformDraft, PlatformId};
use serde_json::json;
use std::sync::Mutex;

struct FakeModel {
    response: String,
    prompts: Mutex<Vec<String>>,
}

#[async_trait]
impl TextModel for FakeModel {
    async fn complete(&self, _system: &str, prompt: &str) -> Result<String, AiError> {
        self.prompts.lock().unwrap().push(prompt.to_owned());
        Ok(self.response.clone())
    }
}

#[tokio::test]
async fn source_assistance_returns_reviewable_text() {
    let model = FakeModel {
        response: "改写后的正文".into(),
        prompts: Mutex::new(Vec::new()),
    };
    let service = AiService::new(model);
    let result = service
        .assist_source("标题", "正文", "更有说服力", SourceAssistance::Rewrite)
        .await
        .expect("rewrite");
    assert_eq!(result, "改写后的正文");
}

#[tokio::test]
async fn platform_transform_requires_all_review_fields() {
    let model = FakeModel {
        response: "TITLE: 平台标题\nBODY:\n第一行\n第二行\nTAGS: 共创,AI".into(),
        prompts: Mutex::new(Vec::new()),
    };
    let service = AiService::new(model);
    let draft = PlatformDraft {
        id: "draft".into(),
        platform_id: PlatformId::from("twitter"),
        source_revision: 1,
        revision: 1,
        title: Some("标题".into()),
        body: "正文".into(),
        asset_ids: Vec::new(),
        tags: Vec::new(),
        config: json!({}),
    };
    let transformed = service
        .transform_platform(&draft, "保持简洁")
        .await
        .expect("transform");
    assert_eq!(transformed.title, "平台标题");
    assert_eq!(transformed.body, "第一行\n第二行");
    assert_eq!(transformed.tags, vec!["共创", "AI"]);
}
