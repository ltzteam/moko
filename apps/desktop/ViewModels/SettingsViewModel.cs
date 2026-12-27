using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Infrastructure;
using Moko.MacOS;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly IApiKeyStore _secrets;
    private readonly IClaudeEndpointStore _endpointStore;
    private readonly Func<string, string?> _environment;
    private readonly IObservationTransport _transport;
    private readonly IUserInteractions _interactions;
    private readonly IBrowserSetupRunner _browserSetup;
    private readonly DiagnosticSessionState? _cdpSession;
    private static readonly SolidColorBrush SuccessBrush = new(Color.Parse("#2E7D4F"));
    private static readonly SolidColorBrush WarningBrush = new(Color.Parse("#C4841D"));
    private static readonly SolidColorBrush ErrorBrush = new(Color.Parse("#C0392B"));
    private static readonly SolidColorBrush NeutralBrush = new(Color.Parse("#8A9690"));

    public sealed record AppearanceOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<AppearanceOption> AppearanceOptions { get; } =
    [
        new("System", "跟随系统"),
        new("Light", "浅色"),
        new("Dark", "深色"),
    ];

    private readonly Action<string>? _applyAppearance;
    private readonly Action<bool> _savePublicLikeCollectNoConfirm;

    public SettingsViewModel(IApiKeyStore secrets, IObservationTransport transport, IUserInteractions interactions,
        IBrowserSetupRunner? browserSetup = null, string appearanceMode = "System", Action<string>? applyAppearance = null,
        IClaudeEndpointStore? endpointStore = null, Func<string, string?>? environment = null,
        DiagnosticSessionState? cdpSession = null,
        Func<bool>? loadPublicLikeCollectNoConfirm = null, Action<bool>? savePublicLikeCollectNoConfirm = null)
    {
        _secrets = secrets;
        _endpointStore = endpointStore ?? new InMemoryEndpointStore();
        _environment = environment ?? (_ => null);
        _transport = transport;
        _interactions = interactions;
        _browserSetup = browserSetup ?? new BrowserSetupRunner();
        _cdpSession = cdpSession;
        _isCdpSessionEnabled = _cdpSession?.IsCdpEnabled ?? false;
        _cdpSessionBanner = _isCdpSessionEnabled ? "CDP 诊断已开启 · 断开全部调试器" : "";
        if (_cdpSession is not null) _cdpSession.CdpEnabledChanged += OnCdpSessionChanged;
        _applyAppearance = applyAppearance;
        _savePublicLikeCollectNoConfirm = savePublicLikeCollectNoConfirm ?? (v => UiPreferences.SavePublicLikeCollectNoConfirm(v));
        _isPublicLikeCollectNoConfirm = (loadPublicLikeCollectNoConfirm ?? (() => UiPreferences.LoadPublicLikeCollectNoConfirm()))();
        _selectedAppearance = AppearanceOptions.FirstOrDefault(o => o.Key == appearanceMode) ?? AppearanceOptions[0];
        var resolved = ClaudeEndpointOptions.Resolve(_endpointStore.Load(), _environment);
        _baseUrl = resolved.BaseUrl;
        _model = resolved.Model;
        try
        {
            var stored = ReadStoredKey();
            _hasSavedKey = stored.HasValue || (_secrets is not IReadableApiKeyStore && _secrets.IsConfigured());
            _keySummaryText = BuildKeySummary(stored.Key);
        }
        catch
        {
            _hasSavedKey = false;
            _keySummaryText = "••••••••••••";
        }
        _isEditingKey = !_hasSavedKey;
    }

    [ObservableProperty] private AppearanceOption? _selectedAppearance;

    partial void OnSelectedAppearanceChanged(AppearanceOption? value)
    {
        if (value is null) return;
        if (_applyAppearance is not null) _applyAppearance(value.Key);
        else if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = value.Key switch
            {
                "Light" => Avalonia.Styling.ThemeVariant.Light,
                "Dark" => Avalonia.Styling.ThemeVariant.Dark,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };
    }

    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _baseUrl = ClaudeEndpointOptions.DefaultBaseUrl;
    [ObservableProperty] private string _model = ClaudeEndpointOptions.DefaultModel;
    [ObservableProperty] private string _modelStatus = "正在检查 Claude 配置…";
    [ObservableProperty] private string _browserStatus = "正在检查浏览器组件…";
    [ObservableProperty] private string _extensionInfoText = "";
    [ObservableProperty] private bool _isCdpSessionEnabled;
    [ObservableProperty] private bool _isPublicLikeCollectNoConfirm;

    partial void OnIsPublicLikeCollectNoConfirmChanged(bool value) => _savePublicLikeCollectNoConfirm(value);
    [ObservableProperty] private string _cdpSessionBanner = "";
    [ObservableProperty] private bool _busy;

    [ObservableProperty] private string _modelStatusKind = "neutral";
    [ObservableProperty] private string _browserStatusKind = "neutral";
    [ObservableProperty] private string _keyFeedback = "";
    [ObservableProperty] private string _keyFeedbackKind = "info";
    [ObservableProperty] private string _browserFeedback = "";
    [ObservableProperty] private string _browserFeedbackKind = "info";

    public IBrush ModelIndicatorBrush => ModelStatusKind switch { "success" => SuccessBrush, "warning" => WarningBrush, "error" => ErrorBrush, _ => NeutralBrush };
    public IBrush BrowserIndicatorBrush => BrowserStatusKind switch { "success" => SuccessBrush, "warning" => WarningBrush, "error" => ErrorBrush, _ => NeutralBrush };
    public string ModelStatusBadge => ModelStatusKind switch { "success" => "已配置", "warning" => "未配置", "error" => "读取异常", _ => "检查中" };
    public string BrowserStatusBadge => BrowserStatusKind switch { "success" => "已连接", "warning" => "待连接", "error" => "需修复", _ => "检查中" };

    [ObservableProperty] private bool _isEditingKey;
    [ObservableProperty] private bool _hasSavedKey;
    [ObservableProperty] private string _keySummaryText = "••••••••••••";

    public bool ShowKeySummary => !IsEditingKey && HasSavedKey;
    public bool ShowKeyInput => !ShowKeySummary;

    partial void OnIsEditingKeyChanged(bool value) => NotifyKeyModeChanged();
    partial void OnHasSavedKeyChanged(bool value) => NotifyKeyModeChanged();

    private void NotifyKeyModeChanged()
    {
        OnPropertyChanged(nameof(ShowKeySummary));
        OnPropertyChanged(nameof(ShowKeyInput));
    }

    private (string? Key, bool HasValue) ReadStoredKey()
    {
        if (_secrets is IReadableApiKeyStore readable)
        {
            var key = readable.GetApiKey();
            return (key, !string.IsNullOrEmpty(key));
        }
        return (null, _secrets.IsConfigured());
    }

    private static string BuildKeySummary(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length < 4) return "••••••••••••";
        var tail = key[^4..];
        var prefix = key.StartsWith("sk-", StringComparison.Ordinal) ? "sk-" : "";
        return $"{prefix}••••••••{tail}";
    }
    public bool HasKeyFeedback => !string.IsNullOrWhiteSpace(KeyFeedback);
    public bool KeyFeedbackIsError => KeyFeedbackKind == "error";
    public bool KeyFeedbackIsSuccess => KeyFeedbackKind == "success";
    public bool HasBrowserFeedback => !string.IsNullOrWhiteSpace(BrowserFeedback);
    public bool BrowserFeedbackIsError => BrowserFeedbackKind == "error";
    public bool BrowserFeedbackIsSuccess => BrowserFeedbackKind == "success";

    partial void OnModelStatusKindChanged(string value)
    {
        OnPropertyChanged(nameof(ModelIndicatorBrush));
        OnPropertyChanged(nameof(ModelStatusBadge));
    }
    partial void OnBrowserStatusKindChanged(string value)
    {
        OnPropertyChanged(nameof(BrowserIndicatorBrush));
        OnPropertyChanged(nameof(BrowserStatusBadge));
    }
    partial void OnKeyFeedbackChanged(string value)
    {
        OnPropertyChanged(nameof(HasKeyFeedback));
        OnPropertyChanged(nameof(KeyFeedbackIsError));
        OnPropertyChanged(nameof(KeyFeedbackIsSuccess));
    }
    partial void OnKeyFeedbackKindChanged(string value)
    {
        OnPropertyChanged(nameof(KeyFeedbackIsError));
        OnPropertyChanged(nameof(KeyFeedbackIsSuccess));
    }
    partial void OnBrowserFeedbackChanged(string value)
    {
        OnPropertyChanged(nameof(HasBrowserFeedback));
        OnPropertyChanged(nameof(BrowserFeedbackIsError));
        OnPropertyChanged(nameof(BrowserFeedbackIsSuccess));
    }
    partial void OnBrowserFeedbackKindChanged(string value)
    {
        OnPropertyChanged(nameof(BrowserFeedbackIsError));
        OnPropertyChanged(nameof(BrowserFeedbackIsSuccess));
    }

    [RelayCommand]
    private void Refresh()
    {
        try
        {
            var stored = ReadStoredKey();
            HasSavedKey = stored.HasValue;
            KeySummaryText = BuildKeySummary(stored.Key);
            var savedKey = HasSavedKey;
            var envAuth = NonEmpty(_environment("ANTHROPIC_AUTH_TOKEN")) is not null;
            var envApiKey = NonEmpty(_environment("ANTHROPIC_API_KEY")) is not null;
            var configured = savedKey || envAuth || envApiKey;
            var options = ClaudeEndpointOptions.Resolve(_endpointStore.Load(), _environment);
            var keySource = savedKey ? "macOS Keychain（已保存）"
                : envAuth ? "环境变量 ANTHROPIC_AUTH_TOKEN"
                : envApiKey ? "环境变量 ANTHROPIC_API_KEY" : "未配置";
            ModelStatus = configured
                ? $"当前生效：接口 {options.BaseUrl}；模型 {options.Model}；密钥 {keySource}。环境变量仅在上方未填写时作为默认值。"
                : $"当前接口：{options.BaseUrl}；模型：{options.Model}。尚未配置密钥，请在下方输入后点击保存配置。";
            ModelStatusKind = configured ? "success" : "warning";
        }
        catch (Exception error)
        {
            ModelStatus = "读取 Keychain 状态失败：" + error.Message;
            ModelStatusKind = "error";
        }

        try
        {
            var setup = BrowserSetup.Discover();
            var diagnostics = setup.Diagnostics();
            var connected = _transport.IsConnected;
            var kind = connected
                ? "success"
                : diagnostics switch
                {
                    { ManifestPresent: false } or { ManifestHasStableId: false } or { HostBinaryPresent: false } or { ExtensionDirectoryPresent: false } => "error",
                    _ => "warning",
                };
            BrowserStatusKind = kind;
            IsCdpSessionEnabled = _cdpSession?.IsCdpEnabled ?? false;
            CdpSessionBanner = IsCdpSessionEnabled ? "CDP 诊断已开启 · 断开全部调试器" : "";
            if (connected && _transport is IBrowserPrimitiveTransport)
            {
                _ = RefreshExtensionInfoAsync();
            }
            else
            {
                ExtensionInfoText = "";
            }
            BrowserStatus = connected
                ? "浏览器扩展已连接。发布会复用当前 Chrome Profile。"
                : diagnostics switch
                {
                    { ManifestPresent: false } => "Native Messaging 配置缺失，请安装浏览器组件。",
                    { ManifestHasStableId: false } => "Native Messaging 的 Extension ID 不匹配，请修复组件。",
                    { HostBinaryPresent: false } => "Native Host 未构建或安装包不完整。",
                    { ExtensionDirectoryPresent: false } => "找不到内置扩展，请重新安装 Moko。",
                    _ => "组件已配置，打开 Chrome 后扩展会自动连接。",
                };
        }
        catch (Exception error)
        {
            BrowserStatus = "检查浏览器组件失败：" + error.Message;
            BrowserStatusKind = "error";
        }
    }

    private void OnCdpSessionChanged(bool enabled)
    {
        IsCdpSessionEnabled = enabled;
        CdpSessionBanner = enabled ? "CDP 诊断已开启 · 断开全部调试器" : "";
    }

    [RelayCommand]
    private async Task DisconnectAllDebuggersAsync()
    {
        _cdpSession?.SetCdpEnabled(false);
        IsCdpSessionEnabled = false;
        CdpSessionBanner = "";
        try
        {
            if (_transport is IDiagnosticSessionTransport sessionTransport)
            {
                await sessionTransport.CloseDiagnosticSessionAsync(CancellationToken.None).ConfigureAwait(false);
            }
            BrowserFeedbackKind = "success";
            BrowserFeedback = "已关闭 CDP 诊断并发送断开全部调试器命令。";
        }
        catch (Exception error)
        {
            BrowserFeedbackKind = "error";
            BrowserFeedback = "断开调试器失败：" + error.Message;
        }
    }

    public async Task RefreshExtensionInfoAsync()
    {
        if (_transport is not IBrowserPrimitiveTransport primitiveTransport || !_transport.IsConnected)
        {
            ExtensionInfoText = "";
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var info = await primitiveTransport.GetExtensionInfoAsync(cts.Token);
            if (info is null)
            {
                ExtensionInfoText = "未获取到扩展版本信息。";
                return;
            }
            var primitives = string.Join("、", info.SupportedPrimitives);
            ExtensionInfoText = $"扩展版本 {info.ExtensionVersion}（协议 v{info.ProtocolVersion}）· 支持原语：{primitives}" +
                (info.CdpAvailable ? " · 支持 CDP 诊断" : " · 当前未启用 CDP 诊断（若刚更新扩展，请到 chrome://extensions 重载）");
        }
        catch (BrowserPrimitiveException error) when (error.Code == "extension_outdated")
        {
            ExtensionInfoText = "扩展版本过旧，不支持新的原语协议。请到 chrome://extensions 重载 Moko Observer 扩展。";
        }
        catch (Exception)
        {
            ExtensionInfoText = "扩展已连接，但未返回版本详情；若刚更新扩展请到 chrome://extensions 重载。";
        }
    }

    [RelayCommand]
    private void SaveKey()
    {
        var hasEnvKey = NonEmpty(_environment("ANTHROPIC_AUTH_TOKEN")) is not null || NonEmpty(_environment("ANTHROPIC_API_KEY")) is not null;
        if (string.IsNullOrWhiteSpace(ApiKey) && !_secrets.IsConfigured() && !hasEnvKey)
        {
            SetKeyFeedback("请输入要保存的 API Key，或设置环境变量 ANTHROPIC_API_KEY / ANTHROPIC_AUTH_TOKEN。", "error");
            return;
        }
        try
        {
            var savedNewKey = !string.IsNullOrWhiteSpace(ApiKey);
            if (savedNewKey) _secrets.SaveApiKey(ApiKey.Trim());
            _endpointStore.Save(new ClaudeEndpointSettings(NonEmpty(BaseUrl), NonEmpty(Model)));
            ApiKey = "";
            IsEditingKey = false;
            Refresh();
            SetKeyFeedback(savedNewKey
                ? "已保存到 macOS Keychain，下方显示脱敏尾号摘要；如需换绑请点击「更换密钥」。"
                : "接口配置已保存，原密钥保持不变。", "success");
        }
        catch (Exception error)
        {
            SetKeyFeedback("保存失败，已保留你输入的内容：" + error.Message, "error");
        }
    }

    [RelayCommand]
    private void BeginReplaceKey()
    {
        ApiKey = "";
        IsEditingKey = true;
        KeyFeedback = "";
    }

    [RelayCommand]
    private void CancelReplaceKey()
    {
        ApiKey = "";
        IsEditingKey = !HasSavedKey;
        KeyFeedback = "";
    }

    [RelayCommand]
    private void ResetEndpoint()
    {
        try
        {
            _endpointStore.Save(new ClaudeEndpointSettings());
            var resolved = ClaudeEndpointOptions.Resolve(new ClaudeEndpointSettings(), _environment);
            BaseUrl = resolved.BaseUrl;
            Model = resolved.Model;
            Refresh();
            SetKeyFeedback("已恢复默认接口与模型配置。", "success");
        }
        catch (Exception error)
        {
            SetKeyFeedback("重置失败：" + error.Message, "error");
        }
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class InMemoryEndpointStore : IClaudeEndpointStore
    {
        private ClaudeEndpointSettings _settings = new();
        public ClaudeEndpointSettings Load() => _settings;
        public void Save(ClaudeEndpointSettings settings) => _settings = settings;
    }

    [RelayCommand]
    private void ClearKey()
    {
        try
        {
            _secrets.Clear();
            ApiKey = "";
            IsEditingKey = true;
            Refresh();
            SetKeyFeedback("已从 Keychain 删除密钥，可输入新密钥重新保存。", "success");
        }
        catch (Exception error)
        {
            SetKeyFeedback("删除失败：" + error.Message, "error");
        }
    }

    private void SetKeyFeedback(string text, string kind)
    {
        KeyFeedbackKind = kind;
        KeyFeedback = text;
    }

    [RelayCommand]
    private async Task SetupBrowserAsync()
    {
        if (Busy) return;
        var accepted = await _interactions.ConfirmAsync(
            "安装并重启 Chrome？",
            "Moko 将写入 Native Messaging 配置，正常退出并重启 Chrome。现有标签页、Cookie 和登录账号会继续使用。",
            "安装并重启");
        if (!accepted) return;
        Busy = true;
        BrowserFeedback = "";
        try
        {
            await _browserSetup.InstallAndRestartAsync();
            Refresh();
            BrowserStatus = "组件已配置，Chrome 正在启动，等待扩展连接…";
            BrowserStatusKind = "warning";
            BrowserFeedbackKind = "success";
            BrowserFeedback = BrowserStatus + " 若刚更新扩展版本（新增 debugger 权限或 cdp-tools.js / cdp-network.js 模块），请到 chrome://extensions 对「Moko Observer」点击重载（或重新加载更新后的解压目录），否则扩展仍按旧权限运行。";
        }
        catch (Exception error)
        {
            BrowserStatus = error.Message;
            BrowserFeedbackKind = "error";
            BrowserFeedback = "安装失败：" + error.Message;
        }
        finally { Busy = false; }
    }
}
