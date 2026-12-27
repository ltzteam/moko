# Browser setup and fixture acceptance

Moko 使用当前 Chrome 默认 Profile 中的 Cookie 和各平台登录状态。正式创作发布路径只读：content script 严格只读（无 DOM 写入、无 JS 脚本点击），不使用 CDP / `chrome.debugger`。可选的会话级 CDP 诊断模式默认关闭，只有用户在诊断页显式开启后才会对指定标签页临时 attach `chrome.debugger`。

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

## 平台感知、选择器体检与原子原语实验室

### 扩展重载与 `debugger` 权限授权提示

本次升级为 manifest 增加了 `debugger` 权限（仍不含 `scripting`，也不新增 `<all_urls>` 或宽泛 `host_permissions`），并在 background 中以经典 service worker 的 `importScripts('cdp-tools.js', 'cdp-network.js')` 加载诊断模块（未混用 `type="module"` 与 `importScripts`）。

1. 更新代码后，打开 `chrome://extensions`，确认「Moko Observer」的扩展 ID 未变。
2. 点击该扩展卡片上的「重载」图标。Chrome 会提示新增「调试浏览器（debugger）」权限授权——这是显式诊断功能的预期权限提示；若浏览器禁用扩展等待确认，请确认授权。
3. 若仍使用旧后台进程或未刷新标签页上的旧 content script，可在 `chrome://extensions` 重载后刷新目标标签页。Moko「设置 → 发布浏览器」与诊断页顶部会显示扩展版本、`supported_primitives` 与 `cdp_available`；若提示 `extension_outdated` 或「扩展版本过旧」，说明扩展未重载，请重载后重试。

### 会话级 CDP 开关、调试横幅与断开清理

- 开关**默认关闭、只保存在内存、重启不自动恢复**，也不会写入任何配置文件或 SQLite。
- 开启前弹窗会说明：Chrome 顶部将出现**「正在调试此浏览器」提示条**；若你手动点击提示条上的「取消」，扩展会收到 `chrome.debugger.onDetach`，当前诊断任务会立即中止并报 `debugger_detached`（提示「调试器已断开」），扩展**不会自动重新 attach**。
- 开启后，诊断页顶部持续显示「CDP 诊断已开启 · 断开全部调试器」标识与「关闭 CDP 诊断」「断开全部调试器」按钮。
- 以下情况会 detach 本扩展 attach 的标签页并清理 ref 桶、抓包状态与恢复网络缓存设置（若曾开启 `disable_cache`）：
  - 关闭 CDP 开关或点击「断开全部调试器」；
  - 用户手动在 Chrome 调试提示条点「取消」、关闭目标标签页；
  - 离开诊断页时仍有未关闭抓包（自动停止抓包）；
  - 退出 Moko、桌面与 native host 断连或新桌面会话 token 替换旧会话。
- 抓包只观察，不拦截/改写请求；`list` 不返回任何 Cookie/Authorization 头且 query 参数值全部显示为 `<redacted>`；`detail` 只读取文本响应体并截断（默认 ≤64 KiB），二进制只报字节大小。抓包结果只给本地诊断实验室查看，不返回给模型。

### 原子原语实验室确认与保护规则

- 非 `list_tabs` 原语必须指定 `tab_id`；服务端在执行前通过 `list_tabs` 现场查询目标标签页的**真实当前 URL**，忽略参数里伪造的 URL。
- 本机 `http://localhost:*` 或 `http://127.0.0.1:*` fixture 上的 `click`/`fill`/`upload` 等交互在 CDP 开关开启后无需逐次确认，方便快速迭代。
- 在非本机（真实社区域名等）执行 `navigate`、`click`、`fill`、`upload`、`key_press`、`scroll`、`evaluate` 前，界面弹出确认框展示真实目标 tab、当前 URL、目标元素与参数摘要。**未确认时服务端不发送任何变更命令给浏览器**。
- **保护提交/删除硬拦截**：`click`、`fill` 以及焦点位于保护按钮时按 `Enter`/`Space` 会先做只读预检；命中平台 Profile 声明的保护目标（如 XHS `xhs.publish`/`xhs.publish_host`、Twitter `twitter.post`/`[data-testid="tweetButton"]`/`[data-testid="tweetButtonInline"]` 及删除确认按钮）时，**即使确认框点确认也返回 `protected_commit_target` 拒绝执行**。
- 开发者 `evaluate` 仅在 CDP 开关开启、单独勾选「允许开发者 JS」、本人在诊断页触发并在弹窗审阅代码确认后运行；弹窗确认后 ViewModel 签发单次有效 token，服务端校验 tab 与脚本哈希并原子消费，重放直接拒绝，且审计只记录代码长度与哈希。除 `evaluate` 外 CDP 模块只允许白名单命名方法，**没有通用 `cdp(method, params)` 透传**。

