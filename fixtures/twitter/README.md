# Twitter 本地 Mock

这是一个无网络请求的高保真测试页，模拟 Twitter（X）撰写框、媒体上传、账号导航链接、发帖按钮与成功 toast 的 DOM/状态契约。所有账号与内容均为中性本地数据，不连接真实 Twitter。

## 启动

```bash
make fixture
```

打开：`http://localhost:8765/fixtures/twitter/?scenario=normal`

在 Moko「发布 → 诊断工具」中选择「Twitter 本地 Mock」和所需场景，填写正文、话题（用逗号分隔，不需要 `#`）和图片路径（可留空测试纯文字发布），然后运行本地诊断。该命令使用正式 `TwitterAdapter`，只把 `editor_url` 指向本地页面。

## 场景

| `scenario` | 用途 |
| --- | --- |
| `normal` | 图片上传（先显示 450ms `role="progressbar"` 模拟处理进度，再显示预览）、纯正文粘贴回读后逐个输入 `#` 与话题字符、等待 typeahead 候选弹窗并点选首个候选、提交前复核、复核、点击发帖与成功 toast |
| `slow-load` | 模拟 x.com 慢加载：左侧发帖按钮隐藏约 4 秒后才出现，适配器先等按钮加载再点击打开弹窗，并等待弹窗连续两次稳定就绪后才写入 |
| `text-only` | 页面显示纯文字提示横幅，无需选图；诊断工具选中后自动填入无手写话题的纯文本示例与 `MockTopics` |
| `existing` | 编辑器已有其他文字，禁止覆盖并转人工 |
| `login` | URL 路径切到 `/login` 并显示登录入口，进入人工登录 |
| `captcha` | 出现非编辑器安全验证对话框，停止自动化 |
| `upload-mismatch` | 首次上传后预览图片数量异常，停止自动化 |
| `account-change` | 点击发帖后切换个人主页链接账号并弹出成功提示，验证账号核对优先于成功提示 |
| `no-success` | 点击发帖后页面不变化、无 toast，验证不会误报成功（为兼容慢网络下图片上传，默认最长约 3 分钟确认超时后转人工） |
| `error-dialog` | 点击发帖后出现非编辑器异常弹层，因已尝试提交而转为人工核对 |
| `length-error` | 页面出现 `[role="alert"]` 超长错误提示，禁止提交 |

## 契约

- 正文编辑器：`[role="dialog"] [data-testid="tweetTextarea_0"]`（`contenteditable="true"`，`role="textbox"`），位于 `<section role="dialog">` 撰写弹窗内。
- **弹窗作用域隔离**：`twitter.body`、`twitter.file`、`twitter.upload_surface`、`twitter.preview`、`twitter.upload_loading`、`twitter.post` 的选择器全部 scoped 到 `[role="dialog"]` 内，因此页面下方 `#backgroundInlineSection` 故意放置了背景页内联 `tweetTextarea_0` / `tweetButtonInline` / file input 诱饵（模拟 X 弹窗背后的主页内联撰写区），适配器不会匹配或误操作它们；URL 停在 `/home` 等路由而弹窗打开时，适配器也按同源可见弹窗识别编辑器，不重复导航弹新标签。
- 打开发帖弹窗入口：左侧栏 `[data-testid="SideNav_NewTweet_Button"]`（兼容 X 的 `role="link"` 或 `button`），弹窗已打开时不会重复点击。
- 账号标识：`a[data-testid="AppTabBar_Profile_Link"]`，通过 `href`（如 `/moko_local`）提取 handle。
- 上传：`input[data-testid="fileInput"]`（隐藏 file input）与可见按钮 `button[data-testid="toolBarAttachmentButton"]`（点击触发原生文件选择对话框）。
- 预览与进度：`div[data-testid="attachments"] img`、`div[data-testid="attachments"] [role="progressbar"]`（上传时先插入 `role="progressbar"`，450ms 后移除并追加预览图；渲染预览只替换 `img` 节点，不影响其他批次进度条）。

- 话题自动补全：正文以光标处插入 `#` 后逐字符输入话题字符，弹出 `[role="listbox"]` 下 `div[role="option"]` 候选（无候选超时会安全补空格兜底，绝不删除原文）。
- 提交：`[data-testid="tweetButton"]`（`role="button"`）。
- 成功证据：`[data-testid="toast"]`（文本 `Your post was sent. View`），点击后隐藏编辑器。
- 拦截守卫：非编辑器 `role="dialog"` 弹层、`[data-testid="loginButton"]`、验证码元素或 `[role="alert"]` 错误提示。

## 诊断工具参数同步规则

诊断工具切换场景时，正文与话题仅当仍是上一次场景预设值才自动同步为新场景预设，用户手动修改过的正文/话题会被保留；图片路径在切到 `text-only`（纯文字）场景时始终清空以保证纯文字语义，切回其他场景不会把已清掉的预设图片悄悄加回。
