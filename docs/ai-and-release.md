# AI and release notes

## AI behavior

- 默认模型为 `claude-opus-5-5`，使用 adaptive thinking、medium effort 和服务端 fallback。
- 内置创作 Skill 让模型区分讨论与创作；只有结构化 `create_draft` 才创建作品（`platforms` 数组一次生成同一作品下的多平台版本，`new_creation` 另建独立作品；默认在当前作品补齐缺失版本而不覆盖已有版本）。
- 明确改稿通过 `update_draft`（或 `set_draft_assets`）按 `draft_id`/`platform` 更新指定平台版本的当前 revision；多平台版本并存且未指定目标时返回 `ambiguous_draft_target` 候选列表由模型追问用户。跨平台改写适配与融合同步用 `upsert_platform_variant` 落库。以上 AI 修改均保留可撤销 before/after 快照；建议类文本留在聊天。
- `prepare_publish` 只创建 `Pending` 批次待确认卡（可按 `platforms` 指定子集，返回被排除的已锁定版本及原因）。模型没有任何确认、提交或浏览器执行工具。
- API Key 存在 macOS Keychain 的 `com.moko.app` / `anthropic-api-key`，不写入 SQLite、源码或诊断导出。
- 自动化测试使用 fake model，不产生 API 费用。真实验收在“设置”中配置用户自己的 Key。

## Diagnostics

发布记录界面默认按作品（Creation）分组展示各平台最新状态（也可切回平铺列表），展开后仍可查看内容快照、目标账号、状态、时间、用户可操作的错误信息和本地执行时间线；完整观察与动作 JSON 默认折叠。任务运行中通过进度回调实时写入 `running` 状态、步骤状态与增量审计事件；进入 committing 动作前即落库 `commit_attempted=1`。平台明确确认成功时尽力从页面 URL/链接提取已发布作品 URL 与内容 ID 并落库（提取失败不影响成功判定），记录页提供仅允许 http/https 的“打开已发布内容”。记录页的“重新核对发布”打开确认流程，“重试未成功平台”汇总当前作品内未成功且可编辑的版本生成批次核对卡；已提交或本地归档失败的任务不能重试，已尝试最终提交的任务必须先勾选人工核对确认。分享诊断前仍需检查正文、账号 ID、素材路径等敏感信息，不要直接公开完整 evidence。

## Release verification

`make check` 覆盖格式、构建、.NET 单元/Avalonia Headless 和扩展测试。以下外部验收分别记录：

1. 真实 Claude 对话、工具调用、停止和恢复。
2. Chrome fixture 与 macOS Accessibility/Automation 权限（见 `phase-2-runbook.md`）。
3. 用户明确授权的小红书真实发布。
4. Twitter 真实页面 selectors、登录账号核对及用户明确授权的 Twitter 真实发布（自动化当前覆盖纯状态机、真实 `BrowserExecutor` 契约和本地 Mock）。
5. 签名、公证、安装包及 Native Messaging host smoke test。

当前平台支持小红书图文与 Twitter 文本/图文；Windows 扩展边界见 `windows-port.md`。
