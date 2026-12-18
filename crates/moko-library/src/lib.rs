use chrono::Utc;
use moko_protocol::{AuditEventKind, PlatformDraft, PlatformId, TaskResult, TaskStatus};
use rusqlite::{params, Connection, OptionalExtension};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use thiserror::Error;
use uuid::Uuid;

#[derive(Debug, Error)]
pub enum LibraryError {
    #[error("Database error: {0}")]
    Database(#[from] rusqlite::Error),
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),
    #[error("JSON error: {0}")]
    Json(#[from] serde_json::Error),
    #[error("Invalid input: {0}")]
    InvalidInput(String),
    #[error("Library lock is unavailable")]
    Lock,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SourceDocument {
    pub id: String,
    pub title: String,
    pub markdown: String,
    pub revision: u64,
    pub created_at: String,
    pub updated_at: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Asset {
    pub id: String,
    pub path: PathBuf,
    pub original_name: String,
    pub media_type: String,
    pub byte_length: u64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AttemptRecord {
    pub id: String,
    pub task_id: String,
    pub platform_id: String,
    pub evidence_path: PathBuf,
    pub created_at: String,
}

#[derive(Debug, Serialize)]
struct DiagnosticRecord {
    task_id: String,
    platform_id: String,
    status: TaskStatus,
    event_kinds: Vec<AuditEventKind>,
}

pub struct Library {
    connection: Mutex<Connection>,
    asset_root: PathBuf,
    evidence_root: PathBuf,
}

impl Library {
    pub fn open(data_dir: &Path) -> Result<Self, LibraryError> {
        std::fs::create_dir_all(data_dir)?;
        let connection = Connection::open(data_dir.join("moko.sqlite3"))?;
        Self::initialize(
            connection,
            data_dir.join("assets"),
            data_dir.join("evidence"),
        )
    }

    pub fn in_memory() -> Result<Self, LibraryError> {
        let asset_root = std::env::temp_dir().join(format!("moko-assets-{}", Uuid::new_v4()));
        Self::initialize(
            Connection::open_in_memory()?,
            asset_root.clone(),
            asset_root.join("evidence"),
        )
    }

    fn initialize(
        connection: Connection,
        asset_root: PathBuf,
        evidence_root: PathBuf,
    ) -> Result<Self, LibraryError> {
        connection.execute_batch(
            "
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS documents (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                markdown TEXT NOT NULL,
                revision INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS platform_drafts (
                id TEXT PRIMARY KEY,
                document_id TEXT NOT NULL REFERENCES documents(id),
                platform_id TEXT NOT NULL,
                source_revision INTEGER NOT NULL,
                revision INTEGER NOT NULL DEFAULT 1,
                title TEXT,
                body TEXT NOT NULL,
                tags_json TEXT NOT NULL,
                config_json TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(document_id, platform_id)
            );
            CREATE TABLE IF NOT EXISTS assets (
                id TEXT PRIMARY KEY,
                path TEXT NOT NULL,
                original_name TEXT NOT NULL,
                media_type TEXT NOT NULL,
                byte_length INTEGER NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS draft_assets (
                draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,
                asset_id TEXT NOT NULL REFERENCES assets(id),
                position INTEGER NOT NULL,
                PRIMARY KEY(draft_id, asset_id)
            );
            CREATE TABLE IF NOT EXISTS task_results (
                id TEXT PRIMARY KEY,
                platform_id TEXT NOT NULL,
                status TEXT NOT NULL,
                result_json TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS attempts (
                id TEXT PRIMARY KEY,
                task_id TEXT NOT NULL,
                platform_id TEXT NOT NULL,
                adapter_state_json TEXT NOT NULL,
                evidence_path TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            ",
        )?;
        let has_revision = connection
            .prepare("PRAGMA table_info(platform_drafts)")?
            .query_map([], |row| row.get::<_, String>(1))?
            .any(|name| matches!(name, Ok(name) if name == "revision"));
        if !has_revision {
            connection.execute(
                "ALTER TABLE platform_drafts ADD COLUMN revision INTEGER NOT NULL DEFAULT 1",
                [],
            )?;
        }
        Ok(Self {
            connection: Mutex::new(connection),
            asset_root,
            evidence_root,
        })
    }

    pub fn create_document(
        &self,
        title: &str,
        markdown: &str,
    ) -> Result<SourceDocument, LibraryError> {
        if title.trim().is_empty() {
            return Err(LibraryError::InvalidInput(
                "Document title is required".into(),
            ));
        }
        let now = Utc::now().to_rfc3339();
        let document = SourceDocument {
            id: Uuid::new_v4().to_string(),
            title: title.to_owned(),
            markdown: markdown.to_owned(),
            revision: 1,
            created_at: now.clone(),
            updated_at: now,
        };
        self.connection.lock().map_err(|_| LibraryError::Lock)?.execute(
            "INSERT INTO documents (id, title, markdown, revision, created_at, updated_at) VALUES (?1, ?2, ?3, 1, ?4, ?4)",
            params![document.id, document.title, document.markdown, document.created_at],
        )?;
        Ok(document)
    }

    pub fn update_document(
        &self,
        id: &str,
        title: &str,
        markdown: &str,
    ) -> Result<SourceDocument, LibraryError> {
        if title.trim().is_empty() {
            return Err(LibraryError::InvalidInput(
                "Document title is required".into(),
            ));
        }
        let now = Utc::now().to_rfc3339();
        let changed = self.connection.lock().map_err(|_| LibraryError::Lock)?.execute(
            "UPDATE documents SET title = ?2, markdown = ?3, revision = revision + 1, updated_at = ?4 WHERE id = ?1",
            params![id, title, markdown, now],
        )?;
        if changed != 1 {
            return Err(LibraryError::InvalidInput("Document not found".into()));
        }
        self.get_document(id)
    }

    pub fn get_document(&self, id: &str) -> Result<SourceDocument, LibraryError> {
        self.connection.lock().map_err(|_| LibraryError::Lock)?.query_row(
            "SELECT id, title, markdown, revision, created_at, updated_at FROM documents WHERE id = ?1",
            params![id],
            document_row,
        ).map_err(Into::into)
    }

    pub fn list_documents(&self) -> Result<Vec<SourceDocument>, LibraryError> {
        let connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
        let mut statement = connection.prepare(
            "SELECT id, title, markdown, revision, created_at, updated_at FROM documents ORDER BY updated_at DESC",
        )?;
        let documents = statement
            .query_map([], document_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(documents)
    }

    pub fn derive_platform_draft(
        &self,
        document_id: &str,
        platform_id: PlatformId,
    ) -> Result<PlatformDraft, LibraryError> {
        if let Some(existing) = self.find_platform_draft(document_id, &platform_id)? {
            return Ok(existing);
        }
        let source = self.get_document(document_id)?;
        let draft = PlatformDraft {
            id: Uuid::new_v4().to_string(),
            platform_id,
            source_revision: source.revision,
            revision: 1,
            title: Some(source.title),
            body: source.markdown,
            asset_ids: Vec::new(),
            tags: Vec::new(),
            config: Value::Object(Default::default()),
        };
        self.connection.lock().map_err(|_| LibraryError::Lock)?.execute(
            "INSERT INTO platform_drafts (id, document_id, platform_id, source_revision, title, body, tags_json, config_json, updated_at) VALUES (?1, ?2, ?3, ?4, ?5, ?6, '[]', '{}', ?7)",
            params![draft.id, document_id, draft.platform_id.0, draft.source_revision, draft.title, draft.body, Utc::now().to_rfc3339()],
        )?;
        Ok(draft)
    }

    pub fn regenerate_platform_draft(
        &self,
        document_id: &str,
        platform_id: PlatformId,
    ) -> Result<PlatformDraft, LibraryError> {
        let mut draft = self
            .find_platform_draft(document_id, &platform_id)?
            .ok_or_else(|| {
                LibraryError::InvalidInput(
                    "Derive the platform draft before regenerating it".into(),
                )
            })?;
        let source = self.get_document(document_id)?;
        draft.source_revision = source.revision;
        draft.title = Some(source.title);
        draft.body = source.markdown;
        draft.tags.clear();
        draft.config = Value::Object(Default::default());
        self.update_platform_draft(&draft)?;
        self.find_platform_draft(document_id, &platform_id)?
            .ok_or_else(|| LibraryError::InvalidInput("Platform draft not found".into()))
    }

    pub fn update_platform_draft(&self, draft: &PlatformDraft) -> Result<(), LibraryError> {
        let mut connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
        let transaction = connection.transaction()?;
        let changed = transaction.execute(
            "UPDATE platform_drafts SET source_revision = ?2, title = ?3, body = ?4, tags_json = ?5, config_json = ?6, revision = revision + 1, updated_at = ?7 WHERE id = ?1",
            params![draft.id, draft.source_revision, draft.title, draft.body, serde_json::to_string(&draft.tags)?, serde_json::to_string(&draft.config)?, Utc::now().to_rfc3339()],
        )?;
        if changed != 1 {
            return Err(LibraryError::InvalidInput(
                "Platform draft not found".into(),
            ));
        }
        transaction.execute(
            "DELETE FROM draft_assets WHERE draft_id = ?1",
            params![draft.id],
        )?;
        for (position, asset_id) in draft.asset_ids.iter().enumerate() {
            transaction.execute(
                "INSERT INTO draft_assets (draft_id, asset_id, position) VALUES (?1, ?2, ?3)",
                params![draft.id, asset_id, position as i64],
            )?;
        }
        transaction.commit()?;
        Ok(())
    }

    pub fn import_asset(&self, draft_id: &str, source_path: &Path) -> Result<Asset, LibraryError> {
        if !source_path.is_absolute() {
            return Err(LibraryError::InvalidInput(
                "Asset path must be absolute".into(),
            ));
        }
        let metadata = std::fs::metadata(source_path)?;
        if !metadata.is_file() || metadata.len() > 20 * 1024 * 1024 {
            return Err(LibraryError::InvalidInput(
                "Asset must be a local file of at most 20 MiB".into(),
            ));
        }
        let extension = source_path
            .extension()
            .and_then(|value| value.to_str())
            .unwrap_or_default()
            .to_ascii_lowercase();
        let media_type = match extension.as_str() {
            "png" => "image/png",
            "jpg" | "jpeg" => "image/jpeg",
            "webp" => "image/webp",
            "gif" => "image/gif",
            _ => {
                return Err(LibraryError::InvalidInput(
                    "Supported images: PNG, JPEG, WebP, GIF".into(),
                ))
            }
        };
        std::fs::create_dir_all(&self.asset_root)?;
        let asset = Asset {
            id: Uuid::new_v4().to_string(),
            path: self
                .asset_root
                .join(format!("{}.{}", Uuid::new_v4(), extension)),
            original_name: source_path
                .file_name()
                .and_then(|value| value.to_str())
                .unwrap_or("image")
                .to_owned(),
            media_type: media_type.into(),
            byte_length: metadata.len(),
        };
        std::fs::copy(source_path, &asset.path)?;
        let result = (|| {
            let mut connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
            let transaction = connection.transaction()?;
            transaction.execute(
                "INSERT INTO assets (id, path, original_name, media_type, byte_length, created_at) VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
                params![asset.id, asset.path.to_string_lossy(), asset.original_name, asset.media_type, asset.byte_length, Utc::now().to_rfc3339()],
            )?;
            let position = transaction.query_row(
                "SELECT COALESCE(MAX(position) + 1, 0) FROM draft_assets WHERE draft_id = ?1",
                params![draft_id],
                |row| row.get::<_, i64>(0),
            )?;
            transaction.execute(
                "INSERT INTO draft_assets (draft_id, asset_id, position) VALUES (?1, ?2, ?3)",
                params![draft_id, asset.id, position],
            )?;
            transaction.commit()?;
            Ok(asset.clone())
        })();
        if result.is_err() {
            let _ = std::fs::remove_file(&asset.path);
        }
        result
    }

    pub fn resolve_asset_paths(
        &self,
        draft: &PlatformDraft,
    ) -> Result<PlatformDraft, LibraryError> {
        let connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
        let mut paths = Vec::with_capacity(draft.asset_ids.len());
        for asset_id in &draft.asset_ids {
            let path = connection
                .query_row(
                    "SELECT path FROM assets WHERE id = ?1",
                    params![asset_id],
                    |row| row.get::<_, String>(0),
                )
                .map_err(|error| match error {
                    rusqlite::Error::QueryReturnedNoRows => {
                        LibraryError::InvalidInput(format!("Asset not found: {asset_id}"))
                    }
                    other => LibraryError::Database(other),
                })?;
            if !Path::new(&path).is_absolute() || !Path::new(&path).is_file() {
                return Err(LibraryError::InvalidInput(format!(
                    "Asset file is unavailable: {path}"
                )));
            }
            paths.push(path);
        }
        let mut resolved = draft.clone();
        resolved.asset_ids = paths;
        Ok(resolved)
    }

    pub fn record_task_result(&self, result: &TaskResult) -> Result<(), LibraryError> {
        std::fs::create_dir_all(&self.evidence_root)?;
        let task_id = result.task_id.0.to_string();
        let attempt_id = format!("attempt-{task_id}");
        let evidence_path = self.evidence_root.join(format!("{task_id}.json"));
        let result_json = serde_json::to_string(result)?;
        std::fs::write(&evidence_path, &result_json)?;
        let outcome = (|| {
            let mut connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
            let transaction = connection.transaction()?;
            let now = Utc::now().to_rfc3339();
            transaction.execute(
                "INSERT OR REPLACE INTO task_results (id, platform_id, status, result_json, created_at) VALUES (?1, ?2, ?3, ?4, ?5)",
                params![task_id, result.platform_id.0, serde_json::to_string(&result.status)?, result_json, now],
            )?;
            transaction.execute(
                "INSERT OR REPLACE INTO attempts (id, task_id, platform_id, adapter_state_json, evidence_path, created_at) VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
                params![attempt_id, task_id, result.platform_id.0, serde_json::to_string(&result.state)?, evidence_path.to_string_lossy(), now],
            )?;
            transaction.commit()?;
            Ok(())
        })();
        if outcome.is_err() {
            let _ = std::fs::remove_file(&evidence_path);
        }
        outcome
    }

    pub fn list_attempts(&self) -> Result<Vec<AttemptRecord>, LibraryError> {
        let connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
        let mut statement = connection.prepare(
            "SELECT id, task_id, platform_id, evidence_path, created_at FROM attempts ORDER BY created_at DESC",
        )?;
        let records = statement
            .query_map([], |row| {
                Ok(AttemptRecord {
                    id: row.get(0)?,
                    task_id: row.get(1)?,
                    platform_id: row.get(2)?,
                    evidence_path: PathBuf::from(row.get::<_, String>(3)?),
                    created_at: row.get(4)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(records)
    }

    pub fn list_task_results(&self, limit: u32) -> Result<Vec<TaskResult>, LibraryError> {
        let connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
        let mut statement = connection
            .prepare("SELECT result_json FROM task_results ORDER BY created_at DESC LIMIT ?1")?;
        let rows = statement.query_map(params![limit], |row| row.get::<_, String>(0))?;
        let mut results = Vec::new();
        for row in rows {
            results.push(serde_json::from_str(&row?)?);
        }
        Ok(results)
    }

    pub fn export_diagnostics(&self, limit: u32) -> Result<String, LibraryError> {
        let records = self
            .list_task_results(limit)?
            .into_iter()
            .map(|result| DiagnosticRecord {
                task_id: result.task_id.0.to_string(),
                platform_id: result.platform_id.0,
                status: result.status,
                event_kinds: result.events.into_iter().map(|event| event.kind).collect(),
            })
            .collect::<Vec<_>>();
        Ok(serde_json::to_string_pretty(&records)?)
    }

    fn find_platform_draft(
        &self,
        document_id: &str,
        platform_id: &PlatformId,
    ) -> Result<Option<PlatformDraft>, LibraryError> {
        let connection = self.connection.lock().map_err(|_| LibraryError::Lock)?;
        let row = connection.query_row(
            "SELECT id, platform_id, source_revision, revision, title, body, tags_json, config_json FROM platform_drafts WHERE document_id = ?1 AND platform_id = ?2",
            params![document_id, platform_id.0],
            |row| Ok((
                row.get::<_, String>(0)?, row.get::<_, String>(1)?, row.get::<_, i64>(2)?,
                row.get::<_, i64>(3)?, row.get::<_, Option<String>>(4)?, row.get::<_, String>(5)?,
                row.get::<_, String>(6)?, row.get::<_, String>(7)?,
            )),
        ).optional()?;
        let Some((id, platform_id, source_revision, revision, title, body, tags, config)) = row
        else {
            return Ok(None);
        };
        let mut statement = connection
            .prepare("SELECT asset_id FROM draft_assets WHERE draft_id = ?1 ORDER BY position")?;
        let asset_ids = statement
            .query_map(params![id], |row| row.get::<_, String>(0))?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(Some(PlatformDraft {
            id,
            platform_id: PlatformId(platform_id),
            source_revision: source_revision as u64,
            revision: revision as u64,
            title,
            body,
            asset_ids,
            tags: serde_json::from_str(&tags)?,
            config: serde_json::from_str(&config)?,
        }))
    }
}

fn document_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<SourceDocument> {
    Ok(SourceDocument {
        id: row.get(0)?,
        title: row.get(1)?,
        markdown: row.get(2)?,
        revision: row.get::<_, i64>(3)? as u64,
        created_at: row.get(4)?,
        updated_at: row.get(5)?,
    })
}
