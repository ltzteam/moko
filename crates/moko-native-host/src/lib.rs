use serde_json::Value;
use std::io::{Read, Write};
use thiserror::Error;

pub const PROTOCOL_VERSION: u32 = 1;
pub const MAX_FRAME_BYTES: usize = 1024 * 1024;

#[derive(Debug, Error)]
pub enum HostError {
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),
    #[error("JSON error: {0}")]
    Json(#[from] serde_json::Error),
    #[error("Native message is {0} bytes; limit is {MAX_FRAME_BYTES}")]
    FrameTooLarge(usize),
    #[error("Unsupported or missing protocol version")]
    Protocol,
    #[error("Native message is missing a string type")]
    MessageType,
}

pub fn write_frame(writer: &mut impl Write, message: &Value) -> Result<(), HostError> {
    let payload = serde_json::to_vec(message)?;
    if payload.len() > MAX_FRAME_BYTES {
        return Err(HostError::FrameTooLarge(payload.len()));
    }
    writer.write_all(&(payload.len() as u32).to_le_bytes())?;
    writer.write_all(&payload)?;
    writer.flush()?;
    Ok(())
}

pub fn read_frame(reader: &mut impl Read) -> Result<Option<Value>, HostError> {
    let mut length = [0_u8; 4];
    if reader.read(&mut length[..1])? == 0 {
        return Ok(None);
    }
    reader.read_exact(&mut length[1..])?;
    let length = u32::from_le_bytes(length) as usize;
    if length > MAX_FRAME_BYTES {
        return Err(HostError::FrameTooLarge(length));
    }
    let mut payload = vec![0; length];
    reader.read_exact(&mut payload)?;
    Ok(Some(serde_json::from_slice(&payload)?))
}

pub fn validate_message(message: &Value) -> Result<(), HostError> {
    if message.get("protocol_version").and_then(Value::as_u64) != Some(PROTOCOL_VERSION as u64) {
        return Err(HostError::Protocol);
    }
    if message.get("type").and_then(Value::as_str).is_none() {
        return Err(HostError::MessageType);
    }
    Ok(())
}

pub fn forward_frames(reader: &mut impl Read, writer: &mut impl Write) -> Result<(), HostError> {
    while let Some(message) = read_frame(reader)? {
        validate_message(&message)?;
        write_frame(writer, &message)?;
    }
    Ok(())
}

pub fn default_socket_path() -> std::path::PathBuf {
    dirs::home_dir()
        .unwrap_or_else(|| std::path::PathBuf::from("."))
        .join("Library/Application Support/com.moko.app/native.sock")
}
