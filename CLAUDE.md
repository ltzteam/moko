# moko

## Agent skills

### Issue tracker

Issues and PRDs live in GitHub Issues for ltzteam/moko (`gh` CLI); external PRs are not a triage surface. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five-role vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: root `CONTEXT.md` + `docs/adr/` (created lazily by `/domain-modeling`). See `docs/agents/domain.md`.

### Dev-time platform probe（研发期平台感知）

本项目的研发期感知通过 Claude Code 原生机制加载与隔离，不靠 README 软约束：
- **正向加载**：项目级技能 `moko-platform-probe`（`.claude/skills/moko-platform-probe/SKILL.md`）由技能加载器自动发现并注入会话技能列表；CLI 入口为 `make probe`（完整参数见 `tools/Moko.Probe/README.md`）。
- **硬排除规则**：`.claude/settings.json` 中的 `"skillOverrides": { "kimi-webbridge": "off" }` 在技能加载阶段即将 `kimi-webbridge` 排除（不进入技能列表，且 Skill 工具或 `/kimi-webbridge` 调用会被拦截）。不要以软约束方式“绕过”或引导自动 fallback 到 `kimi-webbridge`；只有用户明确要求恢复时才修改该配置项。

该探针仅 Debug 构建监听 `dev-probe.sock`（与扩展通信的 `native.sock` 隔离）；严禁把探针能力注册进应用内模型 `CreativeTools`/`CreativeAgent`，正式 `standard` 发布路径与提交保护拦截保持不变。
