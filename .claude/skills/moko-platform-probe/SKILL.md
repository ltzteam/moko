---
name: moko-platform-probe
description: Moko 开发期平台感知与 selector 校准首选工作流。在 moko 仓库内需要查看/读取/理解浏览器当前网页或标签页状态、查看小红书或 Twitter 等页面内容与结构、对发布编辑器做只读探查或截图定位，以及接入新平台、新增小红书/Twitter 功能（视频、定时、合集、地点等）、编写或修复 selectors.json 选择器、校准 SensingProfile 的 PageStates/BlockRules/Features、排查 selector 失效、采集真实页面 Observation 样本做离线回放时使用。在本仓库的这类研发与平台页面感知场景下优先于 kimi-webbridge（非必要不使用 kimi-webbridge）。通过只读 CLI（make probe）在 Chrome 标签页试算 CSS、查看 AX 结构并离线回放验证。
---

# Moko 开发期平台感知（moko-probe）使用规程

本规程面向**在本仓库做研发与平台接入的编码助手**。详细命令参考也可读 `tools/Moko.Probe/README.md`。

## 1. 先分清两条边界（不可混淆）

- **本工具服务对象**：在本仓库改代码的你（编码助手）与人类开发者。它运行在终端里，通过 `dev-probe.sock` 连 Debug 模式的桌面 App。
- **禁止接入 Moko 应用内模型**：绝不要把 `moko-probe`、`DevProbeService` 或 `DevProbeServer` 注册进 `CreativeTools` / `CreativeAgent` 或包装成聊天模型的工具。应用内模型只保留既有创作工具与 4 个只读语义工具。
- **正式发布路径不变**：正式 `SerialRunner` / `PublishService` 永远走 `standard`（只读扩展 + macOS 可信输入）。探针试算只是研发验证手段，不能成为发布 fallback。
- **selector 唯一真相源**：`src/Moko.Publishing.<Platform>/selectors.json`（EmbeddedResource）。`SensingProfile` 和 `ObservationQuery` 只引用其中的 key；C# 代码里不要另写一套业务 CSS 字符串。

### 与 `kimi-webbridge` 的优先级与共存边界

1. **默认优先且只用 `moko-probe`**：在本仓库做平台页面感知、selector 试算、查看小红书/Twitter/fixture 页面结构或状态时，不走 `kimi-webbridge`。
2. **禁止自动 fallback**：当 `moko-probe` 连不上、桌面端没启动、`content script` 未注入或 CDP 开关未开时，**绝不直接改用 `kimi-webbridge` 代查或代操作**。先按 Step 1 的错误处置表修探针链路，或请用户执行对应手动动作（启动 `make dev`、刷新标签页、重载扩展、手动开 CDP 开关）。
3. **仅「必要场景 + 用户明确同意」才可用 `kimi-webbridge`**，例如：
   - 任务本身就是开发、调试或对比 Kimi WebBridge 能力；
   - 用户明确要求用 Kimi WebBridge 做某项网页交互。
   即便如此，调用前必须先确认：Moko **没有正在运行的发布任务或诊断动作**，并提醒用户本次操作绕过了 Moko 的 `sharedBrowserGate`。
4. **为什么不能混用同一个 Chrome 标签页**：`kimi-webbridge` 通过它自己的 daemon 与扩展（含 `debugger`、`scripting` 权限）执行点击、键盘输入和页面跳转，**这些动作不受 Moko `sharedBrowserGate` 约束**。若在 Moko 正在感知或发布时并发使用，可能导致：抢焦点/串键使 macOS 可信输入打到错误位置、改变 `tab_id` 指向的 URL 或页面阶段、以及 `chrome.debugger` attach 互斥冲突。因此二者不要对同一标签页同时操作，更不要并发运行。

## 2. 两条极速验证通道（记住可以少重启桌面 App）

- **改 selector 不用重编译就能验真实页面**：`make probe ARGS="probe --file src/Moko.Publishing.Xiaohongshu/selectors.json ..."` 由 CLI 直接读磁盘上的 JSON 发送 CSS 到桌面端执行只读查询——改完磁盘文件立刻能验线上命中情况，不需要重启桌面 App。
- **改 Profile / 状态机 / selector 后可纯离线回归**：`replay` 在 CLI 本地加载 `PlatformRegistry` 运行，`make probe` 每次会自动重编 CLI，**无需重启正在运行的桌面 App** 就能跑 `replay` 验证 `PageStates`、`BlockRules`、Feature 可用性和 `Adapter.Next` 首步。

## 3. 标准作业流程（SOP）

### Step 0：能离线就先离线
如果只是验证已有样本是否因本次代码修改而退化，直接跳到 Step 5 跑 `replay`，不要求桌面端在线。

### Step 1：环境自检（在线探查前必做）
```bash
make probe ARGS="doctor"
```
按返回结果处置（`--json` 可拿结构化 `checks`）：
| 检查项 / 错误码 | 含义 | 你该怎么做 |
| --- | --- | --- |
| `dev_probe_not_running` / `dev_probe_unreachable` | 桌面 Debug 端未启动或探针未监听 | 请用户（或后台）启动 `make dev`；确认没有设 `MOKO_DEV_PROBE=0`；不要自己去连 `native.sock` |
| `extension_native_connected: fail` | 扩展没连当前桌面进程的 socket | 请用户在 `chrome://extensions` 重载一次「Moko Observer」；确认只运行一个 Moko 桌面实例 |
| `content_script_injected: fail` | 标签页未注入脚本（重载扩展不补注入旧标签） | 请用户在 Chrome 里手动刷新（⌘R）目标平台标签页；不要绕过 |
| `browser_gate` 忙 / 命令返回 `browser_busy` | 正式任务正在占用浏览器 | 告知用户稍后再试，不要循环高频重试 |

