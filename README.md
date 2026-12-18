# Moko

Moko is a local-first AI-assisted writing and reliable multi-platform publishing desktop app.

The first release targets macOS, Xiaohongshu image/text notes, and single image/text posts on X/Twitter. Browser automation uses a strictly read-only Chrome extension, Chrome Native Messaging, and OS-level input. CDP and DOM mutation are not used.

## Current phase

Phases 1–3 are implemented: the serial runtime, macOS automation vertical slice, Markdown editor, independent platform drafts, ordered local assets, and SQLite history. Phase 4 adds the Xiaohongshu adapter. Manual browser acceptance remains pending in `docs/phase-2-runbook.md`.

## Development

```bash
cargo test --workspace
cargo fmt --all --check
cargo clippy --workspace --all-targets -- -D warnings
```

See [the development plan](docs/development-plan.md) for scope and acceptance gates.