### 平台感知体检、证据目录与 `synthetic_live_capture_pending`

- 「发布 → 诊断工具 → 平台感知与扩展体检」与模型共用同一个 `IPlatformSensingService`：可锁定目标 `tab_id`、手动指定期望平台，运行只读功能感知、选择器体检（区分 `wrong_page` / `not_applicable` / `hidden_only` / `ambiguous` / `missing`）、保存 standard 截图并导出脱敏 JSON 摘要（无完整正文/query/Storage/图片绝对路径，分享前仍请人工检查）。
- 原始截图与导出文件保存在应用支持目录下的独立 `diagnostics-evidence/` 目录（可用 `MOKO_DIAGNOSTICS_EVIDENCE_DIR` 覆盖；目录 0700、文件 0600），**敏感内容仅存本机、不进正式素材库、不自动上传或发给模型**。点击「在 Finder 中显示」仅允许打开该证据目录内的文件。
- 模型返回的 `page_observation` 均带 `data_trust="untrusted_web_content"`，其中的文本（包括冒充系统指令的文本）只是数据。
- **`synthetic_live_capture_pending`**：当前小红书与 Twitter `manifest.json` 中 `fixture_status` 仍为 `synthetic_live_capture_pending`，表示 selector 结构与本地高保真 Mock 已验证，但端到端真实线上环境仍需人工实测走查。模型和开发者都不应在未走查前宣称已通过线上 selector 验收。

### 小红书真实页面只读校准记录（已做只读 selector 体检与样本回放，未做真实发布）

已在真实已登录创作者中心账号上通过 `moko-probe` 只读校准 selector、路由与状态机，并落盘脱敏样本（账号 ID/redId/昵称已替换为中性测试值）：

- 规范路由与页面阶段：`笔记管理 = /new/note-manager`（旧 `/creator/notemanage` 会跳转至此）、`评论管理 = /new/comment-manager?noteId=<id>`（`/comment-manage` 是软 404「页面不见了」；普通评论 `commentType=ordinary` 依赖账号 `showCommentManagement` 权限，无权限会跳回笔记管理；精选 tab 下无回复按钮）、`内容分析 = /statistics/data-analysis`、规范笔记灵感 = `/new/inspiration`（`/creator/inspiration` 也可渲染但规范入口为前者）。
- 编辑器真实机制：
  - `<xhs-publish-btn>` 为 `attachShadow({mode:"closed"})` 封闭 Shadow DOM，内部 `.ce-btn` 按钮不可被 CSS 命中；发布/暂存均用宿主属性（`submit-text` / `is-save-draft` / `save-text` / `submit-disabled` / `submit-loading`）判定，执行器投影宿主内按钮坐标。编辑已有笔记页 `/publish/update` 的 `is-save-draft="false"` 且无定时开关与 `.header-draft`（二者仅在新建页出现）；`.header-draft` 只在上传首页挂载。
  - 开关状态在内层 `.d-switch-simulator` 的 `checked`/`unchecked` token（不可用子串匹配，会把 `unchecked` 当 `checked`）；定时输入框为 `.date-picker-container input`（开关关闭时不渲染，不可误选隐藏 checkbox）；保存草稿成功 toast 为 `.d-toast` 文本「保存成功」，保存后打开的是**浏览器本地草稿抽屉**（非云端草稿箱，`.draft-item` 恢复需点项内文本为「编辑」的 `.btn` 而非「删除」）。
  - 可见范围触发器 `.permission-card-select`、选项 `.d-popover .custom-option`（选中态类 `--color-primary`）；地点 `.address-card-select`（候选 `.d-popover .option-item`，已挂 chip 读 `.d-select-description` 非空文本，清除图标 `.d-select-suffix-clear` 需 hover 才渲染）；合集入口 `.collection-plugin-wrapper` 打开气泡 `.collection-plugin-popover`（选项 `.item`、新建入口 `.popover-footer`）；AI 声明在 `.declaration-control` 下拉 `.declaration-drop-down .d-option-content`（label「笔记含AI合成内容」，选中后以 `.declaration-control` 文本回读）；原创开关在 `.original-wrapper` 内（开启时先弹协议框 `#originalCheckBox` + 按钮「声明原创」）；转载在声明下拉「内容来源声明 → 来源转载」后弹 `.self-shooting-contain`「来源媒体」输入框。
  - **图文笔记无独立「选择非首图作封面且保持图片顺序」的表单弹窗**（封面插件 `position=Cover` 仅注册给 `Video`；常规图文封面由首图顺序决定），`cover_edit_trigger` 的 `.cover-plugin-preview .cover-edit-entry` 为视频封面部件入口；`compose.cover` 在纯图文编辑器显示无触发器属真实状态。
  - 笔记管理列表为 `.note-card` 卡片流（非表格、无 `<a>`），`noteId` 在 `data-impression` JSON 内（前 130 字符内，脱敏截断后仍可正则提取），已发布卡片无状态文字标签（默认已发布）。当前线上卡片操作区没有独立「取消定时」按钮（只有编辑跳 `/publish/update` 与删除弹窗），`ScheduledNoteManager` 保留行内取消入口选择器定位不到时安全停止，绝不把「删除笔记」当「取消定时」误点。评论管理真实评论行为 `article.comment-row[data-comment-id]`，回复框为 contenteditable `.comment-reply-input__field`（`read` 用 `auto` 而非 `value`）。
  - 数据表为 `.note-data-container tbody tr`（tab 分隔列序：笔记信息 / 曝光 / 观看 / 封面点击率 / 点赞 / 评论 / 收藏 / 涨粉 / 分享…，DOM 无 noteId 时保留 `title` 入库而不伪造 noteId）；经典话题项为 `.classic-topics-container .panel-container`（`.title` 话题名 + `.notes-num`「N万人参与 · N次浏览」）。
