use moko_adapter_fixture::LocalFixtureAdapter;
use moko_adapter_twitter::TwitterAdapter;
use moko_adapter_xiaohongshu::XiaohongshuAdapter;
use moko_ai::{AiService, ClaudeClient, KeychainCredentials, SourceAssistance};
use moko_desktop_core::{
    default_socket_path, BrowserDiagnostics, BrowserExecutor, BrowserSetup, NativeBridge,
};
use moko_input::{InputController, MacInputController};
use moko_library::{Asset, Library, SourceDocument};
use moko_protocol::{
    AdapterState, Observation, PlatformDraft, PlatformId, TaskId, TaskResult, TaskStatus,
    ValidationIssue,
};
use moko_runtime::{EffectExecutor, SerialRunner};
use serde::Serialize;
use serde_json::json;
use std::collections::HashMap;
use std::path::Path;
use std::sync::{Arc, Mutex};
use tauri::State;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

struct AppState {
    bridge: Arc<NativeBridge>,
    executor: Arc<BrowserExecutor>,
    runner: SerialRunner,
    library: Arc<Library>,
    active_runs: Mutex<HashMap<Uuid, CancellationToken>>,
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
            active_runs: Mutex::new(HashMap::new()),
        })
    }

    fn register_run(&self) -> (Uuid, CancellationToken) {
        let id = Uuid::new_v4();
        let token = CancellationToken::new();
        if let Ok(mut runs) = self.active_runs.lock() {
            runs.insert(id, token.clone());
        }
        (id, token)
    }
}

struct RunGuard<'a> {
    runs: &'a Mutex<HashMap<Uuid, CancellationToken>>,
    id: Uuid,
}

impl Drop for RunGuard<'_> {
    fn drop(&mut self) {
        if let Ok(mut runs) = self.runs.lock() {
            runs.remove(&self.id);
        }
    }
}

#[tauri::command]
fn extension_connected(state: State<'_, AppState>) -> bool {
    state.bridge.is_connected()
}

#[tauri::command]
fn browser_diagnostics() -> Result<BrowserDiagnostics, String> {
    Ok(BrowserSetup::discover()
        .map_err(|error| error.to_string())?
        .diagnostics())
}

#[tauri::command]
fn cancel_active_runs(state: State<'_, AppState>) -> usize {
    let count = state
        .active_runs
        .lock()
        .map(|runs| {
            for token in runs.values() {
                token.cancel();
            }
            runs.len()
        })
        .unwrap_or(0);
    count
}

