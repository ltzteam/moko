use moko_native_host::{default_socket_path, forward_frames};
use std::os::unix::net::UnixStream;

fn main() {
    if let Err(error) = run() {
        eprintln!("moko native host: {error}");
        std::process::exit(1);
    }
}

fn run() -> Result<(), Box<dyn std::error::Error>> {
    let socket_path = std::env::var_os("MOKO_NATIVE_SOCKET")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(default_socket_path);
    let app = UnixStream::connect(socket_path)?;
    let mut app_reader = app.try_clone()?;
    let mut app_writer = app;

    let app_to_chrome = std::thread::spawn(move || {
        let mut stdout = std::io::stdout().lock();
        forward_frames(&mut app_reader, &mut stdout)
    });

    let mut stdin = std::io::stdin().lock();
    forward_frames(&mut stdin, &mut app_writer)?;
    app_to_chrome
        .join()
        .map_err(|_| "app-to-Chrome bridge panicked")??;
    Ok(())
}