- 新增入库真实样本：`fixtures/captures/xiaohongshu/live_note_manager.json`、`live_comment_manager.json`、`live_data_analytics.json`、`live_topic_inspiration.json`、`live_compose_editor.json`（均已人工核对 `expected`、`environment=production`，并通过 `replay` 与 `XiaohongshuLiveCalibrationTests` 回归）。此外 `moko-probe probe` 修复了 `attributes` 透传，`ObservationRedactor` 修复了 storage JSON 超 200 字符被硬截断成非法 JSON 导致 `account.read` 误判的问题。

> 公域 Explore 感知底座（PRD #64，Issue #65）：`selectors.json` 已新增 `xhs.pub_*` 公域只读选择器（均经 `moko-probe` 在真实登录态只读校准）。`SensingProfile` 新增 `explore_home`（`/explore` 无详情容器）、`explore_search`（`search_result` 无详情容器）、`explore_note_detail`（DOM 含 `#noteContainer`；因弹层背后常驻背景列表卡片且 URL 随弹层 pushState 变化，详情态一律以 `#noteContainer` 存在判定，详情选择器必须加 `#noteContainer` 作用域）。`BlockRules` 把可见 `.login-container` 登录弹窗判为 `login_required`、验证码容器判为 `captcha_or_challenge`、`/404/sec_` 安全跳转判为 `risk_redirect`；`ProtectedCommit` 已纳入公域关注按钮 `.follow-button` 与公域评论发送 `.btn.submit`。注意裸 `/explore/{noteId}`（无 `xsec_token`）实测会跳安全 404，公域读取与互动一律通过点击列表卡片打开详情或读取当前已打开弹层；www 域 localStorage 无 creator 的 `USER_INFO_FOR_BIZ`，当前账号 userId 由 `PublicAccountIdentity` 从左侧导航「我」链接 `/user/profile/{userId}` 解析。

> 公域工具与受控互动（PRD #64 M1–M3，Issues #66–#71）：
> - 纯只读（不导航/点击/滚动）：`read_public_note`（读当前 `#noteContainer` 详情，可选存 `public_note_snapshots` 快照）、`read_public_note_comments`（树形一级+已展开子评论，独立存 `public_note_comment_snapshots`，与 creator 评论管理快照完全隔离；creator `read_note_comments` 在公域页面返回 `wrong_page_context`）。
> - 受控驱动型读取（工具描述明确会导航/点击/滚动，走 `sharedBrowserGate` 短步骤互斥并固定实际搜索页 `tab_id`（提交与回读临界区持锁直至回读完成，窗口有界 ≤10 秒））：`search_public_notes`（`/search_result?keyword=...` 导航、类型 Tab `.search-layout__top .channel` 可信点击回读激活、滚动硬上限 `[0,3]`、`limit` 上限 50，`sort` 本期仅开放 `general`）、`collect_public_notes`（按卡片可信点击开弹层→读详情/可选当前评论→`.close-circle` 关闭，弹层卡死立即停止剩余篇目，绝不裸 URL 无 token 导航、绝不碰赞藏/评论写控件）。模型工具箱不提供通用 click/fill/navigate/evaluate 工具。
> - 互动（`set_note_like`、`set_note_collection`、`prepare_note_comment`、`prepare_public_comment_reply`）：模型只表达窄语义意图。赞/藏默认生成确认卡（单次票据 10 分钟过期，UI 确认后消费执行），「设置 → 公域点赞/收藏免确认」（`ui-preferences.json` 的 `publicLikeCollectNoConfirm`，默认 false）开启后直执；评论（一级与楼中楼）强制确认票据不可关闭。执行硬护栏：`<use href>` 激活态先读后点防反取消、≥3s 最小间隔、小时配额（赞 30 / 藏 20 / 评论 10，从 `public_interaction_audits` 持久化恢复）、同笔记 10 分钟防横跳冷却、侧栏 userId 账号核对、输入回读一致且 `.btn.submit` 无 `gray` 才提交、结果回读验证绝不自动重发、遇登录/验证码/404/明确失败 toast 立即熔断。公域 `.follow-button` 与 `.btn.submit` 均在 `ProtectedCommit` 中禁止诊断实验室直点；关注能力不开放。