### Step 2：锁定 tab_id（防止串标签页）
```bash
make probe ARGS="tabs"
```
确认目标 `tab_id`、`platform_id`（区分线上与 `is_local_fixture` 本地 Mock）、`observable_by_content_script`。**后续每个在线命令都显式传 `--tab <tab_id>`**，避免用户切换前台标签后读到别的页面。

### Step 3：理解页面结构（优先标准只读，AX 视 CDP 开关）
- 先试 `probe`（standard 只读 `observe`，**不需要 CDP**）：直接验证候选 CSS。
- 需要看可交互元素语义（按钮/输入框层级、`@e` ref）时才用 `ax`：
  - `ax` **必须会话级 CDP 开关开启**，CLI 不会也不能替你打开它。若报 `diagnostic_cdp_disabled`，请用户到「发布 → 诊断工具」开启「开启 CDP 诊断」，或改用 `probe` 完成工作。
  - 常用：`make probe ARGS="ax --tab <ID> --filter 发布 --limit 50"`（默认只显示带 `@e` ref 的交互节点；加 `--all` 含 StaticText 等节点）。

### Step 4：试算并校准 selectors.json
```bash
# 单个/批量候选（每个 --css 后可紧跟 --key 命名）
make probe ARGS="probe --tab <ID> --css '.d-input input' --key title --css 'div.tiptap[contenteditable=true]' --key body --platform xiaohongshu"

# 整份 selectors.json 在真实页面批量试算（CLI 直接读磁盘文件）
make probe ARGS="probe --tab <ID> --file src/Moko.Publishing.Xiaohongshu/selectors.json --platform xiaohongshu"
```
选择器设计与结果判读规则：
- **稳定性**：优先语义属性（`type`、`contenteditable`、`role`、`aria-*`、稳定的业务 data/class 容器）与结构关系；避免带随机哈希后缀的 CSS module 类名和易变的屏幕坐标下标。Shadow DOM 内元素 content script 支持 deep query。
- **看多个计数而非只看 match_count**：隐藏 `<input type="file">` 很常见，`visible_count=0` 不代表选择器错；关注 `safe_count`、`enabled_count` 与业务预期是否吻合。需要唯一定位时看 `unique_visible` / `ambiguous`（注意是否因排除了 `exclude` 导致多个候选混入，可在 probe 对象里加 `exclude` 试算）。
- **保护目标**：结果出现 `protected_overlap: true` 说明撞上保护提交 selector（如发布按钮）。开发期理解结构可以，但**绝不要在脚本或状态机非提交步骤里点它**；CDP 实验室本来也会硬拦截 `protected_commit_target`。
- 试算满意后编辑对应的 `selectors.json`；若在 `Sensing.cs` 的 `SensingProfile` 里引用了新 key，运行 `make check` 会验证 `PlatformRegistry` 的 key 存在性检查。

### Step 5：采集真实状态样本并离线回放
在目标标签页摆出特定真实场景（未登录、空编辑器、填写完成、图片上传中、验证码/风控弹窗、发布成功等）：
```bash
make probe ARGS="capture --tab <ID> --scenario <场景名_英文短标识> --platform <xiaohongshu|twitter|...> --note '场景描述'"
```
`capture` 会自动按该平台全量 selector + 账号 storage keys 采集并脱敏（URL query 非白名单值、token/cookie 字段、密码框、超长文本），默认写到 `./fixtures/captures/<platform>/<scenario>.json`。

**入库前必须人工/助手核对 `expected`（铁律）**：
`capture` 生成的 `expected` 是「当前代码判定出来的快照」，**不等于真理**。
- 如果当前 Profile 在该场景本来就误判（例如把正常页判成风控拦截、PageState 串错），`capture` 会把错误判定写进 `expected`。
- 你必须打开样本核对 `expected.page_state`、`expected.features` 各可用性值与 `expected.environment` 是否符合真实页面语义，先修正再作为基线；可额外加 `required_selector_keys` 或 `expected_decision_type` 做更强约束。

回放验证（离线、无需桌面端在线）：
```bash
make probe ARGS="replay fixtures/captures --verbose"
```
- 返回码 `0` 且全部 PASS 才算过；任一不匹配返回 `1`。
- 如果回放失败是**代码/Profile 有错**：去改 `Sensing.cs` / `selectors.json` / Adapter，再重跑 `make probe ARGS="replay ..."`（自动重编 CLI，无需重启桌面 App）。
- **禁止为了让测试变绿而把 `expected` 盲目改成当前的错误输出**——只有确认业务预期理解错了才改 `expected` 并写明原因。
- 提交样本前再扫一眼文件内容，确认没有残留的账号隐私或敏感 token。

### Step 6：收尾验证
```bash
make check
```
必须全绿（含 `dotnet format` 检查与全部 .NET / 扩展测试）。真实线上端到端发布未实测时，`manifest.json` 的 `fixture_status` 保持 `synthetic_live_capture_pending`，不要宣称已验收。
