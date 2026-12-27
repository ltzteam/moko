# Moko 开发期探针 CLI（`moko-probe`）

面向**平台/新功能接入研发过程**的命令行工具（PRD：Issue #44）。与面向最终用户聊天模型的 4 个只读工具互不相干，**不向模型暴露任何新工具**。

## 运行方式

```bash
# 推荐：用 Makefile 包装（自动 dotnet run）
make probe ARGS="doctor"
make probe ARGS="replay fixtures/captures"

# 或直接 dotnet run / 编译产物
dotnet run --project tools/Moko.Probe -- tabs
dotnet build tools/Moko.Probe -c Debug
./tools/Moko.Probe/bin/Debug/net10.0/moko-probe replay fixtures/captures --json
```

## 传输与安全边界

- **在线命令**（`doctor` / `tabs` / `ax` / `probe` / `health` / `capture`）通过本机 Unix socket `dev-probe.sock`（默认位于 `~/Library/Application Support/com.moko.app/avalonia/`，权限 `0600`）连接**桌面 App 进程**。
  - 仅 **Debug 构建**的桌面 App 启动该监听（`#if DEBUG`），Release 安装包编译期不包含此入口；设 `MOKO_DEV_PROBE=0` 可临时关闭；路径可用 `--socket` 或 `MOKO_DEV_PROBE_SOCKET` 覆盖。
  - 绝不抢占 socket：若已有存活监听进程，后启动的桌面实例返回 `AlreadyRunning`，不删文件。
  - 与 Chrome Native Messaging 使用的 `native.sock` **完全隔离**，不会跟扩展抢占 native host。
  - 所有页面读取走 `standard` 只读观察或受门禁约束的 CDP AX 快照，并共享正式发布的 `sharedBrowserGate`：发布占用浏览器时快速返回 `browser_busy`，绝不抢鼠标。
  - **不开放** `click`/`fill`/`evaluate` 等写原语；`ax` 仍需会话 CDP 诊断开关开启；`probe`/`capture`/`health`/`tabs` 无需 CDP。
- **离线命令**（`replay`）纯本地运行，不需要桌面 App 或浏览器在线。

## 常用命令与开发闭环

### 1. 环境自检与看页面

```bash
make probe ARGS="doctor"       # 扩展连接、build 版本、CDP 开关、互斥门、content script 是否已注入
make probe ARGS="tabs"         # 标签页列表 + 平台/fixture 识别 + 是否匹配注入域名
```

若 `doctor` 报 `content_script_injected` 失败：扩展重载不会往已打开的旧标签页补注入脚本，手动刷新（⌘R）目标网页标签页即可。

### 2. 试算候选 CSS selector（无需 CDP、不改 selector.json）

```bash
make probe ARGS="probe --css '.d-input input' --key title --css '.tiptap[contenteditable=true]' --key body --platform xiaohongshu"
```

也可以直接拿现有 `selectors.json` 全量对当前真实页面体检（对象里的 `key`/`selector`/`read`/`exclude` 自动沿用）：

```bash
make probe ARGS="probe --file src/Moko.Publishing.Xiaohongshu/selectors.json --platform xiaohongshu"
```

输出包含 `match_count` / `safe_count` / `visible_count` / `enabled_count` / `unique_visible` / 前 8 个样例摘要，以及 `protected_overlap`（是否撞上平台保护提交 selector）。通过 `--file` 传入的对象若带 `attributes` 数组会透传给 content script 回读指定属性（如 `class`、`placeholder`、`data-impression`）。

> 真机排障提示：
> - 单页整页导航后 Native Host 可能有几秒重连窗口，遇到 `observe_failed`（Native host 已断开）间隔 4–5 秒重试即可，勿高频连发。
> - 避免在巨型页面上用 `.container [class]` 等超宽后代选择器：全量命中元素的 `innerText` 会使 `observe` 返回体超过 Native Messaging 单帧上限并触发 Native Host 重启。请用精确类名选择器（多选 `exclude` 排除隐藏副本），并注意 `probe` 的 `visible` 仅统计当前视口内元素（视口下方控件 `visible_count` 为 0 不代表未挂载，看 `match_count`）。

### 3. AX 树快照（需会话 CDP 开关）

在桌面端「发布 → 诊断工具」显式开启「开启 CDP 诊断」后：

```bash
make probe ARGS="ax --filter 发布 --limit 50"
make probe ARGS="ax --filter 标题 --json"
```

输出递归展开后的扁平列表（默认只含带 `@e` ref 的交互节点，`--all` 包含文本等所有节点），每条带 `ref`、`role`、`name`、`value`、层级 `path`，方便定位交互结构。

### 4. 采集真实 Observation 场景样本并离线回放

在 Chrome 把目标页面摆到特定状态（如空编辑器、已填稿、验证码弹窗、未登录页），执行：

```bash
make probe ARGS="capture --scenario editor_empty --platform xiaohongshu --note '未填写图文编辑器'"
```

- 服务端自动按该平台 `selectors.json` **全集 selector + `AccountStorageKeys`** 只读观察，保证采回来的 `Observation` 足够回放 `Adapter.Next` 状态机。
- 落盘前自动脱敏：URL query 非白名单参数值替换为 `<redacted>` 并去 fragment；storage 中 token/secret/cookie/password/ticket 等字段值剔除；密码框值置 `<redacted>`；超长文本/属性截断。
- 默认写到 `./fixtures/captures/<platform>/<scenario>.json`（可用 `--out` 指定路径）。`expected` 字段记录当前感知规则的判定快照作为基线。

离线回放（纯本地，秒级，可用于 CI）：

```bash
# 回放单文件或整个目录
make probe ARGS="replay fixtures/captures --verbose"
make probe ARGS="replay fixtures/captures/xiaohongshu/editor_empty.json --json"

# 按平台过滤
make probe ARGS="replay fixtures/captures --platform xiaohongshu"
```

`replay` 会逐项校验：
1. 平台识别结果（`platform_recognized`）与环境（`environment`，若标注）；
2. 页面阶段 `PageState`（`page_state`）；
3. `expected.features` 声明的每个功能可用性（以及可选 `feature_reason_codes`）；
4. 可选 `required_selector_keys` 至少命中 1 个安全元素；
5. `Adapter.Next` 纯状态机首步冒烟（可选 `expected_decision_type` 固定决策类型）。

全部通过返回退出码 `0`，任一不匹配返回 `1`（非零可直接接 CI）。仓库内置基线样本在 `fixtures/captures/`，并已纳入 `Moko.Tests` 回归测试。

> 注意：如果采样时线上页面本身就存在感知误判，`expected` 会把误判记录下来——入库前请先核对 `page_state` 与各功能 `availability` 是否符合真实语义，修正后再提交。