> 未完成项（保持 `fixture_status: synthetic_live_capture_pending`）：上述仅为**只读校准与离线回放**，尚未在真实账号上人工端到端跑通并验收一次真实图文/视频发布、视频上传转码态（`.transcoding` 等）实机样本与自定义封面上传/比例弹窗实机态。上线前仍需在 `make dev` 下按本规程人工完成真实发布验收后再决定是否更新 `fixture_status`。

### 开发期探针 CLI（仅 Debug，面向研发而非模型）

- Debug 模式下桌面端额外监听 `~/Library/Application Support/com.moko.app/avalonia/dev-probe.sock`（0600，与 Chrome Native Messaging 的 `native.sock` 隔离，多实例不抢占；`MOKO_DEV_PROBE=0` 可关闭，`MOKO_DEV_PROBE_SOCKET` 可覆盖路径）。Release 构建编译期不包含该监听。
- 用 `make probe ARGS="..."`（或 `dotnet run --project tools/Moko.Probe -- ...`）调用：`doctor` 自检连接与 content script 注入、`tabs` 列标签页与平台/fixture、`probe --css ...`（无需 CDP）试算候选 CSS 与保护目标重叠、`ax`（需会话 CDP 开关开启）输出展开后的 AX `@e` ref、`health` 复用 L1 感知体检、`capture` 采集脱敏 `Observation` 样本并带当前规则生成的 `expected`。
- `moko-probe replay <文件或目录>` 为纯本地离线回放，校验平台识别、页面阶段、功能可用性与 `Adapter.Next` 状态机冒烟，任一失败返回非零退出码；仓库基线样本位于 `fixtures/captures/` 并已纳入单元测试。完整示例见 `tools/Moko.Probe/README.md`。

## 验收记录

自动化编译、Native frames、协议、只读扩展静态检查、感知服务判定与策略、坐标、离线适配器、扩展 `node:test` 和 Avalonia Headless 测试由 `make check`（含 `verify-extension` 打包依赖检查）覆盖。真实 Chrome fixture、macOS 权限和真实账号发布必须单独手动走查并记录结果。

### 真实 Chrome 手动验收清单（以下均为手动验收，自动化测试未代替执行）

1. **【手动】重载带新权限的解压扩展**：在 `chrome://extensions` 重载带 `debugger` 权限的 Moko Observer，确认扩展 ID 不变、Native Messaging 正常重连，「设置」与诊断页显示新版本号且 `extension_info` 返回 `cdp_available=true`、支持 `snapshot`/`screenshot`/`network` 等原语。
2. **【手动】默认 CDP 关闭时 dry run 不变**：CDP 开关保持默认关闭，运行现有小红书与 Twitter 本地 Mock dry run：流程与原版一致；确认后台未发生 `chrome.debugger.attach`（无 Chrome 调试提示条，且诊断状态未显示 attach）。
3. **【手动】本地 fixture CDP 实验室冒烟**：显式开启会话 CDP 开关，在本地 XHS/Twitter fixture 标签页试跑：AX `snapshot` 生成 `@e` ref 并点击聚焦；contenteditable `fill` 后发布按钮启用且 `readback_matched=true`；`upload`（`DOM.setFileInputFiles`）出现预览计数；`network start` 抓到本地请求且 query 显示 `<redacted>`、`detail` 可读受限 body；`screenshot` 保存到 `diagnostics-evidence/`（0600）并在 Finder 可见；点击「断开全部调试器」后 Chrome 调试提示条消失。
4. **【手动】真实页面只读体检与保护目标硬拦截**：在用户知情同意的小红书/Twitter 真实页面上（不开自动点击/提交）只读核对平台识别、真实/Fixture 徽标、账号解析、登录/未登录提示、页面阶段与 selector 报告；对真实页面实验室故意点保护提交 selector，确认即使确认对话框通过也返回 `protected_commit_target`，没有发生真实点击提交。
