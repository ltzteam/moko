use moko_library::Library;
use moko_protocol::{AdapterState, PlatformId, TaskId, TaskResult, TaskStatus};

#[test]
fn documents_and_task_history_survive_reopening() {
    let directory = std::env::temp_dir().join(format!("moko-db-{}", uuid::Uuid::new_v4()));
    let library = Library::open(&directory).expect("open library");
    let source = library
        .create_document("Persistent", "Markdown")
        .expect("document");
    let result = TaskResult {
        task_id: TaskId::new(),
        platform_id: PlatformId::from("twitter"),
        status: TaskStatus::Succeeded,
        state: AdapterState::new("done"),
        message: Some("Flow completed".into()),
        validation_issues: Vec::new(),
        events: Vec::new(),
    };
    library.record_task_result(&result).expect("record task");
    drop(library);

    let reopened = Library::open(&directory).expect("reopen library");
    assert_eq!(
        reopened
            .get_document(&source.id)
            .expect("document")
            .markdown,
        "Markdown"
    );
    let history = reopened.list_task_results(10).expect("history");
    assert_eq!(history.len(), 1);
    assert_eq!(history[0].task_id, result.task_id);
    let attempts = reopened.list_attempts().expect("attempts");
    assert_eq!(attempts.len(), 1);
    assert!(attempts[0].evidence_path.is_file());
    let diagnostics = reopened.export_diagnostics(10).expect("diagnostics");
    assert!(diagnostics.contains("succeeded"));
    assert!(!diagnostics.contains("Flow completed"));
    let _ = std::fs::remove_dir_all(directory);
}
