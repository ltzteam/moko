# AI and release notes

## AI behavior

- Default model: `claude-opus-5-5` with adaptive thinking, medium effort, and the server-side refusal fallback enabled.
- Source rewrite/continue and platform transforms run only after an explicit UI action.
- AI output replaces only the in-memory candidate. Saving and publishing still require the existing user actions.
- The publish command never constructs an AI client.
- API keys are stored in macOS Keychain under `com.moko.app`, not in SQLite, source files, or diagnostic exports. Do not paste keys into articles, task output, issues, or chat.
- No live API call is made by automated tests. Configure a key in **AI 设置** to perform a manually billed acceptance run.

## Diagnostics

`export_diagnostics` returns task IDs, platform IDs, statuses, and audit event kinds only. Full observations and action text stay inside the local task database and are not included in that export.

## Release verification

Rust tests, Clippy, frontend typechecking, and production frontend builds are automated. These external acceptance steps remain manual:

1. Chrome fixture with accessibility permissions (`phase-2-runbook.md`).
2. Xiaohongshu live selector/upload calibration and user-authorized publication.
3. Twitter live selector/upload calibration and user-authorized publication.
4. Claude API request with a user-configured credential.
5. Signed macOS package and Native Messaging host installation.

Windows planning is in `windows-port.md`; Windows is not currently supported.
