# Moko

Moko is a local-first AI-assisted writing and reliable multi-platform publishing desktop app.

The first release targets macOS, Xiaohongshu image/text notes, and single image/text posts on X/Twitter. Browser automation uses a strictly read-only Chrome extension, Chrome Native Messaging, and OS-level input. CDP and DOM mutation are not used.

## Current phase

All six implementation phases have code in place: the serial runtime, macOS automation vertical slice, editor and persistence, two platform adapters, multi-platform publishing, and opt-in Claude writing assistance. Automated tests and builds are supplemented by explicit manual-acceptance notes for real Chrome, community accounts, Claude API, and signed packaging; those external checks are not claimed as completed.

## Development

```bash
make setup    # Install JS dependencies and build the native host
make dev      # Start the Tauri desktop app
make check    # Formatting, Clippy, all tests, and frontend production build
make fixture  # Serve the local Chrome automation fixture
```

Run `make help` for all targets. Open **浏览器** in the desktop app and choose **一键安装 / 修复浏览器组件**. The app registers Native Messaging with a stable extension ID and, after confirmation, restarts Chrome with the existing default profile so accounts and cookies are preserved.

`make install-native-host` remains available as a developer fallback. See [the development plan](docs/development-plan.md) for scope and acceptance gates and `docs/phase-2-runbook.md` for browser setup and fixture acceptance.
