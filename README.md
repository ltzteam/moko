# Moko

Moko is a local-first AI-assisted writing and reliable multi-platform publishing desktop app.

The first release targets macOS, Xiaohongshu image/text notes, and single image/text posts on X/Twitter. Browser automation uses a strictly read-only Chrome extension, Chrome Native Messaging, and OS-level input. CDP and DOM mutation are not used.

## Current phase

All six implementation phases have code in place: the serial runtime, macOS automation vertical slice, editor and persistence, two platform adapters, multi-platform publishing, and opt-in Claude writing assistance. Automated tests and builds are supplemented by explicit manual-acceptance notes for real Chrome, community accounts, Claude API, and signed packaging; those external checks are not claimed as completed.

## Development

```bash
cargo test --workspace
cargo fmt --all --check
cargo clippy --workspace --all-targets -- -D warnings
```

See [the development plan](docs/development-plan.md) for scope and acceptance gates.
