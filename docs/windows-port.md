# Windows implementation plan

当前版本只支持 macOS。Windows 支持应实现现有 .NET 边界，而不是修改纯平台适配器：

- `IInputController`：Win32 `SendInput`、前台检查、剪贴板保存/恢复和原生文件对话框键盘流程。
- 坐标转换：per-monitor DPI awareness 与 CSS 到物理像素转换，不能复用 macOS 的 screen-points 规则。
- `IObservationTransport`：增加用户作用域 named pipe；Native Messaging JSON 与 1 MiB framing 保持不变。
- Native host：替换 Unix domain socket 连接方式，继续复用 `NativeFrames` 校验。
- 凭证：在 `KeychainSecretStore` 对应的应用抽象后增加 Windows Credential Manager 实现。
- 打包：通过 Chrome 注册表位置注册 Native Messaging manifest，并签名 host。

`IPlatformAdapter` 和 `SerialRunner` 不应需要 Windows 分支。先补 Windows 几何、焦点丢失、取消和原生文件对话框测试，再开放真实社区。
