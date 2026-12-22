# UI 改进端到端走查与评审报告（2026-12-22）

对应 GitHub issues #1–#10（参考 Paseo 设计重做创作与发布工作台）。本文件记录**自动化验证证据、真机渲染走查结果、走查与双轴评审中发现并修复的问题，以及仍需人工完成的 HIL 验收项**。

> 说明：仓库为公开仓库。为避免泄露本机真实草稿内容，本报告内附截图全部来自**纯合成演示数据**（临时数据库与合成色块图片）。走查过程中也曾在隔离数据库副本上观察过真实历史数据（只读副本，未修改正式数据库）。

## 一、Issue 与 Commit 对照

每个 issue 对应一个独立 commit（均在本地 `main` 分支，基线为 `40cb9c4`）：

| Issue | Commit | 说明 | 标签 |
|---|---|---|---|
| #1 | `9733699` | PublishNode 弹窗提升到窗口级、固定底部按钮栏、Esc/遮罩关闭、Busy 关闭保护、提交警告修正 | AFK |
| #2 | `c6b4953` | 笔记画布横向溢出修复、单层滚动、AI 生成期防覆盖编辑与配图实例复用、只读/撤销状态修正 | AFK |
| #3 | `e122130` | 显式“连接 Chrome 并核对账号”按钮预检、未核对目标禁止提交、失败引导跳设置 | HIL（真实账号待验） |
| #4 | `bd33a27` | Enter/Shift+Enter 键盘流、Cmd 快捷键、用户右对齐气泡与 Markdown 渲染、自动滚动、失败重试与语义错误条 | AFK |
| #5 | `212638f` | 侧栏选中态、状态色徽章、会话重命名与归档（SQLite 幂等迁移）、侧栏收起 | AFK |
| #6 | `bf2583c` | 发布记录筛选口径清晰化、状态去重、单行工具带、窄窗口响应式列宽、Headless 加载真实主题 | AFK |
| #7 | `71ec585` | 设置图标左对齐、真实连接状态灯、API Key 显隐、保存失败保留输入、独立成功/失败反馈 | AFK |
| #8 | `1de4ae7` | 聊天参考图与笔记配图通道分离、附件缩略图 Chip 与单个移除、拖放与剪贴板贴图 | AFK |
| #9 | `d8e3cbd` | 参考 Paseo 的统一左侧导航外壳、浅/深双主题 Token、中性主按钮与状态色、矢量图标、外观切换与持久化 | HIL（视觉终审待验） |
| #10 | 本次提交 | 全链路自动化走查、双轴评审（Standards + Spec）修复、可重复执行的尺寸×主题布局矩阵、验证报告 | HIL（真实环境联调待验） |

## 二、自动化验证结果

执行 `make check` 全部通过：

- `dotnet format --verify-no-changes`：通过。
- 解决方案构建：**0 警告、0 错误**。
- .NET 测试（含 Avalonia Headless）：**142 个全部通过**。`TestApp` 已改为加载正式的 `ThemeTokens` 与 `Theme.axaml`，布局与样式断言在真实主题下执行。
- 扩展 Node 测试：**13 个全部通过**（含只读约束、选择器契约与小红书 Mock 场景驱动）。

新增的关键自动化测试：

- `PublishNodeModalTests`：960×640 最小窗口弹窗按钮完整可见、遮罩拦截顶部导航、Esc 关闭、Busy 时所有关闭入口禁用、`CommitAttempted` 警告条件。
- `NoteCanvasEditorTests`：960×640 / 1440×900 及收起助手下输入框不超出可视区、正文无内层滚动条、Busy 编辑锁定、远端更新不覆盖本地未保存输入、配图 ViewModel 与 Bitmap 实例复用。
- `PublishTargetPrecheckTests` / `ReviewRegressionTests`：目标预检通过、失败、去设置跳转、外部修改草稿导致确认单过期后自动恢复并重核对。
- `ConversationUxTests`：Enter/Shift+Enter 分流、⌘L 聚焦、自动滚动跟随与“回到底部”、失败重试不重复插入用户消息、Markdown 渲染无原始标记。
- `SessionSidebarTests`：旧数据库缺列迁移、重命名不被草稿更新覆盖、归档不删除发布快照与审计、当前会话归档确认守卫。
- `AttachmentSeparationTests`：有草稿时聊天图片不进发布配图、Chip 单个移除、文档 3 份上限、拖放类型过滤与剪贴板图片链路。
- `EndToEndWalkthroughTests`（#10 新增）：AI 工具建带图草稿 → 手动改稿 → 打开发布核对 → 显式目标预检 → 模拟“需人工核对”结果 → 历史自动刷新与重试入口；诊断页 Mock 场景与 Busy 状态。
- `ShellThemeTests`：浅/深主题 token 字典与 DynamicResource 实时切换，以及 **`960×640` / `1440×900` × `Light` / `Dark` × 创作/发布/设置** 的可重复执行布局矩阵（断言所有可见卡片右边缘不超出窗口）。

## 三、走查与双轴评审中发现并已修复的问题

