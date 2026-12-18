# Windows implementation plan

The first release is macOS-only. Windows support should implement the existing boundaries rather than change platform adapters:

- `InputController`: Win32 `SendInput`, focus checks, clipboard preservation, and native file-dialog keyboard flow.
- Coordinate conversion: per-monitor DPI awareness and CSS-to-physical pixel conversion. Do not reuse the macOS rule that CSS coordinates already match screen points.
- Native bridge: a user-scoped named pipe behind the same `ObservationTransport`; the Native Messaging wire protocol remains unchanged.
- Native host: replace the Unix-socket transport behind `cfg(windows)` while keeping frame validation and extension allowlisting.
- Credential storage: Windows Credential Manager behind the existing credential API.
- Packaging: register the Native Messaging manifest under the Chrome registry location and bundle the signed host.

Platform adapters and `SerialRunner` must remain unchanged. Add Windows geometry, focus-loss, cancellation, and native-dialog tests before enabling real communities.
