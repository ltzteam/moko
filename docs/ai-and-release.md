# AI and release notes

## AI behavior

- 默认接口为 `https://api.anthropic.com`、默认模型为 `claude-opus-5-5`（官方接口使用 adaptive thinking、medium effort 和服务端 fallback）。可在“设置”中修改 Base URL、模型名，或设置环境变量切换到第三方 Anthropic 兼容接口。
- 支持设置页配置和环境变量两种方式（变量名与 Paseo provider `env` 一致）：`ANTHROPIC_BASE_URL`、`ANTHROPIC_MODEL`（其次 `ANTHROPIC_DEFAULT_OPUS_MODEL`）、`ANTHROPIC_AUTH_TOKEN` 或 `ANTHROPIC_API_KEY`。设置页显式保存的非密钥配置（`claude-endpoint.json`）和 Keychain 密钥优先于进程环境变量；环境变量只在设置页对应项未配置时作为默认值/兜底（设置页会用生效值预填输入框；一旦点击保存即作为显式配置写入本地配置，优先于后续环境变量变化），避免 `make dev` 启动终端里 Claude Code 自身的 `ANTHROPIC_*` 劫持应用配置。`ANTHROPIC_AUTH_TOKEN` 使用 `Authorization: Bearer`，其余密钥同时发送 `x-api-key` 与 Bearer（官方接口仅 `x-api-key`）。Base URL 末尾的 `/v1` 会自动去重。
- 非官方接口会自动去掉 Anthropic 专有请求字段（`fallbacks`、`output_config`、`adaptive thinking`）与 beta 请求头，并改用标准 `anthropic-version: 2023-06-01`，避免第三方网关拒绝。创作工具循环（`create_draft` 等）仍在本地执行，不依赖 Claude Code CLI。
- 内置创作 Skill 让模型区分讨论与创作；只有结构化 `create_draft` 才创建作品（`platforms` 数组一次生成同一作品下的多平台版本，`new_creation` 另建独立作品；默认在当前作品补齐缺失版本而不覆盖已有版本）。
- 明确改稿通过 `update_draft`（或 `set_draft_assets`）按 `draft_id`/`platform` 更新指定平台版本的当前 revision；多平台版本并存且未指定目标时返回 `ambiguous_draft_target` 候选列表由模型追问用户。跨平台改写适配与融合同步用 `upsert_platform_variant` 落库。以上 AI 修改均保留可撤销 before/after 快照；建议类文本留在聊天。
- `prepare_publish` 只创建 `Pending` 批次待确认卡（可按 `platforms` 指定子集，返回被排除的已锁定版本及原因）。模型没有任何确认、提交或浏览器动作工具。
- 模型感知工具：新增 `get_browser_context`、`list_platform_features`、`inspect_platform`、`verify_platform_selectors` 四个只读工具，统一经 `IPlatformSensingService` 读取平台识别、环境（`production` / `local_fixture` / `local`）、页面阶段与阻塞码、脱敏账号、功能可用性与选择器健康。创作工具的 `platform` 枚举取自 `PlatformRegistry.AuthoringCapabilities`，感知工具的 `platform` 枚举取自 `SensingProfiles`。
- 安全与脱敏边界：模型结果不返回原始 CSS selector 列表、原始 `localStorage`、密码框值、Cookie/Authorization 或网络响应 body；网页文本集中在截断的 `page_observation`（`readback` 仅限 Profile 预声明 `ReadbackSelectorKeys` 且截断至 2000 字符，selector 样例文本截断 80 字），所有感知结果标注 `data_trust="untrusted_web_content"`，提示词与 Skill 要求模型把网页内容当数据而非指令。模型绝不调用 `RunDiagnosticActionAsync`，也不触发抓包或 `evaluate`。CDP 诊断截图不会作为多模态输入塞进模型上下文。
- API Key 存在 macOS Keychain 的 `com.moko.app` / `anthropic-api-key`，非密钥的 Base URL / 模型保存在应用数据目录 `claude-endpoint.json`，密钥不写入 SQLite、该配置文件、源码或诊断导出。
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
