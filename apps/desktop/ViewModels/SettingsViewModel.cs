using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Infrastructure;
using Moko.MacOS;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed partial class SettingsViewModel(KeychainSecretStore secrets, IObservationTransport transport, IUserInteractions interactions) : ViewModelBase
{
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _modelStatus = "正在检查 Claude 配置…";
    [ObservableProperty] private string _browserStatus = "正在检查浏览器组件…";
    [ObservableProperty] private bool _busy;

    [RelayCommand]
    private void Refresh()
    {
        try
        {
            ModelStatus = secrets.IsConfigured() ? "Claude API Key 已保存在 macOS Keychain。默认模型：claude-opus-5-5。" : "尚未配置 Claude API Key。密钥仅写入 macOS Keychain。";
            var setup = BrowserSetup.Discover();
            var diagnostics = setup.Diagnostics();
            BrowserStatus = transport.IsConnected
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
            ModelStatus = error.Message;
        }
    }

    [RelayCommand]
    private void SaveKey()
    {
        try
        {
            secrets.SaveApiKey(ApiKey);
            ApiKey = "";
            Refresh();
        }
        catch (Exception error) { ModelStatus = error.Message; }
    }

    [RelayCommand]
    private void ClearKey()
    {
        try { secrets.Clear(); Refresh(); }
        catch (Exception error) { ModelStatus = error.Message; }
    }

    [RelayCommand]
    private async Task SetupBrowserAsync()
    {
        if (Busy) return;
        var accepted = await interactions.ConfirmAsync(
            "安装并重启 Chrome？",
            "Moko 将写入 Native Messaging 配置，正常退出并重启 Chrome。现有标签页、Cookie 和登录账号会继续使用。",
            "安装并重启");
        if (!accepted) return;
        Busy = true;
        try
        {
            await Task.Run(() =>
            {
                var setup = BrowserSetup.Discover();
                setup.InstallNativeHost();
                setup.RestartChromeWithDefaultProfile();
            });
            BrowserStatus = "组件已配置，Chrome 正在启动，等待扩展连接…";
        }
        catch (Exception error) { BrowserStatus = error.Message; }
        finally { Busy = false; }
    }
}
