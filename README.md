# Moko

Moko is a local-first AI-assisted writing and reliable multi-platform publishing desktop app.

The first release targets macOS, Xiaohongshu image/text notes, and single image/text posts on X/Twitter. Browser automation uses a strictly read-only Chrome extension, Chrome Native Messaging, and OS-level input. CDP and DOM mutation are not used.

## Current phase

Phase 1 is complete: the platform-neutral protocol and serial execution runtime pass behavioral tests and Clippy. Phase 2 will add the read-only extension, Native Messaging, and macOS input. Real browser input and platform selectors are intentionally not implemented yet.

## Development

```bash
cargo test --workspace
cargo fmt --all --check
cargo clippy --workspace --all-targets -- -D warnings
```

See [the development plan](docs/development-plan.md) for scope and acceptance gates.
