# Moko

Moko is a local-first AI-assisted writing and reliable multi-platform publishing desktop app.

The first release targets macOS, Xiaohongshu image/text notes, and single image/text posts on X/Twitter. Browser automation uses a strictly read-only Chrome extension, Chrome Native Messaging, and OS-level input. CDP and DOM mutation are not used.

## Current phase

Phases 1 and 2 are implemented: the serial runtime, read-only extension, Native Messaging bridge, macOS input boundary, Tauri shell, and local fixture are available. Phase 3 adds the editor, assets, and persistence. The real Chrome fixture run requires the manual steps in `docs/phase-2-runbook.md` and has not been claimed as verified.

## Development

```bash
cargo test --workspace
cargo fmt --all --check
cargo clippy --workspace --all-targets -- -D warnings
```

See [the development plan](docs/development-plan.md) for scope and acceptance gates.
