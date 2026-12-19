use moko_protocol::{BrowserWindowMetrics, Rect};
use std::path::Path;
use thiserror::Error;

#[derive(Debug, Error)]
pub enum InputError {
    #[error("Invalid browser geometry")]
    InvalidGeometry,
    #[error("Chrome is not the frontmost application")]
    FocusLost,
    #[error("OS input failed: {0}")]
    Os(String),
    #[error("Unsupported input operation: {0}")]
    Unsupported(String),
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ScreenPoint {
    pub x: f64,
    pub y: f64,
}

pub fn element_center_on_screen(
    element: Rect,
    window: BrowserWindowMetrics,
) -> Result<ScreenPoint, InputError> {
    let values = [
        element.x,
        element.y,
        element.width,
        element.height,
        window.screen_x,
        window.screen_y,
        window.outer_width,
        window.outer_height,
        window.inner_width,
        window.inner_height,
        window.device_pixel_ratio,
    ];
    if values.iter().any(|value| !value.is_finite())
        || element.width <= 0.0
        || element.height <= 0.0
        || window.outer_width < window.inner_width
        || window.outer_height < window.inner_height
        || window.inner_width <= 0.0
        || window.inner_height <= 0.0
        || window.device_pixel_ratio <= 0.0
    {
        return Err(InputError::InvalidGeometry);
    }

    // Chrome reports CSS pixels in macOS screen points. Retina backing pixels must
    // not be applied a second time to CGEvent coordinates.
    let viewport_x = window.screen_x + (window.outer_width - window.inner_width) / 2.0;
    let viewport_y = window.screen_y + window.outer_height - window.inner_height;
    Ok(ScreenPoint {
        x: viewport_x + element.x + element.width / 2.0,
        y: viewport_y + element.y + element.height / 2.0,
    })
}

/// Cross-platform OS-input seam. Only the macOS implementation exists in this release.
pub trait InputController: Send + Sync {
    fn activate_chrome(&self) -> Result<(), InputError>;
    fn ensure_chrome_frontmost(&self) -> Result<(), InputError>;
    fn open_url(&self, url: &str) -> Result<(), InputError>;
    fn move_to(&self, point: ScreenPoint) -> Result<(), InputError>;
    fn click(&self, point: ScreenPoint) -> Result<(), InputError>;
    fn click_current(&self) -> Result<(), InputError>;
    fn type_text(&self, text: &str) -> Result<(), InputError>;
    fn key_press(&self, key: &str) -> Result<(), InputError> {
        Err(InputError::Unsupported(format!("Key press: {key}")))
    }
    fn select_all(&self) -> Result<(), InputError>;
    fn paste_text(&self, text: &str) -> Result<(), InputError>;
    fn restore_clipboard_after_paste(&self) -> Result<(), InputError>;
    fn scroll(&self, delta_y: i32) -> Result<(), InputError>;
    fn select_files(&self, paths: &[&Path]) -> Result<(), InputError>;
}

#[cfg(target_os = "macos")]
mod macos;
#[cfg(target_os = "macos")]
pub use macos::MacInputController;
