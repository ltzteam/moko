// Prevents an additional console window on Windows in the packaged app.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    moko_desktop_lib::run()
}
