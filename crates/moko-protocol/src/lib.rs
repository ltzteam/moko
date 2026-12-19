use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;
use std::path::PathBuf;
use uuid::Uuid;

/// Stable identifier assigned by an adapter. Adding a platform does not require a core enum change.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(transparent)]
pub struct PlatformId(pub String);

impl From<&str> for PlatformId {
    fn from(value: &str) -> Self {
        Self(value.to_owned())
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(transparent)]
pub struct TaskId(pub Uuid);

impl TaskId {
    pub fn new() -> Self {
        Self(Uuid::new_v4())
    }
}

impl Default for TaskId {
    fn default() -> Self {
        Self::new()
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PlatformDescriptor {
    pub id: PlatformId,
    pub display_name: String,
    pub adapter_version: String,
    pub protocol_version: u32,
    pub capabilities: Vec<String>,
}

fn default_draft_revision() -> u64 {
    1
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PlatformDraft {
    pub id: String,
    pub platform_id: PlatformId,
    pub source_revision: u64,
    #[serde(default = "default_draft_revision")]
    pub revision: u64,
    pub title: Option<String>,
    pub body: String,
    /// Ordered identifiers from the local asset library, never remote URLs.
    pub asset_ids: Vec<String>,
    pub tags: Vec<String>,
    /// Platform-owned settings. The runtime treats this as opaque data.
    #[serde(default)]
    pub config: Value,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ValidationIssue {
    pub code: String,
    pub message: String,
    pub field: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Rect {
    /// CSS-pixel coordinates relative to the viewport, not screen coordinates.
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ReadRule {
    #[default]
    Auto,
    Value,
    Text,
    Paragraphs,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct ObservationQuery {
    #[serde(default)]
    pub tab_id: Option<u64>,
    #[serde(default)]
    pub selectors: Vec<SelectorQuery>,
    /// Explicitly allowed localStorage keys. Cookies are never read.
    #[serde(default)]
    pub storage_keys: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SelectorQuery {
    pub key: String,
    pub selector: String,
    #[serde(default)]
    pub attributes: Vec<String>,
    #[serde(default)]
    pub exclude: Option<String>,
    #[serde(default)]
    pub read: ReadRule,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ElementSnapshot {
    /// Adapter-local semantic key used by an action to resolve this element.
    pub key: String,
    pub role: Option<String>,
    pub text: Option<String>,
    pub bounds: Rect,
    pub visible: bool,
    pub enabled: bool,
    #[serde(default)]
    pub value: Option<String>,
    #[serde(default)]
    pub attributes: BTreeMap<String, String>,
    #[serde(default)]
    pub focused: bool,
    #[serde(default)]
    pub caret_at_end: bool,
    #[serde(default)]
    pub multiple: Option<bool>,
    #[serde(default = "default_safe")]
    pub safe: bool,
}

fn default_safe() -> bool {
    true
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Viewport {
    pub width: f64,
    pub height: f64,
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct BrowserWindowMetrics {
    pub screen_x: f64,
    pub screen_y: f64,
    pub outer_width: f64,
    pub outer_height: f64,
    pub inner_width: f64,
    pub inner_height: f64,
    pub device_pixel_ratio: f64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Observation {
    pub url: String,
    pub title: String,
    pub captured_at: DateTime<Utc>,
    pub elements: Vec<ElementSnapshot>,
    /// Adapter-specific read-only facts such as upload progress or dialog text.
    #[serde(default)]
    pub page_state: BTreeMap<String, Value>,
    #[serde(default)]
    pub viewport: Option<Viewport>,
    #[serde(default)]
    pub window: Option<BrowserWindowMetrics>,
    #[serde(default)]
    pub query: ObservationQuery,
    #[serde(default)]
    pub tab_id: Option<u64>,
    #[serde(default)]
    pub storage: BTreeMap<String, String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AdapterState {
    pub step: String,
    /// Opaque adapter data used to resume or diagnose a task.
    #[serde(default)]
    pub data: Value,
}

impl AdapterState {
    pub fn new(step: impl Into<String>) -> Self {
        Self {
            step: step.into(),
            data: Value::Object(Default::default()),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum ActionKind {
    Navigate {
        url: String,
    },
    Click {
        target: String,
    },
    TypeText {
        target: String,
        text: String,
    },
    PasteText {
        target: String,
        text: String,
    },
    InsertText {
        text: String,
    },
    KeyPress {
        key: String,
    },
    Hover {
        target: String,
        duration_ms: u64,
    },
    Scroll {
        target: Option<String>,
        delta_y: f64,
    },
    UploadFiles {
        target: String,
        paths: Vec<PathBuf>,
    },
    Wait {
        duration_ms: u64,
    },
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Action {
    #[serde(flatten)]
    pub kind: ActionKind,
    /// A committing action may create public content. It must never be blindly retried.
    #[serde(default)]
    pub committing: bool,
    pub timeout_ms: Option<u64>,
}

impl Action {
    pub fn new(kind: ActionKind) -> Self {
        Self {
            kind,
            committing: false,
            timeout_ms: None,
        }
    }

    pub fn committing(kind: ActionKind) -> Self {
        Self {
            kind,
            committing: true,
            timeout_ms: None,
        }
    }

    pub fn with_timeout(mut self, timeout_ms: u64) -> Self {
        self.timeout_ms = Some(timeout_ms);
        self
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "decision", rename_all = "snake_case")]
pub enum Decision {
    Act {
        next_state: AdapterState,
        action: Action,
    },
    NeedsHuman {
        state: AdapterState,
        reason: String,
    },
    Succeeded {
        state: AdapterState,
        summary: String,
    },
    Failed {
        state: AdapterState,
        error: String,
    },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TaskStatus {
    Running,
    NeedsHuman,
    Succeeded,
    Failed,
    Cancelled,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum AuditEventKind {
    Observation,
    ActionStarted,
    ActionSucceeded,
    ActionFailed,
    Cancelled,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AuditEvent {
    pub sequence: u64,
    pub timestamp: DateTime<Utc>,
    pub kind: AuditEventKind,
    /// Structured evidence. Persistence may move large observations to local files.
    pub detail: Value,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TaskResult {
    pub task_id: TaskId,
    pub platform_id: PlatformId,
    pub status: TaskStatus,
    pub state: AdapterState,
    pub message: Option<String>,
    pub validation_issues: Vec<ValidationIssue>,
    pub events: Vec<AuditEvent>,
}
