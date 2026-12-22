# Browser setup and fixture acceptance

Moko 使用当前 Chrome 默认 Profile 中的 Cookie 和小红书登录状态。扩展只读，不使用 CDP、`chrome.debugger` 或 DOM 写入。

## 一键设置

1. `make setup && make dev` 启动 Avalonia 桌面端。
2. 打开“设置”，在“发布浏览器”区域选择“一键安装 / 修复浏览器组件”。
3. 确认后，应用写入当前用户的 `com.moko.native_host.json`，正常退出并使用默认 Profile 重启 Chrome。不会强杀进程。
4. 按 macOS 提示授予 Accessibility 和 Automation 权限。扩展 ID 由 `apps/extension/manifest.json` 的固定 key 决定。

开发时 host 位于 `apps/native-host/bin/Debug/net10.0/moko-native-host`；打包后位于 `Moko.app/Contents/MacOS/moko-native-host`，扩展位于 `Contents/Resources/extension`。

## 连接排查

依次检查：

1. `~/Library/Application Support/Google/Chrome/NativeMessagingHosts/com.moko.native_host.json` 存在，包含固定扩展 origin，且 path 指向当前 .NET host。
2. Moko 正在运行，`~/Library/Application Support/com.moko.app/native.sock` 已创建且仅当前用户可读写。
3. Moko Observer 已加载；service worker 会重连，不需要反复安装。

隔离验收可分别设置 `MOKO_NATIVE_SOCKET` 和 `MOKO_DATABASE_PATH`，避免与正式实例冲突。

## 本地 fixture

```bash
make fixture
```

保持服务运行，在“发布 → 诊断工具”中选择“基础本地 fixture”，填写中性标题、正文和一张本地图片绝对路径。可在“高级参数与原始输出”中先“读取当前页面观察”，再运行本地诊断。目标固定为 `http://localhost:8765/fixtures/local-editor.html`，不连接真实社区。

预期：

- 观察包含 `title`、`body`、`images`、`publish` 语义元素。
- 应用填写字段、通过原生对话框选图并点击 fixture 发布按钮。
- 只有 fixture 明确报告完成才返回 `succeeded`。
- 切走 Chrome 会转人工处理；取消会等待底层输入停止；提交后异常不能自动重试。

## 小红书高保真 Mock

同一 `make fixture` 服务还提供 `http://localhost:8765/fixtures/xiaohongshu-creator/?scenario=normal`。在“发布 → 诊断工具”中选择“小红书高保真 Mock”和中文场景，可“打开 Mock”只读检查页面，或填写标题、正文、图片和话题后运行本地诊断，用正式小红书状态机执行完整本地 dry run。

场景包括 `normal`、`guide`、`plain-topics`、`existing`、`login`、`captcha`、`upload-mismatch`、`account-change`、`no-success`、`error-dialog` 和 `length-error`。具体用途与 DOM 契约见 `fixtures/xiaohongshu-creator/README.md`。该页面没有网络请求，不会连接真实社区。

## Twitter 本地 Mock

同一 `make fixture` 服务还提供 `http://localhost:8765/fixtures/twitter/?scenario=normal`。在“发布 → 诊断工具”中选择“Twitter 本地 Mock”，可留空图片测试纯文字发布（最多 4 张图片、280 加权字符）。支持 `normal`、`text-only`、`slow-load`（慢加载弹窗延迟出现）、`existing`、`login`、`captcha`、`upload-mismatch`、`account-change`、`no-success`、`error-dialog`、`length-error` 场景，详见 `fixtures/twitter/README.md`。其中 `slow-load` 模拟慢加载弹窗延迟约 4 秒出现（撰写弹窗未稳定前不会写入，选择器 scoped 在弹窗内不会误碰背景内联撰写框）；`no-success` 为兼容慢网络图片上传默认确认超时约 3 分钟，超时后转人工核对且不会自动重试或误报成功。真实 `x.com` 页面 selectors 与真实 Twitter 账号发布需单独手动验收。

## 验收记录

自动化编译、Native frames、协议、只读扩展静态检查、坐标、离线小红书适配器和 Avalonia Headless 测试由 `make check` 覆盖。真实 Chrome fixture、macOS 权限和真实账号发布必须单独手动走查并记录结果。
