# moko

## Agent skills

### Issue tracker

Issues and PRDs live in GitHub Issues for ltzteam/moko (`gh` CLI); external PRs are not a triage surface. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five-role vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: root `CONTEXT.md` + `docs/adr/` (created lazily by `/domain-modeling`). See `docs/agents/domain.md`.

### Dev-time platform probe（研发期平台感知）

接入新平台/新功能、调整 `selectors.json` 或校准 `SensingProfile` 规则时，优先使用 `make probe` CLI 做只读试算、样本采集与离线 `replay` 回放，并按项目 skill `moko-platform-probe`（`.claude/skills/moko-platform-probe/SKILL.md`）的流程操作（完整参数见 `tools/Moko.Probe/README.md`）。该探针仅 Debug 构建监听 `dev-probe.sock`（与扩展通信的 `native.sock` 隔离）；严禁把探针能力注册进应用内模型 `CreativeTools`/`CreativeAgent`，正式 `standard` 发布路径与提交保护拦截保持不变。
