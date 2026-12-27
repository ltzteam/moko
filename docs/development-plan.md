# Development plan

## Product boundary

当前版本是 .NET 10 / Avalonia 桌面端，优先完成 macOS 小红书图文创作与可靠发布。

- 普通对话和创作作品分离；真实 DraftCreated 事件才展开双栏创作页。
- 一份 Creation（作品）对应 1..N 个 PlatformDraft 平台版本（同一作品每平台一个版本，如小红书与 Twitter）；一个 CreativeSession 可围绕作品继续对话、补齐平台版本或另建新作品（Creation），补齐版本不会另建独立会话。
- 本地 SQLite、素材、版本和审计证据；无云账号和旧数据迁移。
- 一个 Chrome 默认 Profile 和各平台当前登录的一个账号，即时多平台批次发布：批次内子任务逻辑批量、物理严格串行；发布任务共享同一浏览器互斥门。
- 正式发布路径固定只读扩展 + Native Messaging + macOS 可信输入（`standard`），禁止 CDP、DOM 写入、验证码绕过和提交后盲重试。诊断模式仅在用户显式开启会话级 CDP 开关（默认关闭、不持久化）后对指定 `tab_id` 临时使用 `chrome.debugger`；新增 `debugger` 权限但不加 `scripting` 或 `<all_urls>`。

## 已实现模块

1. **创作与持久化**：CreativeSession、Creation、PlatformDraft、DraftRevision、Asset、PublishConfirmation、PublishTask；自动保存、revision 冲突、AI 撤销和快照复制。
2. **Claude Agent**：流式 Messages API、内置创作 Skill、`create_draft` / `get_current_draft` / `update_draft` / `set_draft_assets` / `prepare_publish`，以及 4 个基础只读平台感知工具和小红书只读数据读取/本地回复确认草稿工具。模型没有浏览器动作工具、提交工具或免确认发评/取消定时工具（取消定时与评论回复只能由桌面受控服务凭单次人工确认票据在互斥门内执行）。
3. **Avalonia 工作台**：历史、普通聊天、原地双栏、编辑/预览、封面效果、图片排序、设置、发布记录和诊断。
4. **统一 PublishNode**：对话内联与手动核对层共用同一个批次状态；一个批次对应同一作品下选中的 1..N 个平台版本确认单（单平台发布也走 N=1 批次）。确认前需通过平台内容校验（发布默认使用当前 Chrome 已登录账号，不再强制前置单独核对账号步骤），一次确认后原子锁定确认快照并按 `batch_ordinal` 顺序串行执行，支持运行中取消剩余任务、部分失败隔离与失败项汇总重试；提交结果不确定（CommitAttempted）的版本重试前必须经用户显式确认已在平台核对。
5. **发布运行时**：纯适配器、全局串行 Runner、fresh observation、hit-test、Native Messaging、macOS 输入、小红书完整状态机和 Twitter（X）图文/纯文字状态机。
6. **平台感知与诊断底座**：L0 通用浏览器原语信封与命名原语（`IBrowserPrimitiveTransport`）、L1 `IPlatformSensingProvider` / `IPlatformSelectorSource` / `IPlatformSensingService`（唯一判定接缝，`PlatformRegistry` 启动校验 selector 键单一来源），L2 模型基础 4 个只读工具与扩展只读查询工具及诊断页「平台感知与扩展体检」「原子原语实验室」。诊断动作在服务端强制 CDP 开关、真实 URL 确认与保护提交目标拦截；`evaluate` 另需「允许开发者 JS」与单次确认 token。
7. **自动化测试**：Agent、SQLite、发布确认、Runner、小红书离线观察、Native frames、Avalonia ViewModel 与 Headless UI。

## Architectural invariants

1. 适配器只返回动作，不访问 OS、Chrome、剪贴板或 Native Messaging API。
2. 只有 Runner 执行动作，OS 输入任务全局串行。
3. 元素目标来自最新只读观察，不使用硬编码屏幕坐标。
4. committing action 已尝试前即增量落库 `commit_attempted=1`；已尝试后取消、失败或超时进入 NeedsHuman，绝不自动重试；崩溃恢复将中断任务保守置为 `commit_attempted=1` 且需人工核对后才可重试；用户核对页面并明确勾选确认后可再次发起确认。
5. AI 只修改已确认 revision 的指定平台版本（多版本未指明时返回歧义错误），不参与发布执行，也不能确认发布；AI 只能调用 `prepare_publish` 生成批次待确认卡。
6. 锁定与只读以单个平台版本（PlatformDraft）为粒度：只有明确成功的已提交快照将该平台版本置为只读，不锁定同作品其他平台版本；普通失败、取消或待核对任务完成后该平台版本恢复可编辑和手动重试。平台已成功但本地归档失败（RecordFailed）保持锁定并禁止重试。
7. 普通对话不创建空作品；UI 不通过自然语言解析猜测 DraftCreated。

## Acceptance gates

`make check` 必须通过。另需分别记录：

- 真实 Claude 的讨论 → 生成 → 改稿 → 停止 → 重启恢复。
- 真实 Chrome 本地 fixture 的上传、提交、取消和焦点丢失。
- 浏览器组件安装、权限和断线恢复。
- 真实小红书手动授权发布；未执行前标记“真实发布待验收”。
- 签名、公证和安装包 smoke test；未执行前不得声称 release 已验收。