在真实 macOS 渲染走查、全链路测试与 `/review` 双轴评审（Standards + Spec 两个独立子代理）中，额外发现并修复了以下问题（随 #10 收口提交）：

1. **`CreativeTools` 带图工具调用必败**：`asset_ids` 用 `node.GetValue<Guid>()` 解析 JSON 字符串，真实模型传入字符串 ID 时抛类型转换错误导致工具拒绝（旧测试只传过空数组）。已改为显式 GUID 解析，并由带图 `create_draft` 端到端测试覆盖。
2. **AI 发起的 PublishNode 核对卡丢失**：内联卡片在视图重写时漏放，导致 AI 调 `prepare_publish` 后无界面可确认（违反 README 发布边界）。已恢复为固定在输入框上方可见的内联核对区，并有可见性回归测试。
3. **过期发布确认单恢复死锁**：外部改稿使确认单失效后重试会反复抛错。现改为预检前主动检测过期并刷新最新快照、确认失败时自动恢复；恢复过程中不会覆盖“浏览器未连接”等真实预检错误文案。
4. **主窗口三视图叠显**：`DataContext` 覆盖后同元素的 `IsVisible` 绑定错读子 VM。已改为外层容器负责 `IsVisible`、内层视图绑定 `DataContext`。
5. **若干 Avalonia 布局/主题细节**：
   - `ScrollViewer.Padding` 右侧不计入内容宽度导致设置页 960 宽度溢出、正文贴近滚动条——统一改为内部子元素 `Margin`；
   - 诊断工具左栏和窄窗口发布工具栏的换行/挤压问题；
   - TextBox 内层 `FocusAdorner` 默认蓝框去除，统一为主题 accent 聚焦边框；
   - 预览图片限高避免首屏只剩大图，封面预览比例 3:4；
   - 设置页浏览器图标误用 `DynamicResource` 引 VM 属性导致不可见，以及 `IconView` 在实例构造函数重复挂静态类事件处理器。
6. **交互细节收口**：
   - 会话行补充右键 `ContextFlyout`；会话列表按规格仅在创作页展开；配图移除改矢量图标 + ToolTip；
   - macOS 全局快捷键只认 `Cmd`，不再劫持文本框常用的 `Ctrl+N`（下移光标）；
   - `RetryMessageAsync` 不再误清用户为下一条消息准备的附件；`CreativeAgent` 用户点停止时保留当前轮已输出的局部文本；
   - 关闭或清理弹窗时取消仍处于 Pending 的确认单，避免数据库遗留脏 pending 状态。

未采纳/留作后续优化的评审建议（判断项）：

- Markdown 流式渲染增量 diff 优化：当前每个 delta 重建该条气泡块级结构，文本块规模下开销可控，为后续性能优化项。
- 会话重命名对侧边栏 `Button.Flyout` 与右键 `ContextFlyout` 双入口均可用。

## 四、合成演示走查截图

### 创作分栏（浅色）
![创作分栏浅色](screenshots/creative-split-light.png)

### 创作分栏（深色）
![创作分栏深色](screenshots/creative-split-dark.png)

### 发布前核对弹窗（浅色，未核对目标时禁用确认）
![发布核对弹窗](screenshots/publish-modal-light.png)

### 发布记录（浅色）
![发布记录](screenshots/publish-history-light.png)

### 诊断工具（浅色）
![诊断工具](screenshots/diagnostics-light.png)

## 五、尚未执行、需人工完成的 HIL 验收项

以下项目涉及用户真实浏览器进程、真实小红书账号或人类审美终审，**本次执行未做，也不会冒充已完成**：

- [ ] **#3 真实 Chrome 账号核对联调**：在浏览器扩展已连接且已登录小红书的环境下，点击“发布前检查 → 连接 Chrome 并核对账号”，确认弹窗显示与平台一致的真实昵称（该动作会激活 Chrome 并打开小红书创作页，观察这一交互是否顺手）。
- [ ] **#9 人类视觉终审**：对照上面的合成截图（或本地直接运行 `make dev` 切换外观）确认浅色/深色品牌感、圆角、间距与密度是否符合个人预期。
- [ ] **#10 浏览器组件安装与 Chrome 重启**：在设置页执行“一键安装 / 修复浏览器组件”（会弹出确认框并正常重启用户默认 Chrome），验证扩展自动重连。
- [ ] **#10 本地 Chrome fixture 与高保真 Mock 实机跑通**：执行 `make fixture`，在诊断工具里用真实 Chrome + 扩展跑通正常发布与异常场景（`make check` 中的 Node Mock 与离线状态机测试已通过，真实浏览器链路仍需在授权环境执行）。
- [ ] **#10 真实小红书发布验收**：使用专用测试内容，在人工确认无误后完成一次授权发布；**Agent 未向真实账号提交任何笔记**。

复现隔离走查时可用环境变量避免触碰正式数据：

```bash
MOKO_DATABASE_PATH=/tmp/moko-walkthrough/moko.sqlite3 \
MOKO_ASSET_ROOT=/tmp/moko-walkthrough/assets \
MOKO_NATIVE_SOCKET=/tmp/moko-walkthrough/moko.sock \
dotnet run --project apps/desktop
```
