# Moko

Moko 是一个 local-first 的 AI 共创与可靠发布桌面应用。当前版本使用 **.NET 10 + Avalonia**，支持 macOS 上的小红书图文与 Twitter（X）文本/图文发布。

普通对话不会自动创建作品；只有助手通过结构化工具生成草稿，或用户明确新建创作时，工作台才在原地展开编辑页面。一篇作品（Creation）可同时拥有小红书和 Twitter 多个平台版本，各自独立编辑、保存、校验与锁定；主稿变更可通过差异预览选择性同步到其他版本，也可一键让 AI 按平台字数规则改写适配。发布统一经过 PublishNode 批次核对（单平台即 1 项批次），一次确认后多个平台按顺序自动串行发布，只有用户点击确认才会操作浏览器。

## 当前实现

- 连续 Claude 对话、流式响应、创作 Skill 和本地结构化工具。
- 对话 / 草稿 / 已提交历史，SQLite 自动保存、revision 冲突保护、AI 修改撤销和发布快照。
- 本地图片选择、排序、封面、完整笔记与封面效果预览。
- 正式创作发布路径：真实 Chrome + 严格只读 MV3 扩展（content script 无 DOM 写入/脚本点击）+ .NET Native Messaging + macOS 可信输入；正式状态机固定 `standard` 通道、不使用 `chrome.debugger` / CDP。
- 平台与功能感知：模型感知与数据查询只开放只读/本地草稿准备工具（基础只读工具 `get_browser_context`、`list_platform_features`、`inspect_platform`、`verify_platform_selectors`，以及小红书只读数据读取工具 `read_topic_insights`、`read_managed_notes`、`read_note_metrics`、`read_note_comments`，外加只在本地生成待确认快照、绝不操作浏览器的 `prepare_comment_reply`），基于平台感知描述（Profile，selector 键只引用各平台 `selectors.json`）识别平台/本地 fixture、页面阶段、账号、功能可用性与选择器健康；模型仍无任何浏览器动作工具或确认发布工具，发布只能由 `prepare_publish` 发起核对卡并由用户确认。
- 可选会话级 CDP 诊断：默认关闭、仅内存保存、重启不自动恢复。用户在「发布 → 诊断工具」显式开启后，扩展 background 可对指定 `tab_id` 临时 attach `chrome.debugger`，提供 AX snapshot/@e ref、CDP 鼠标键盘文本/上传/截图/受控网络观察等命名原语（原子原语实验室）。实验室在真实域名需逐次确认，并硬拦截发布/删除保护目标（`protected_commit_target`）；`evaluate` 需独立勾选与单次确认 token，绝不向模型开放。
- 开发期平台感知基建（仅 Debug，详见 [`tools/Moko.Probe/README.md`](tools/Moko.Probe/README.md)）：桌面端额外监听与 `native.sock` 隔离的 `dev-probe.sock`，提供 `make probe` CLI（`doctor`/`tabs`/`ax`/`probe`/`health`/`capture`/`replay`）。研发者或 AI 编码助手可在终端只读试算临时 CSS、采集脱敏后的真实 `Observation` 场景样本（`fixtures/captures/`），并在本地离线回放平台识别、页面阶段、功能可用性与 `Adapter.Next` 状态机冒烟；Release 构建不包含该监听。
- 小红书上传、readback、话题、提交前复核、明确成功证据和提交后人工核对状态。
- Twitter（X）无标题推文（280 加权字符：中文按 2、链接按 23；0–4 张图片）、纯文本 `#话题` 拼接回读（默认不走候选弹窗，X 自动解析标签）、个人主页链接账号核对、账号一致性保护与明确 toast 成功证据。默认进入 `https://x.com/home` 后点击左侧栏 Post 按钮打开撰写弹窗（不直接导航撰写 URL，降低触发安全验证概率），所有撰写操作 scoped 在弹窗内。

