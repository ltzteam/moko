use crate::{InputController, InputError, ScreenPoint};
use arboard::Clipboard;
use enigo::{Axis, Button, Coordinate, Direction, Enigo, Key, Keyboard, Mouse, Settings};
use std::path::Path;
use std::process::Command;
use std::sync::Mutex;
use std::time::Duration;

struct ClipboardSnapshot {
    previous_text: Option<String>,
    pasted_text: String,
}

/// Enigo is intentionally constructed per action because its macOS event source is not Send.
pub struct MacInputController {
    clipboard_snapshot: Mutex<Option<ClipboardSnapshot>>,
}

impl MacInputController {
    pub fn new() -> Result<Self, InputError> {
        Ok(Self {
            clipboard_snapshot: Mutex::new(None),
        })
    }

    fn enigo() -> Result<Enigo, InputError> {
        Enigo::new(&Settings::default()).map_err(os_error)
    }

    fn key_chord(&self, modifiers: &[Key], key: Key) -> Result<(), InputError> {
        let modifiers = modifiers.to_vec();
        on_main(move || {
            let mut enigo = Self::enigo()?;
            for modifier in &modifiers {
                enigo.key(*modifier, Direction::Press).map_err(os_error)?;
            }
            enigo.key(key, Direction::Click).map_err(os_error)?;
            for modifier in modifiers.iter().rev() {
                enigo.key(*modifier, Direction::Release).map_err(os_error)?;
            }
            Ok(())
        })
    }
}

fn on_main<T: Send>(operation: impl FnOnce() -> T + Send) -> T {
    let mut result = None;
    dispatch::Queue::main().exec_sync(|| {
        result = Some(operation());
    });
    result.expect("Main queue operation was not executed")
}

fn os_error(error: impl std::fmt::Display) -> InputError {
    InputError::Os(error.to_string())
}

fn run_command(command: &mut Command) -> Result<(), InputError> {
    let status = command.status().map_err(os_error)?;
    if status.success() {
        Ok(())
    } else {
        Err(InputError::Os(format!("Command exited with {status}")))
    }
}

impl InputController for MacInputController {
    fn activate_chrome(&self) -> Result<(), InputError> {
        run_command(Command::new("open").args(["-a", "Google Chrome"]))
    }

    fn ensure_chrome_frontmost(&self) -> Result<(), InputError> {
        let output = Command::new("osascript")
            .args([
                "-e",
                "tell application \"System Events\" to get name of first application process whose frontmost is true",
            ])
            .output()
            .map_err(os_error)?;
        if !output.status.success() {
            return Err(InputError::Os(
                String::from_utf8_lossy(&output.stderr).into_owned(),
            ));
        }
        if String::from_utf8_lossy(&output.stdout).trim() == "Google Chrome" {
            Ok(())
        } else {
            Err(InputError::FocusLost)
        }
    }

    fn open_url(&self, url: &str) -> Result<(), InputError> {
        if !(url.starts_with("https://") || url.starts_with("http://")) {
            return Err(InputError::Unsupported(
                "Only HTTP(S) navigation is allowed".into(),
            ));
        }
        run_command(Command::new("open").args(["-a", "Google Chrome", url]))
    }

    fn move_to(&self, point: ScreenPoint) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        on_main(move || {
            let mut enigo = Self::enigo()?;
            let (start_x, start_y) = enigo.location().map_err(os_error)?;
            let steps = 12;
            for step in 1..=steps {
                let ratio = f64::from(step) / f64::from(steps);
                let x = f64::from(start_x) + (point.x - f64::from(start_x)) * ratio;
                let y = f64::from(start_y) + (point.y - f64::from(start_y)) * ratio;
                enigo
                    .move_mouse(x.round() as i32, y.round() as i32, Coordinate::Abs)
                    .map_err(os_error)?;
                std::thread::sleep(Duration::from_millis(4));
            }
            Ok(())
        })
    }

    fn click(&self, point: ScreenPoint) -> Result<(), InputError> {
        self.move_to(point)?;
        self.click_current()
    }

    fn click_current(&self) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        on_main(|| {
            Self::enigo()?
                .button(Button::Left, Direction::Click)
                .map_err(os_error)
        })
    }

    fn type_text(&self, text: &str) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        let text = text.to_owned();
        on_main(move || Self::enigo()?.text(&text).map_err(os_error))
    }

    fn key_press(&self, key: &str) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        let key = match key {
            "ArrowDown" => Key::DownArrow,
            "Enter" => Key::Return,
            "Backspace" => Key::Backspace,
            _ => return Err(InputError::Unsupported(format!("Unknown key: {key}"))),
        };
        on_main(move || Self::enigo()?.key(key, Direction::Click).map_err(os_error))
    }

    fn select_all(&self) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        self.key_chord(&[Key::Meta], Key::Unicode('a'))
    }

    fn paste_text(&self, text: &str) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        let pasted_text = text.to_owned();
        let previous_text = on_main({
            let text = pasted_text.clone();
            move || -> Result<Option<String>, InputError> {
                let mut clipboard = Clipboard::new().map_err(os_error)?;
                let previous_text = clipboard.get_text().ok();
                clipboard.set_text(text).map_err(os_error)?;
                Ok(previous_text)
            }
        })?;
        *self
            .clipboard_snapshot
            .lock()
            .map_err(|_| InputError::Os("Clipboard lock poisoned".into()))? =
            Some(ClipboardSnapshot {
                previous_text,
                pasted_text,
            });
        self.key_chord(&[Key::Meta], Key::Unicode('v'))
    }

    fn restore_clipboard_after_paste(&self) -> Result<(), InputError> {
        let snapshot = self
            .clipboard_snapshot
            .lock()
            .map_err(|_| InputError::Os("Clipboard lock poisoned".into()))?
            .take();
        let Some(snapshot) = snapshot else {
            return Ok(());
        };
        on_main(move || {
            let mut clipboard = Clipboard::new().map_err(os_error)?;
            if clipboard.get_text().ok().as_deref() != Some(snapshot.pasted_text.as_str()) {
                return Ok(());
            }
            if let Some(previous) = snapshot.previous_text {
                clipboard.set_text(previous).map_err(os_error)?;
            }
            Ok(())
        })
    }

    fn scroll(&self, delta_y: i32) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        on_main(move || {
            Self::enigo()?
                .scroll(delta_y, Axis::Vertical)
                .map_err(os_error)
        })
    }

    fn select_files(&self, paths: &[&Path]) -> Result<(), InputError> {
        self.ensure_chrome_frontmost()?;
        if paths.len() != 1 {
            return Err(InputError::Unsupported(
                "Native upload currently accepts one file per action".into(),
            ));
        }
        let path = paths[0];
        if !path.is_absolute() || !path.is_file() {
            return Err(InputError::Os(
                "Upload path must be an absolute local file".into(),
            ));
        }
        self.key_chord(&[Key::Meta, Key::Shift], Key::Unicode('g'))?;
        std::thread::sleep(Duration::from_millis(150));
        self.paste_text(&path.to_string_lossy())?;
        self.key_chord(&[], Key::Return)?;
        std::thread::sleep(Duration::from_millis(300));
        self.key_chord(&[], Key::Return)
    }
}