#[tauri::command]
fn setup_browser() -> Result<String, String> {
    let setup = BrowserSetup::discover().map_err(|error| error.to_string())?;
    setup
        .install_native_host()
        .map_err(|error| error.to_string())?;
    setup
        .restart_chrome_with_default_profile()
        .map_err(|error| error.to_string())?;
    Ok("Native Host registered and Chrome restarted with your existing profile".into())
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
fn export_diagnostics(limit: u32, state: State<'_, AppState>) -> Result<String, String> {
    state
        .library
        .export_diagnostics(limit)
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn save_anthropic_key(api_key: String) -> Result<(), String> {
    KeychainCredentials::save(&api_key).map_err(|error| error.to_string())
}

#[tauri::command]
fn anthropic_key_configured() -> Result<bool, String> {
    KeychainCredentials::api_key()
        .map(|key| key.is_some())
        .map_err(|error| error.to_string())
}

#[tauri::command]
fn clear_anthropic_key() -> Result<(), String> {
    KeychainCredentials::clear().map_err(|error| error.to_string())
}

#[tauri::command]
async fn ai_assist_source(
    title: String,
    markdown: String,
    instruction: String,
    operation: String,
) -> Result<String, String> {
    let key = KeychainCredentials::api_key()
        .map_err(|error| error.to_string())?
        .ok_or("Configure an Anthropic API key first")?;
    let service = AiService::new(ClaudeClient::new(key).map_err(|error| error.to_string())?);
    let operation = if operation == "continue" {
        SourceAssistance::Continue
    } else {
        SourceAssistance::Rewrite
    };
    service
        .assist_source(&title, &markdown, &instruction, operation)
        .await
        .map_err(|error| error.to_string())
}

#[tauri::command]
async fn ai_transform_platform(
    draft: PlatformDraft,
    instruction: String,
) -> Result<PlatformDraft, String> {
    let key = KeychainCredentials::api_key()
        .map_err(|error| error.to_string())?
        .ok_or("Configure an Anthropic API key first")?;
    let service = AiService::new(ClaudeClient::new(key).map_err(|error| error.to_string())?);
    let transformed = service
        .transform_platform(&draft, &instruction)
        .await
        .map_err(|error| error.to_string())?;
    let mut reviewed = draft;
    reviewed.title = Some(transformed.title);
    reviewed.body = transformed.body;
    reviewed.tags = transformed.tags;
    Ok(reviewed)
}

#[derive(Serialize)]
struct PlatformValidation {
    platform_id: String,
    issues: Vec<ValidationIssue>,
}

#[tauri::command]
fn validate_drafts(
    drafts: Vec<PlatformDraft>,
    state: State<'_, AppState>,
) -> Vec<PlatformValidation> {
    drafts
        .into_iter()
        .map(|draft| {
            let platform_id = draft.platform_id.0.clone();
            let resolved = state.library.resolve_asset_paths(&draft);
            let issues = match resolved {
                Ok(resolved) => match platform_id.as_str() {
                    "xiaohongshu" => moko_runtime::PlatformAdapter::validate(
                        &XiaohongshuAdapter::new(),
                        &resolved,
                    ),
                    "twitter" => {
                        moko_runtime::PlatformAdapter::validate(&TwitterAdapter::new(), &resolved)
                    }
                    _ => vec![ValidationIssue {
                        code: "unsupported_platform".into(),
                        message: format!("Unsupported platform: {platform_id}"),
                        field: None,
                    }],
                },
                Err(error) => vec![ValidationIssue {
                    code: "asset_resolution_failed".into(),
                    message: error.to_string(),
                    field: Some("asset_ids".into()),
                }],
            };
            PlatformValidation {
                platform_id,
                issues,
            }
        })
        .collect()
}

#[tauri::command]
async fn publish_drafts(
    drafts: Vec<PlatformDraft>,
    state: State<'_, AppState>,
) -> Result<Vec<TaskResult>, String> {
    if drafts.is_empty() {
        return Err("Select at least one platform".into());
    }
    let (run_id, cancellation) = state.register_run();
    let _run_guard = RunGuard {
        runs: &state.active_runs,
        id: run_id,
    };
    let mut results = Vec::new();
    for draft in drafts {
        let prepared = state
            .library
            .update_platform_draft(&draft)
            .map_err(|error| error.to_string())
            .and_then(|_| {
                state
                    .library
                    .resolve_asset_paths(&draft)
                    .map_err(|error| error.to_string())
            });
        let result = match prepared {
            Ok(resolved) => match resolved.platform_id.0.as_str() {
                "xiaohongshu" => {
                    state
                        .runner
                        .run(
                            &XiaohongshuAdapter::new(),
                            state.executor.as_ref(),
                            resolved,
                            cancellation.clone(),
                        )
                        .await
                }
                "twitter" => {
                    state
                        .runner
                        .run(
                            &TwitterAdapter::new(),
                            state.executor.as_ref(),
                            resolved,
                            cancellation.clone(),
                        )
                        .await
                }
                platform => failed_task(
                    PlatformId::from(platform),
                    format!("Unsupported platform: {platform}"),
                ),
            },
            Err(error) => failed_task(draft.platform_id, error),
        };
        if let Err(error) = state.library.record_task_result(&result) {
            let mut failure = failed_task(
                result.platform_id.clone(),
                format!("发布记录失败，请先在创作者中心核对实际结果：{error}"),
            );
            failure.state = AdapterState::new("record");
            failure.validation_issues[0].code = "publish_record_failed".into();
            results.push(failure);
        }
        results.push(result);
    }
    Ok(results)
}

fn failed_task(platform_id: PlatformId, message: String) -> TaskResult {
    TaskResult {
        task_id: TaskId::new(),
        platform_id,
        status: TaskStatus::Failed,
        state: AdapterState::new("validation"),
        validation_issues: vec![ValidationIssue {
            code: "preparation_failed".into(),
            message: message.clone(),
            field: None,
        }],
        message: Some(message),
        events: Vec::new(),
    }
}

#[tauri::command]
async fn run_fixture(
    title: String,
    body: String,
    asset_path: String,
    state: State<'_, AppState>,
) -> Result<TaskResult, String> {
    let (run_id, cancellation) = state.register_run();
    let _run_guard = RunGuard {
        runs: &state.active_runs,
        id: run_id,
    };
    let draft = PlatformDraft {
        id: Uuid::new_v4().to_string(),
        platform_id: PlatformId::from("local-fixture"),
        source_revision: 1,
        revision: 1,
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
            cancellation.clone(),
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
            browser_diagnostics,
            setup_browser,
            cancel_active_runs,
            observe_page,
            list_documents,
            create_document,
            update_document,
            derive_platform_draft,
            regenerate_platform_draft,
            update_platform_draft,
            import_asset,
            list_task_results,
            export_diagnostics,
            save_anthropic_key,
            anthropic_key_configured,
            clear_anthropic_key,
            ai_assist_source,
            ai_transform_platform,
            validate_drafts,
            publish_drafts,
            run_fixture
        ])
        .run(tauri::generate_context!())
        .expect("error while running Moko");
}
