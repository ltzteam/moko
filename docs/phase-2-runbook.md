# Browser setup and fixture acceptance

Moko reuses the existing default Chrome profile, including cookies and signed-in community accounts. It does not use CDP or `chrome.debugger`.

## One-click setup

1. Build and start the app:

   ```bash
   make dev
   ```

2. Open **浏览器** in Moko and choose **一键安装 / 修复浏览器组件**.
3. Review the restart confirmation. Moko writes the current user's Native Messaging manifest with the stable extension ID, asks Chrome to quit normally, and relaunches it with the bundled extension using the existing default profile.
4. Grant Moko the requested macOS Accessibility and Automation permissions. The Extension ID is fixed by the public key in `apps/extension/manifest.json`; users do not copy it.

The app discovers `apps/extension` and `target/debug/moko-native-host` during development. Packaged builds look for `Contents/Resources/extension` and a sibling `moko-native-host`. The extension is included as a Tauri resource; signed host packaging remains a release-acceptance item.

Chrome is never force-killed. If it does not exit normally, setup stops and asks the user to finish browser prompts. A developer fallback is `make install-native-host`, followed by manually loading `apps/extension` only when diagnosing an installation problem.

## Connection troubleshooting

If the extension is loaded but Moko says it is disconnected, check the chain in order:

1. `~/Library/Application Support/Google/Chrome/NativeMessagingHosts/com.moko.native_host.json` exists and contains the stable extension origin.
2. Its `path` points to an executable `moko-native-host`.
3. Moko is running and `~/Library/Application Support/com.moko.app/native.sock` exists.

`make install-native-host` repairs the first two items during development. Reload Moko Observer afterward. The background service worker retries a disconnected native host every three seconds, and the desktop connection status refreshes every five seconds; no repeated reinstall is needed.

## Run the fixture

Serve the repository so the content script's localhost match applies:

```bash
make fixture
```

Run `make fixture` once so the fixture server is available. Moko opens `http://localhost:8765/fixtures/local-editor.html` automatically when the fixture task starts. Keep the opened tab active; content-script readiness is retried during page startup. Open **自动化验收** in Moko, provide an absolute local image path, first choose **读取页面观察**, then **运行本地发布流程**.

Expected behavior:

- The observation contains semantic `title`, `body`, `images`, and `publish` elements.
- Moko fills the fields, selects the local image through the native dialog, and clicks the fixture's publish button.
- The result is `succeeded` only after the fixture reports its completed flow.
- Switching away from Chrome pauses the flow through a focus error; cancellation waits for the underlying input executor to stop.

## Verification status

Compilation, stable-ID checks, protocol tests, read-only static checks, coordinate tests, and NativeBridge integration tests are automated. The one-click restart, real Chrome fixture, and accessibility-permission flow remain manual acceptance steps and have not been performed by the development agent.
