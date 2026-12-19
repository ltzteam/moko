# Development plan

## Product boundary

The first release optimizes reliable distribution rather than autonomous content generation. A user selects target platforms, reviews each platform draft, and explicitly starts publishing. Platform tasks are logically independent but OS-input execution is globally serial.

Initial constraints:

- macOS only, with OS-specific behavior behind interfaces that can later support Windows.
- One Chrome profile and one currently signed-in account per platform.
- Xiaohongshu image/text notes and Twitter single posts with at most four images.
- Markdown source document plus independently editable platform drafts.
- Local assets, SQLite records, and local evidence files; no cloud account system.
- No password storage, CAPTCHA bypass, CDP, or extension-driven DOM mutation.
- A completed adapter flow is recorded as successful in this release; post-publication verification is deferred.

## Phase 1 — Protocol and execution core

**Status: completed on 2026-12-18. Five runner behavior tests and Clippy pass.**

**Deliverables**

- Versioned page observation and action-intention protocol.
- Pure `PlatformAdapter` state-machine interface.
- `EffectExecutor` boundary for browser observation and OS actions.
- Globally serial runner with cancellation, timeouts, step limits, and structured audit events.
- Committing actions are marked explicitly. Once one is attempted, failures and cancellation lead to human review rather than blind retry.
- Simulated adapter tests; no real platform selectors.

**Acceptance gate**

Workspace tests, formatting, and Clippy pass. The tests prove serial execution, successful completion, executor failure handling, and no repeated commit action.

## Phase 2 — macOS automation vertical slice

**Status: implementation completed on 2026-12-18. Automated tests, desktop compilation, and frontend build pass. The real Chrome fixture acceptance run is pending manual setup; see `phase-2-runbook.md`.**

**Deliverables**

- MV3 read-only Chrome extension that reports URL, page state, semantic elements, and viewport bounds.
- Rust Native Messaging host with protocol-version checks and extension allowlisting.
- Tauri 2 shell and React/TypeScript control UI.
- macOS `InputController` for focus, pointer input, keyboard input, clipboard paste, and native file dialogs.
- Coordinate conversion covering window offsets and Retina scaling.
- Local HTML fixture that exercises observation, editing, upload, cancellation, and human takeover without using a real community.

**Acceptance gate**

A complete dry run works on the local fixture with CDP unavailable. User focus changes pause execution. No extension code clicks, focuses, writes values, or dispatches input events.

## Phase 3 — Editor, assets, and persistence

**Status: implemented on 2026-12-18. Draft-preservation, asset-ordering, and persistence-restart tests pass; desktop compilation and frontend build pass.**

**Deliverables**

- Markdown source documents and revisioned platform drafts.
- Explicit regenerate/sync behavior that never silently overwrites platform edits.
- Local ordered asset library and native upload manifests.
- SQLite repositories for documents, drafts, tasks, attempts, and audit references.
- Per-platform preview, validation, selection, and history UI.

**Acceptance gate**

Restarting the app preserves drafts and task history. Platform tasks can be queued together and finish independently in serial order.

## Phase 4 — Xiaohongshu adapter

**Status: redesigned on 2026-12-19 using RedInk's current publishing rules without CDP. Declarative tab-bound observations, title/body readback, topic candidate handling, ordered preview checks, hit-tested commit, explicit success evidence, and seven adapter behavior tests pass. Live account publication remains pending manual acceptance.**

**Deliverables**

- Independent adapter module, manifest, recorded observations, and offline tests.
- Login detection, editor entry, title/body/tags input, ordered image upload, and final confirmation.
- Safe pause for unknown dialogs, verification challenges, focus loss, and ambiguous post-commit states.

**Acceptance gate**

Offline fixtures pass and a manually authorized real-account end-to-end run completes. Failure before submission does not cancel other queued platforms.

## Phase 5 — Twitter adapter

**Status: implemented with synthetic offline fixtures on 2026-12-18. Single-post flow, image limit, weighted-length validation, multi-platform selection, asset resolution, and per-platform result recording pass automated checks. Real-account runs remain pending.**

**Deliverables**

- Independent single-post adapter with up to four ordered images.
- Account-appropriate length validation and platform-draft regeneration.
- The same audit, cancellation, commit, and human-takeover guarantees as Xiaohongshu.

**Acceptance gate**

Both platforms pass their real-account acceptance runs without core-runner changes. Adding either adapter requires only its module, registration, and fixtures.

## Phase 6 — AI and release hardening

**Status: implemented on 2026-12-18. AI service tests, Keychain integration, sanitized diagnostics, text replacement, and focus-loss recovery pass automated checks. Live Claude, signed-package, and real community acceptance remain pending.**

**Deliverables**

- Source writing assistance and explicitly reviewed platform transformations.
- Secret handling for model providers; no publishing-time AI dependency.
- Adapter compatibility tests, sanitized diagnostics, recovery UX, and macOS packaging.
- Windows implementation planning based on the existing input and host boundaries.

**Acceptance gate**

The complete user journey is repeatable: write, derive drafts, review, select platforms, publish serially, and inspect local results.

## Architectural invariants

1. Adapters return intentions; they never import OS, Chrome, clipboard, or Native Messaging APIs.
2. Only the runner executes actions, and only one OS-input task executes at a time.
3. Element targets are semantic keys resolved from fresh read-only observations, not hard-coded screen coordinates.
4. Commit actions are never blindly retried.
5. Platform modules own their flows. Shared code contains only stable protocols and genuinely platform-neutral utilities.
6. AI transforms drafts before confirmation and never runs implicitly during automation.
