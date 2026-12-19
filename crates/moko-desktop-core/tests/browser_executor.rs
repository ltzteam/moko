use async_trait::async_trait;
use chrono::Utc;
use moko_desktop_core::{BrowserExecutor, ObservationTransport, TransportError};
use moko_input::{InputController, InputError, ScreenPoint};
use moko_protocol::{
    Action, ActionKind, BrowserWindowMetrics, ElementSnapshot, Observation, Rect, Viewport,
};
use moko_runtime::EffectExecutor;
use serde_json::Value;
use std::collections::BTreeMap;
use std::path::Path;
use std::sync::{Arc, Mutex};

struct FakeTransport {
    observation: Observation,
}

#[async_trait]
impl ObservationTransport for FakeTransport {
    async fn observe(&self) -> Result<Observation, TransportError> {
        Ok(self.observation.clone())
    }
}

#[derive(Debug, Clone, PartialEq)]
enum InputEvent {
    Activate,
    OpenUrl(String),
    ClickCurrent,
    Click(ScreenPoint),
    SelectAll,
    Paste(String),
    RestoreClipboard,
}

struct RecordingInput {
    events: Mutex<Vec<InputEvent>>,
    paste_pending: Mutex<bool>,
}

impl RecordingInput {
    fn new() -> Self {
        Self {
            events: Mutex::new(Vec::new()),
            paste_pending: Mutex::new(false),
        }
    }
}

impl InputController for RecordingInput {
    fn activate_chrome(&self) -> Result<(), InputError> {
        self.events.lock().unwrap().push(InputEvent::Activate);
        Ok(())
    }
    fn ensure_chrome_frontmost(&self) -> Result<(), InputError> {
        Ok(())
    }
    fn open_url(&self, url: &str) -> Result<(), InputError> {
        self.events
            .lock()
            .unwrap()
            .push(InputEvent::OpenUrl(url.into()));
        Ok(())
    }
    fn click(&self, point: ScreenPoint) -> Result<(), InputError> {
        self.events.lock().unwrap().push(InputEvent::Click(point));
        Ok(())
    }
    fn click_current(&self) -> Result<(), InputError> {
        self.events.lock().unwrap().push(InputEvent::ClickCurrent);
        Ok(())
    }
    fn type_text(&self, _text: &str) -> Result<(), InputError> {
        Ok(())
    }
    fn select_all(&self) -> Result<(), InputError> {
        self.events.lock().unwrap().push(InputEvent::SelectAll);
        Ok(())
    }
    fn paste_text(&self, text: &str) -> Result<(), InputError> {
        self.events
            .lock()
            .unwrap()
            .push(InputEvent::Paste(text.to_owned()));
        *self.paste_pending.lock().unwrap() = true;
        Ok(())
    }
    fn restore_clipboard_after_paste(&self) -> Result<(), InputError> {
        if std::mem::replace(&mut *self.paste_pending.lock().unwrap(), false) {
            self.events
                .lock()
                .unwrap()
                .push(InputEvent::RestoreClipboard);
        }
        Ok(())
    }
    fn scroll(&self, _delta_y: i32) -> Result<(), InputError> {
        Ok(())
    }
    fn select_files(&self, _paths: &[&Path]) -> Result<(), InputError> {
        Ok(())
    }
    fn move_to(&self, _point: ScreenPoint) -> Result<(), InputError> {
        Ok(())
    }
}

fn observation() -> Observation {
    Observation {
        url: "http://localhost:8000/fixtures/local-editor.html".into(),
        title: "Fixture".into(),
        captured_at: Utc::now(),
        elements: vec![ElementSnapshot {
            key: "body".into(),
            role: Some("textbox".into()),
            text: None,
            bounds: Rect {
                x: 40.0,
                y: 30.0,
                width: 20.0,
                height: 40.0,
            },
            visible: true,
            enabled: true,
            value: None,
            attributes: Default::default(),
            focused: false,
            caret_at_end: false,
            multiple: None,
            safe: true,
        }],
        page_state: BTreeMap::from([("published".into(), Value::Bool(false))]),
        viewport: Some(Viewport {
            width: 800.0,
            height: 600.0,
        }),
        window: Some(BrowserWindowMetrics {
            screen_x: 100.0,
            screen_y: 200.0,
            outer_width: 1000.0,
            outer_height: 800.0,
            inner_width: 800.0,
            inner_height: 600.0,
            device_pixel_ratio: 2.0,
        }),
        query: Default::default(),
        tab_id: None,
        storage: Default::default(),
    }
}

#[tokio::test]
async fn paste_uses_a_fresh_semantic_target_and_restores_after_observation() {
    let input = Arc::new(RecordingInput::new());
    let executor = BrowserExecutor::new(
        Arc::new(FakeTransport {
            observation: observation(),
        }),
        input.clone(),
    );
    let page = executor.observe().await.expect("observation");
    executor
        .execute(
            &Action::new(ActionKind::PasteText {
                target: "body".into(),
                text: "正文".into(),
            }),
            &page,
        )
        .await
        .expect("paste action");
    executor.after_action().await.expect("cleanup");

    assert_eq!(
        input.events.lock().unwrap().as_slice(),
        &[
            InputEvent::Click(ScreenPoint { x: 250.0, y: 450.0 }),
            InputEvent::SelectAll,
            InputEvent::Paste("正文".into()),
            InputEvent::RestoreClipboard,
        ]
    );
}

#[tokio::test]
async fn starting_a_task_activates_chrome_before_os_input() {
    let input = Arc::new(RecordingInput::new());
    let executor = BrowserExecutor::new(
        Arc::new(FakeTransport {
            observation: observation(),
        }),
        input.clone(),
    );
    executor.before_task(None).await.expect("activate Chrome");
    assert_eq!(
        input.events.lock().unwrap().as_slice(),
        &[InputEvent::Activate]
    );
}

#[tokio::test]
async fn critical_click_rechecks_target_and_clicks_at_current_pointer() {
    let input = Arc::new(RecordingInput::new());
    let executor = BrowserExecutor::new(
        Arc::new(FakeTransport {
            observation: observation(),
        }),
        input.clone(),
    );
    let page = executor.observe().await.expect("observation");
    executor
        .execute(
            &Action::new(ActionKind::Click {
                target: "body".into(),
            }),
            &page,
        )
        .await
        .expect("verified click");
    assert_eq!(
        input.events.lock().unwrap().as_slice(),
        &[InputEvent::ClickCurrent]
    );
}

#[tokio::test]
async fn task_entry_opens_the_platform_before_observation() {
    let input = Arc::new(RecordingInput::new());
    let executor = BrowserExecutor::new(
        Arc::new(FakeTransport {
            observation: observation(),
        }),
        input.clone(),
    );
    executor
        .before_task(Some("https://creator.xiaohongshu.com/publish/publish"))
        .await
        .expect("open entry");
    assert_eq!(
        input.events.lock().unwrap().as_slice(),
        &[
            InputEvent::Activate,
            InputEvent::OpenUrl("https://creator.xiaohongshu.com/publish/publish".into()),
        ]
    );
}
