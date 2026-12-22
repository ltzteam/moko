# 小红书创作者中心本地 Mock

这是一个无网络依赖的高保真测试页，复刻当前图文上传页的视觉结构和 Moko 自动化所需的 DOM/状态契约。账号与内容均为中性本地数据，不连接真实小红书。

与真实页面的刻意差异：图片区与内容区上下排列（真实页面为左右分栏），以便在较小窗口内让发布按钮位于视口下方、覆盖「操作前滚动到可视区域」的路径；话题弹窗的候选项为本地随机生成。

## 启动

```bash
make fixture
```

打开：`http://localhost:8765/fixtures/xiaohongshu-creator/?scenario=normal`

在 Moko“诊断”中填写标题、正文、话题和本地图片绝对路径（每行一张），或通过“选择图片（可多选）”一次选择多张，然后选择“运行小红书 Mock”。该命令使用正式 `XiaohongshuAdapter`，只把 `editor_url` 指向本地页面。多图会按顺序逐张上传，每张都核对预览数量。长正文在填写话题前会按真实光标位置或正文尾部使用鼠标滚轮调整可视区域；正文与首个话题之间保留一个空行，后续话题沿用页面插入的空格分隔。

## 场景

| `scenario` | 用途 |
| --- | --- |
| `normal` | 逐图上传、readback、话题候选、提交前复核和成功页 |
| `guide` | 首次上传后显示“图片可以编辑啦 / 我知道了”引导 |
| `plain-topics` | 不出现话题候选，验证纯文本话题回退 |
| `existing` | 页面已有标题和正文，禁止覆盖 |
| `login` | URL 含 login，进入人工登录状态 |
| `captcha` | 显示安全验证，停止自动化 |
| `upload-mismatch` | 首次上传后预览数量异常，停止自动化 |
| `account-change` | 点击提交后切换账号，转为人工核对 |
| `no-success` | 提交后页面不变化，验证缺少成功证据的路径 |
| `error-dialog` | 提交后出现未知错误弹层，转为人工核对 |
| `length-error` | 显示标题/正文长度错误，禁止提交 |

`success` 是内部成功页状态，通常由正常提交进入，不需要手工指定。

## 契约

页面保留 `input.upload-input`、嵌套 `.upload-wrapper`、`.img-preview-area .pr`(`.pr[data-draggable] > .feature-guide-anchor > .img-container > .format-img > img.img.preview`，序号 `.img-idx`,hover 出现 `.mask.hover-mask > .close-btn`；真实上限 18 张，面板标题「图片编辑 N/18」，适配器校验同步为 1-18 张)、`div.d-input input`（标题区对齐真实结构 `.edit-container > .flex > .input > .d-input-wrapper > .d-input > input.d-text`，超限时才渲染 `.max_suffix` 计数「N / 20」)、contenteditable `.tiptap`（占位文案「输入正文描述，真诚有价值的分享予人温暖」，下方 `.bottom-wrapper` 含话题/用户/表情工具栏与 `.editor-length-wrapper` 计数器，超限时同一元素加 `.length-error` 并显示「N /1000」)、`#creator-editor-topic-container.items .item.is-selected`（含 `span.name` 与 `span.num.newTopic`，对齐真实页面「名称 + 浏览量/新建话题」双行结构）、`a.tiptap-topic[data-topic]`（`data-topic` 为含 `id`/`link`/`name` 的 JSON，末尾有隐藏 `span.content-hide`）、`xhs-publish-btn`（对齐真实属性：`is-publish`/`is-save-draft`/`submit-text`/`save-text`，禁用态用 `submit-disabled="true"` 而非 `aria-disabled`）和 `.success-container` 等选择器。修改 DOM 或交互顺序时，必须同时运行扩展静态测试、离线适配器测试和真实 Chrome 本地 dry run。
