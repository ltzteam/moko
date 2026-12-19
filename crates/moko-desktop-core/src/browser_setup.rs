use serde::Serialize;
use serde_json::{json, Value};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;
use thiserror::Error;

pub const EXTENSION_ID: &str = "jijmbokeffcbnccpkmgffonfhjajgaaj";

#[derive(Debug, Error)]
#[error("{message}")]
pub struct SetupError {
    message: String,
}

impl SetupError {
    fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
        }
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct BrowserDiagnostics {
    pub manifest_present: bool,
    pub manifest_has_stable_id: bool,
    pub host_binary_present: bool,
    pub extension_dir_present: bool,
}

#[derive(Debug, Clone)]
pub struct BrowserSetup {
    extension_dir: PathBuf,
    host_binary: PathBuf,
    manifest_path: PathBuf,
}

impl BrowserSetup {
    pub fn discover() -> Result<Self, SetupError> {
        let executable = std::env::current_exe().map_err(setup_error)?;
        let executable_dir = executable
            .parent()
            .ok_or_else(|| SetupError::new("App executable has no parent"))?;
        let packaged = Self {
            extension_dir: executable_dir.join("../Resources/extension"),
            host_binary: executable_dir.join("moko-native-host"),
            manifest_path: default_manifest_path()?,
        };
        if packaged.extension_dir.is_dir() && packaged.host_binary.is_file() {
            return Ok(packaged);
        }

        let root = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../..");
        let host_binary = if packaged.host_binary.is_file() {
            packaged.host_binary
        } else {
            root.join("target/debug/moko-native-host")
        };
        Ok(Self {
            extension_dir: root.join("apps/extension"),
            host_binary,
            manifest_path: default_manifest_path()?,
        })
    }

    pub fn diagnostics(&self) -> BrowserDiagnostics {
        let manifest = std::fs::read(&self.manifest_path)
            .ok()
            .and_then(|bytes| serde_json::from_slice::<Value>(&bytes).ok());
        let origin = format!("chrome-extension://{EXTENSION_ID}/");
        BrowserDiagnostics {
            manifest_present: manifest.is_some(),
            manifest_has_stable_id: manifest
                .and_then(|value| value.get("allowed_origins").cloned())
                .and_then(|origins| origins.as_array().cloned())
                .is_some_and(|origins| {
                    origins
                        .iter()
                        .any(|item| item.as_str() == Some(origin.as_str()))
                }),
            host_binary_present: self.host_binary.is_file(),
            extension_dir_present: self.extension_dir.is_dir(),
        }
    }

    pub fn install_native_host(&self) -> Result<(), SetupError> {
        let host_binary = self.host_binary.canonicalize().map_err(|error| {
            SetupError::new(format!(
                "Native host is unavailable at {}: {error}",
                self.host_binary.display()
            ))
        })?;
        let parent = self
            .manifest_path
            .parent()
            .ok_or_else(|| SetupError::new("Invalid Chrome manifest path"))?;
        std::fs::create_dir_all(parent).map_err(setup_error)?;
        let manifest = native_manifest_value(&host_binary);
        let bytes = serde_json::to_vec_pretty(&manifest).map_err(setup_error)?;
        std::fs::write(&self.manifest_path, bytes).map_err(setup_error)
    }

    /// Requires explicit user confirmation in the UI. Never force-kills Chrome.
    pub fn restart_chrome_with_default_profile(&self) -> Result<(), SetupError> {
        let extension_dir = self.extension_dir.canonicalize().map_err(|error| {
            SetupError::new(format!(
                "Extension is unavailable at {}: {error}",
                self.extension_dir.display()
            ))
        })?;
        if chrome_running() {
            let status = Command::new("osascript")
                .args(["-e", "tell application \"Google Chrome\" to quit"])
                .status()
                .map_err(setup_error)?;
            if !status.success() {
                return Err(SetupError::new(
                    "Chrome did not exit normally; installation was not forced",
                ));
            }
            for _ in 0..100 {
                if !chrome_running() {
                    break;
                }
                std::thread::sleep(Duration::from_millis(100));
            }
            if chrome_running() {
                return Err(SetupError::new(
                    "Chrome is still running. Finish any browser prompts and retry",
                ));
            }
        }
        let load_extension = format!("--load-extension={}", extension_dir.to_string_lossy());
        let status = Command::new("open")
            .args([
                "-na",
                "Google Chrome",
                "--args",
                &load_extension,
                "--no-first-run",
            ])
            .status()
            .map_err(setup_error)?;
        if status.success() {
            Ok(())
        } else {
            Err(SetupError::new("Chrome could not be restarted"))
        }
    }
}

pub fn native_manifest_value(host_binary: &Path) -> Value {
    json!({
        "name": "com.moko.native_host",
        "description": "Moko read-only browser observation bridge",
        "path": host_binary,
        "type": "stdio",
        "allowed_origins": [format!("chrome-extension://{EXTENSION_ID}/")],
    })
}

fn default_manifest_path() -> Result<PathBuf, SetupError> {
    dirs::home_dir()
        .map(|home| home.join("Library/Application Support/Google/Chrome/NativeMessagingHosts/com.moko.native_host.json"))
        .ok_or_else(|| SetupError::new("Home directory is unavailable"))
}

fn chrome_running() -> bool {
    Command::new("pgrep")
        .args(["-x", "Google Chrome"])
        .status()
        .map(|status| status.success())
        .unwrap_or(false)
}

fn setup_error(error: impl std::fmt::Display) -> SetupError {
    SetupError::new(error.to_string())
}
