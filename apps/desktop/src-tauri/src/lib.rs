use moko_desktop_core::{default_socket_path, BrowserExecutor, LocalFixtureAdapter, NativeBridge};
use moko_input::{InputController, MacInputController};
use moko_protocol::{Observation, PlatformDraft, PlatformId, TaskResult};
use moko_runtime::{EffectExecutor, SerialRunner};
use serde_json::json;
use std::sync::Arc;
use tauri::State;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

struct AppState {
    bridge: Arc<NativeBridge>,
    executor: Arc<BrowserExecutor>,
    runner: SerialRunner,
}

impl AppState {
    fn new() -> Result<Self, String> {
        let bridge =
            NativeBridge::listen(&default_socket_path()).map_err(|error| error.to_string())?;
        let input: Arc<dyn InputController> =
            Arc::new(MacInputController::new().map_err(|error| error.to_string())?);
        let executor = Arc::new(BrowserExecutor::new(bridge.clone(), input));
        Ok(Self {
            bridge,
            executor,
            runner: SerialRunner::default(),
        })
    }
}

#[tauri::command]
fn extension_connected(state: State<'_, AppState>) -> bool {
    state.bridge.is_connected()
}

#[tauri::command]
async fn observe_page(state: State<'_, AppState>) -> Result<Observation, String> {
    state
        .executor
        .observe()
        .await
        .map_err(|error| error.to_string())
}

#[tauri::command]
async fn run_fixture(
    title: String,
    body: String,
    asset_path: String,
    state: State<'_, AppState>,
) -> Result<TaskResult, String> {
    let draft = PlatformDraft {
        id: Uuid::new_v4().to_string(),
        platform_id: PlatformId::from("local-fixture"),
        source_revision: 1,
        title: Some(title),
        body,
        asset_ids: vec![asset_path],
        tags: Vec::new(),
        config: json!({}),
    };
    let adapter = LocalFixtureAdapter::new();
    Ok(state
        .runner
        .run(
            &adapter,
            state.executor.as_ref(),
            draft,
            CancellationToken::new(),
        )
        .await)
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    let state =
        AppState::new().unwrap_or_else(|error| panic!("Failed to initialize Moko: {error}"));
    tauri::Builder::default()
        .manage(state)
        .invoke_handler(tauri::generate_handler![
            extension_connected,
            observe_page,
            run_fixture
        ])
        .run(tauri::generate_context!())
        .expect("error while running Moko");
}
