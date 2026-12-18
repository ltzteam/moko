use moko_desktop_core::{default_socket_path, BrowserExecutor, LocalFixtureAdapter, NativeBridge};
use moko_input::{InputController, MacInputController};
use moko_library::{Asset, Library, SourceDocument};
use moko_protocol::{Observation, PlatformDraft, PlatformId, TaskResult};
use moko_runtime::{EffectExecutor, SerialRunner};
use serde_json::json;
use std::path::Path;
use std::sync::Arc;
use tauri::State;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

struct AppState {
    bridge: Arc<NativeBridge>,
    executor: Arc<BrowserExecutor>,
    runner: SerialRunner,
    library: Arc<Library>,
}

impl AppState {
    fn new() -> Result<Self, String> {
        let bridge =
            NativeBridge::listen(&default_socket_path()).map_err(|error| error.to_string())?;
        let input: Arc<dyn InputController> =
            Arc::new(MacInputController::new().map_err(|error| error.to_string())?);
        let executor = Arc::new(BrowserExecutor::new(bridge.clone(), input));
        let data_dir = dirs::home_dir()
            .ok_or("Home directory is unavailable")?
            .join("Library/Application Support/com.moko.app/data");
        let library = Arc::new(Library::open(&data_dir).map_err(|error| error.to_string())?);
        Ok(Self {
            bridge,
            executor,
            runner: SerialRunner::default(),
            library,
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
fn list_documents(state: State<'_, AppState>) -> Result<Vec<SourceDocument>, String> {
    state
        .library
        .list_documents()
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn create_document(
    title: String,
    markdown: String,
    state: State<'_, AppState>,
) -> Result<SourceDocument, String> {
    state
        .library
        .create_document(&title, &markdown)
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn update_document(
    id: String,
    title: String,
    markdown: String,
    state: State<'_, AppState>,
) -> Result<SourceDocument, String> {
    state
        .library
        .update_document(&id, &title, &markdown)
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn derive_platform_draft(
    document_id: String,
    platform_id: String,
    state: State<'_, AppState>,
) -> Result<PlatformDraft, String> {
    state
        .library
        .derive_platform_draft(&document_id, PlatformId(platform_id))
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn regenerate_platform_draft(
    document_id: String,
    platform_id: String,
    state: State<'_, AppState>,
) -> Result<PlatformDraft, String> {
    state
        .library
        .regenerate_platform_draft(&document_id, PlatformId(platform_id))
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn update_platform_draft(draft: PlatformDraft, state: State<'_, AppState>) -> Result<(), String> {
    state
        .library
        .update_platform_draft(&draft)
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn import_asset(
    draft_id: String,
    source_path: String,
    state: State<'_, AppState>,
) -> Result<Asset, String> {
    state
        .library
        .import_asset(&draft_id, Path::new(&source_path))
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn list_task_results(limit: u32, state: State<'_, AppState>) -> Result<Vec<TaskResult>, String> {
    state
        .library
        .list_task_results(limit)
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
    let result = state
        .runner
        .run(
            &adapter,
            state.executor.as_ref(),
            draft,
            CancellationToken::new(),
        )
        .await;
    state
        .library
        .record_task_result(&result)
        .map_err(|error| error.to_string())?;
    Ok(result)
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
            list_documents,
            create_document,
            update_document,
            derive_platform_draft,
            regenerate_platform_draft,
            update_platform_draft,
            import_asset,
            list_task_results,
            run_fixture
        ])
        .run(tauri::generate_context!())
        .expect("error while running Moko");
}
