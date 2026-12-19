use crate::{ObservationTransport, TransportError};
use async_trait::async_trait;
use moko_native_host::{read_frame, validate_message, write_frame};
use moko_protocol::{Observation, ObservationQuery};
use serde_json::{json, Value};
use std::os::unix::fs::{FileTypeExt, PermissionsExt};
use std::os::unix::net::{UnixListener, UnixStream};
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::Duration;
use uuid::Uuid;

#[derive(Clone)]
pub struct NativeBridge {
    connection: Arc<Mutex<Option<UnixStream>>>,
}

impl NativeBridge {
    pub fn listen(path: &Path) -> Result<Arc<Self>, TransportError> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent).map_err(transport_error)?;
        }
        if let Ok(metadata) = std::fs::symlink_metadata(path) {
            if !metadata.file_type().is_socket() {
                return Err(TransportError::new(
                    "Native socket path exists and is not a socket",
                ));
            }
            std::fs::remove_file(path).map_err(transport_error)?;
        }
        let listener = UnixListener::bind(path).map_err(transport_error)?;
        let mut permissions = std::fs::metadata(path)
            .map_err(transport_error)?
            .permissions();
        permissions.set_mode(0o600);
        std::fs::set_permissions(path, permissions).map_err(transport_error)?;

        let bridge = Arc::new(Self {
            connection: Arc::new(Mutex::new(None)),
        });
        let connections = bridge.clone();
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                match stream {
                    Ok(stream) => {
                        let _ = stream.set_read_timeout(Some(Duration::from_secs(15)));
                        let _ = stream.set_write_timeout(Some(Duration::from_secs(15)));
                        if let Ok(mut current) = connections.connection.lock() {
                            *current = Some(stream);
                        }
                    }
                    Err(error) => eprintln!("moko native socket: {error}"),
                }
            }
        });
        Ok(bridge)
    }

    pub fn is_connected(&self) -> bool {
        self.connection
            .lock()
            .map(|connection| connection.is_some())
            .unwrap_or(false)
    }

    fn observe_sync(&self, query: ObservationQuery) -> Result<Observation, TransportError> {
        let request_id = Uuid::new_v4().to_string();
        let request = json!({
            "type": "observe",
            "protocol_version": 1,
            "request_id": request_id,
            "query": query,
        });
        let mut guard = self.connection.lock().map_err(transport_error)?;
        let stream = guard
            .as_mut()
            .ok_or_else(|| TransportError::new("Extension is not connected"))?;
        write_frame(stream, &request).map_err(transport_error)?;
        let response = read_frame(stream)
            .map_err(transport_error)?
            .ok_or_else(|| TransportError::new("Native host disconnected"))?;
        validate_message(&response).map_err(transport_error)?;
        if response.get("request_id").and_then(|value| value.as_str()) != Some(request_id.as_str())
        {
            return Err(TransportError::new("Native response request ID mismatch"));
        }
        if response.get("type").and_then(|value| value.as_str()) == Some("error") {
            return Err(TransportError::new(
                response
                    .get("error")
                    .and_then(|value| value.as_str())
                    .unwrap_or("Extension error"),
            ));
        }
        serde_json::from_value(response.get("observation").cloned().unwrap_or_default())
            .map_err(transport_error)
    }

    fn verify_sync(
        &self,
        query: &ObservationQuery,
        target: &str,
        x: f64,
        y: f64,
    ) -> Result<bool, TransportError> {
        let request_id = Uuid::new_v4().to_string();
        let request = json!({
            "type": "hit_test",
            "protocol_version": 1,
            "request_id": request_id,
            "query": query,
            "target": target,
            "point": {"x": x, "y": y},
        });
        let mut guard = self.connection.lock().map_err(transport_error)?;
        let stream = guard
            .as_mut()
            .ok_or_else(|| TransportError::new("Extension is not connected"))?;
        write_frame(stream, &request).map_err(transport_error)?;
        let response = read_frame(stream)
            .map_err(transport_error)?
            .ok_or_else(|| TransportError::new("Native host disconnected"))?;
        validate_message(&response).map_err(transport_error)?;
        if response.get("request_id").and_then(Value::as_str) != Some(request_id.as_str()) {
            return Err(TransportError::new("Native response request ID mismatch"));
        }
        if response.get("type").and_then(Value::as_str) == Some("error") {
            return Err(TransportError::new("Target verification failed"));
        }
        Ok(response.get("hit").and_then(Value::as_bool) == Some(true))
    }
}
#[async_trait]
impl ObservationTransport for NativeBridge {
    async fn observe(&self) -> Result<Observation, TransportError> {
        self.observe_with_query(&ObservationQuery::default()).await
    }

    async fn observe_with_query(
        &self,
        query: &ObservationQuery,
    ) -> Result<Observation, TransportError> {
        let bridge = self.clone();
        let query = query.clone();
        tokio::task::spawn_blocking(move || bridge.observe_sync(query))
            .await
            .map_err(transport_error)?
    }
    async fn verify_target(
        &self,
        query: &ObservationQuery,
        target: &str,
        x: f64,
        y: f64,
    ) -> Result<bool, TransportError> {
        let bridge = self.clone();
        let query = query.clone();
        let target = target.to_owned();
        tokio::task::spawn_blocking(move || bridge.verify_sync(&query, &target, x, y))
            .await
            .map_err(transport_error)?
    }
}

fn transport_error(error: impl std::fmt::Display) -> TransportError {
    TransportError::new(error.to_string())
}
