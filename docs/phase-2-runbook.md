# Phase 2 local automation runbook

This runbook requires manual Chrome interaction and macOS accessibility permission. It does not use CDP.

## Build and configure

1. Build the desktop and native host:

   ```bash
   cargo build -p moko-desktop -p moko-native-host
   npm install --prefix apps/desktop
   ```

2. Open `chrome://extensions`, enable Developer Mode, and load `apps/extension` as an unpacked extension. Copy its generated extension ID.

3. Copy `apps/native-host/com.moko.native_host.json` to:

   ```text
   ~/Library/Application Support/Google/Chrome/NativeMessagingHosts/com.moko.native_host.json
   ```

   In the installed copy, set:
   - `path` to the absolute `target/debug/moko-native-host` binary path.
   - `allowed_origins[0]` to `chrome-extension://YOUR_EXTENSION_ID/`.

4. Start the desktop app before reloading the extension:

   ```bash
   npm run tauri --prefix apps/desktop -- dev
   ```

   Grant Moko the requested macOS Accessibility and Automation permissions. The app does not request a Chrome debugger port.

## Run the fixture

Serve the repository so the content script's localhost match applies:

```bash
python3 -m http.server 8765 --directory /absolute/path/to/moko
```

Open `http://localhost:8765/fixtures/local-editor.html` in the configured Chrome profile and keep Chrome frontmost. Provide an absolute local image path in Moko, first choose **读取页面观察**, then **运行本地发布流程**.

Expected behavior:

- The observation contains semantic `title`, `body`, `images`, and `publish` elements.
- Moko fills the fields, selects the local image through the native dialog, and clicks the fixture's publish button.
- The result is `succeeded` only after the fixture reports its completed flow.
- Switching away from Chrome pauses the flow through a focus error; no other application is clicked intentionally.

## Verification status

Compilation, protocol tests, read-only static checks, coordinate tests, and NativeBridge integration tests are automated. A real Chrome + accessibility-permission fixture run remains a manual acceptance step and has not been performed by the development agent.
