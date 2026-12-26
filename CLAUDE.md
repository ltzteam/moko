# moko

## Agent skills

### Issue tracker

Issues and PRDs live in GitHub Issues for ltzteam/moko (`gh` CLI); external PRs are not a triage surface. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five-role vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: root `CONTEXT.md` + `docs/adr/` (created lazily by `/domain-modeling`). See `docs/agents/domain.md`.

### Dev-time platform probe（研发期平台感知）

接入新平台/新功能、调整 `selectors.json`、校准 `SensingProfile` 规则，或需要在本仓库查看/感知小红书、Twitter、fixture 等真实浏览器页面的结构、文本、控件状态时，**必须优先使用项目 skill `moko-platform-probe`** 和 `make probe` CLI（只读试算、AX 查看、样本采集与离线 `replay` 回放；完整参数见 `tools/Moko.Probe/README.md`）。

**优先级铁律**：在本仓库做上述研发与平台页面感知任务时，**非必要不使用 `kimi-webbridge`**；即使 `moko-probe` 因桌面端未启动或连接失败而不可用，也**不得自动 fallback 到 `kimi-webbridge`**——先引导修复探针链路或请用户启动 `make dev`。只有用户明确同意（例如任务本身就是测试 Kimi WebBridge）才可调用它，且调用前须确认 Moko 没有正在运行的发布/诊断任务，避免未经 `sharedBrowserGate` 管控的外部点击、键鼠或 debugger attach 干扰。

该探针仅 Debug 构建监听 `dev-probe.sock`（与扩展通信的 `native.sock` 隔离）；严禁把探针能力注册进应用内模型 `CreativeTools`/`CreativeAgent`，正式 `standard` 发布路径与提交保护拦截保持不变。