真实 Claude、真实 Chrome fixture、真实小红书/Twitter 账号以及签名/公证发布包需要各自的手动验收；自动化测试通过不代表这些外部验收已完成（当前 Twitter selectors 已根据用户提供的真实撰写弹窗 DOM 校准结构，端到端真实发推仍标记 `synthetic_live_capture_pending` 待验收）。

## 开发

```bash
make setup    # 还原 .NET 依赖并构建 Native Messaging host
make dev      # 启动 Avalonia 桌面端
make check    # 格式检查、构建、.NET/Avalonia Headless/扩展测试
make fixture  # 在 8765 端口提供本地 Chrome 验收页面
make release  # 生成未签名的 artifacts/macos/Moko.app
```

“发布 → 诊断工具”同时提供基础 fixture、高保真小红书创作者中心 Mock（`fixtures/xiaohongshu-creator/`）和 Twitter 本地 Mock（`fixtures/twitter/`），后者支持纯文字/配图发布及登录、验证、账号变化等异常场景。“发布记录”支持搜索、状态筛选、内容快照、执行时间线和受确认保护的重新发布入口。

新建创作时无需预先勾选平台：点击「新建创作」直接生成可编辑草稿（全新会话默认小红书主稿，已有作品会话沿用主稿平台），其他平台版本由 AI 通过 `create_draft`（`platforms`）/`upsert_platform_variant` 或画布「AI 改写适配到此平台」按需补齐。画布顶部的平台标签页可在各平台版本间切换编辑：小红书实时提示标题（≤20）、正文含话题（≤1000）、话题数（≤10）与图片规则，Twitter 实时显示含话题的 280 加权字符计数与图片上限，两者都在输入时展示具体校验问题。各平台版本在同一作品内并存、互不排他；需要新增或同步版本时由 AI 通过 `create_draft` 补齐或 `upsert_platform_variant` 同步改写完成。

多平台发布时，PublishNode 会列出作品内各平台版本的勾选框、全文预览与实时内容校验，无需单独核对账号即可确认（将使用当前 Chrome 已登录账号发布）。确认后批次严格一个接一个地执行（共享全局浏览器互斥门），可中途取消剩余任务；平台版本间互不影响，已提交版本单独只读锁定。对曾尝试最终提交的失败版本重试前，必须先勾选人工已在平台核对确认。“发布记录”默认按作品分组展示各平台状态，支持重试未成功平台，并在平台明确返回链接时提供“打开已发布内容”。

应用数据使用新的 `~/Library/Application Support/com.moko.app/avalonia` 目录，不读取旧 Tauri 数据库。Claude API Key 存在 macOS Keychain，只有主动发送的对话和附件会传给 Anthropic。

在“设置”中配置模型接口（默认 Anthropic，支持自定义 Base URL / 模型名或以 `ANTHROPIC_BASE_URL`、`ANTHROPIC_API_KEY` / `ANTHROPIC_AUTH_TOKEN`、`ANTHROPIC_MODEL` 环境变量作为默认值接入第三方兼容接口，设置页保存的配置优先）和浏览器组件。安装/修复浏览器组件前，应用会明确询问并正常重启 Chrome，保留默认 Profile，不强杀进程。本地自动化验收位于“发布 → 诊断工具”，操作方式见 `docs/phase-2-runbook.md`。

隔离走查可设置 `MOKO_DATABASE_PATH`、`MOKO_ASSET_ROOT`、`MOKO_NATIVE_SOCKET` 和 `MOKO_DIAGNOSTICS_EVIDENCE_DIR`，避免使用正式本地数据。诊断截图与脱敏摘要保存在独立的 `diagnostics-evidence/` 目录（目录 0700、文件 0600），不进入正式素材库，也不自动发给模型或上传。

更新后首次使用诊断 CDP 功能前，请前往 `chrome://extensions` 重载解压的「Moko Observer」扩展，以授予新增的 `debugger` 权限并加载新增 background 模块；详见 `docs/phase-2-runbook.md`。
