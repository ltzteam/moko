# Development plan

## Product boundary

当前版本是 .NET 10 / Avalonia 桌面端，优先完成 macOS 小红书图文创作与可靠发布。

- 普通对话和创作作品分离；真实 DraftCreated 事件才展开双栏创作页。
- 一份 Creation 对应一个目标平台的草稿（小红书或 Twitter），每个会话绑定一个平台。
- 本地 SQLite、素材、版本和审计证据；无云账号和旧数据迁移。
- 一个 Chrome 默认 Profile 和一个当前小红书账号，即时发布。
- 浏览器扩展只读，Native Messaging 传输观察，macOS 执行输入；禁止 CDP、DOM 写入、验证码绕过和提交后盲重试。

## 已实现模块

1. **创作与持久化**：CreativeSession、Creation、PlatformDraft、DraftRevision、Asset、PublishConfirmation、PublishTask；自动保存、revision 冲突、AI 撤销和快照复制。
2. **Claude Agent**：流式 Messages API、内置创作 Skill、`create_draft` / `get_current_draft` / `update_draft` / `set_draft_assets` / `prepare_publish`。模型没有提交工具。
3. **Avalonia 工作台**：历史、普通聊天、原地双栏、编辑/预览、封面效果、图片排序、设置、发布记录和诊断。
4. **统一 PublishNode**：对话内联与手动核对层共用状态；无需浏览器预检，用户明确确认后执行，支持从同一任务的已上传图片和话题进度续跑，仅明确成功后锁定；平台已成功但本地归档失败时禁止重试。
5. **发布运行时**：纯适配器、全局串行 Runner、fresh observation、hit-test、Native Messaging、macOS 输入、小红书完整状态机和 Twitter（X）图文/纯文字状态机。
6. **自动化测试**：Agent、SQLite、发布确认、Runner、小红书离线观察、Native frames、Avalonia ViewModel 与 Headless UI。

## Architectural invariants

1. 适配器只返回动作，不访问 OS、Chrome、剪贴板或 Native Messaging API。
2. 只有 Runner 执行动作，OS 输入任务全局串行。
3. 元素目标来自最新只读观察，不使用硬编码屏幕坐标。
4. committing action 已尝试后，取消、失败或超时都让任务进入 NeedsHuman，绝不自动重试；用户核对页面后可以明确再次确认发布。
5. AI 只修改已确认 revision 的草稿，不参与发布执行，也不能确认发布。
6. 只有明确成功的已提交快照只读；普通失败、取消或待核对任务完成后，草稿恢复可编辑和手动重试。平台已成功但本地归档失败（RecordFailed）保持锁定并禁止重试。
7. 普通对话不创建空作品；UI 不通过自然语言解析猜测 DraftCreated。

## Acceptance gates

`make check` 必须通过。另需分别记录：

- 真实 Claude 的讨论 → 生成 → 改稿 → 停止 → 重启恢复。
- 真实 Chrome 本地 fixture 的上传、提交、取消和焦点丢失。
- 浏览器组件安装、权限和断线恢复。
- 真实小红书手动授权发布；未执行前标记“真实发布待验收”。
- 签名、公证和安装包 smoke test；未执行前不得声称 release 已验收。
