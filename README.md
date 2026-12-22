# Moko

Moko 是一个 local-first 的 AI 共创与可靠发布桌面应用。当前版本使用 **.NET 10 + Avalonia**，首版支持 macOS 和小红书图文。

普通对话不会自动创建作品；只有助手通过结构化工具生成草稿，或用户明确新建空白创作时，工作台才在原地展开编辑页面。发布统一经过 PublishNode 核对，只有用户点击确认才能提交。

## 当前实现

- 连续 Claude 对话、流式响应、创作 Skill 和本地结构化工具。
- 对话 / 草稿 / 已提交历史，SQLite 自动保存、revision 冲突保护、AI 修改撤销和发布快照。
- 本地图片选择、排序、封面、完整笔记与封面效果预览。
- 真实 Chrome + 只读 MV3 扩展 + .NET Native Messaging + macOS 输入；不使用 CDP 或扩展 DOM 写入。
- 小红书上传、readback、话题、提交前复核、明确成功证据和提交后人工核对状态。

真实 Claude、真实 Chrome fixture、真实小红书账号以及签名/公证发布包需要各自的手动验收；自动化测试通过不代表这些外部验收已完成。

## 开发

```bash
make setup    # 还原 .NET 依赖并构建 Native Messaging host
make dev      # 启动 Avalonia 桌面端
make check    # 格式检查、构建、.NET/Avalonia Headless/扩展测试
make fixture  # 在 8765 端口提供本地 Chrome 验收页面
make release  # 生成未签名的 artifacts/macos/Moko.app
```

“发布 → 诊断工具”同时提供基础 fixture 和高保真小红书创作者中心 Mock。后者位于 `fixtures/xiaohongshu-creator/`，可测试上传、话题、成功页及登录/验证/账号变化等异常场景，详见其 README。“发布记录”支持搜索、状态筛选、内容快照、执行时间线和受确认保护的重新发布入口。

应用数据使用新的 `~/Library/Application Support/com.moko.app/avalonia` 目录，不读取旧 Tauri 数据库。Claude API Key 存在 macOS Keychain，只有主动发送的对话和附件会传给 Anthropic。

在“设置”中配置 Claude 和浏览器组件。安装/修复浏览器组件前，应用会明确询问并正常重启 Chrome，保留默认 Profile，不强杀进程。本地自动化验收位于“发布 → 诊断工具”，操作方式见 `docs/phase-2-runbook.md`。

隔离走查可设置 `MOKO_DATABASE_PATH`、`MOKO_ASSET_ROOT` 和 `MOKO_NATIVE_SOCKET`，避免使用正式本地数据。
