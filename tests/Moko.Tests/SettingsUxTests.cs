using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class SettingsUxTests
{
    [AvaloniaFact]
    public void Save_failure_preserves_api_key_and_shows_error_feedback_while_success_clears_it()
    {
        var store = new FakeKeyStore { ThrowOnSave = true };
        var vm = new SettingsViewModel(store, new FakeTransport(), new FakeInteractions());
        vm.RefreshCommand.Execute(null);
        Assert.Equal("未配置", vm.ModelStatusBadge);

        vm.ApiKey = "sk-ant-test-key-123";
        vm.SaveKeyCommand.Execute(null);
        Assert.Equal("sk-ant-test-key-123", vm.ApiKey);
        Assert.True(vm.HasKeyFeedback);
        Assert.True(vm.KeyFeedbackIsError);

        store.ThrowOnSave = false;
        vm.SaveKeyCommand.Execute(null);
        Assert.Equal("", vm.ApiKey);
        Assert.True(vm.KeyFeedbackIsSuccess);
        Assert.Equal("已配置", vm.ModelStatusBadge);

        vm.ClearKeyCommand.Execute(null);
        Assert.False(store.Configured);
        Assert.True(vm.KeyFeedbackIsSuccess);
        Assert.Equal("未配置", vm.ModelStatusBadge);
    }

    [AvaloniaFact]
    public void Browser_indicator_dot_reflects_connection_state_instead_of_fixed_green()
    {
        var transport = new FakeTransport { IsConnected = false };
        var vm = new SettingsViewModel(new FakeKeyStore(), transport, new FakeInteractions());

        vm.RefreshCommand.Execute(null);
        var disconnectedColor = ((SolidColorBrush)vm.BrowserIndicatorBrush).Color;
        Assert.NotEqual(Color.Parse("#2E7D4F"), disconnectedColor);
        Assert.NotEqual("已连接", vm.BrowserStatusBadge);

        transport.IsConnected = true;
        vm.RefreshCommand.Execute(null);
        Assert.Equal(Color.Parse("#2E7D4F"), ((SolidColorBrush)vm.BrowserIndicatorBrush).Color);
        Assert.Equal("已连接", vm.BrowserStatusBadge);
    }

    [AvaloniaFact]
    public async Task Browser_setup_uses_confirmation_and_reports_failures_without_silent_success()
    {
        var interactions = new FakeInteractions { ConfirmationResult = false };
        var runner = new FakeBrowserRunner();
        var vm = new SettingsViewModel(new FakeKeyStore(), new FakeTransport(), interactions, runner);

        await vm.SetupBrowserCommand.ExecuteAsync(null);
        Assert.Equal(0, runner.Calls);

        interactions.ConfirmationResult = true;
        runner.Error = new InvalidOperationException("权限不足");
        await vm.SetupBrowserCommand.ExecuteAsync(null);
        Assert.Equal(1, runner.Calls);
        Assert.True(vm.BrowserFeedbackIsError);
        Assert.Contains("权限不足", vm.BrowserFeedback, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void Settings_icons_left_align_and_password_reveal_toggles_mask()
    {
        var vm = new SettingsViewModel(new FakeKeyStore(), new FakeTransport(), new FakeInteractions());
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Content = view, Width = 1440, Height = 900 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var iconBorders = window.GetVisualDescendants().OfType<Border>()
            .Where(b => Math.Abs(b.Bounds.Width - 42) < 1 && Math.Abs(b.Bounds.Height - 42) < 1).ToArray();
        Assert.Equal(2, iconBorders.Length);
        var cards = iconBorders.Select(icon => icon.GetVisualAncestors().OfType<Border>().First(c => c.Classes.Contains("card"))).ToArray();
        for (var i = 0; i < 2; i++)
        {
            var iconLeft = iconBorders[i].TranslatePoint(new Avalonia.Point(0, 0), window)!.Value.X;
            var cardLeft = cards[i].TranslatePoint(new Avalonia.Point(0, 0), window)!.Value.X;
            Assert.True(Math.Abs(iconLeft - (cardLeft + 24)) <= 2);
        }

        var input = window.GetVisualDescendants().OfType<TextBox>().First(t => t.PasswordChar == '•');
        // 设置页另有公域免确认 CheckBox（同属 ToggleButton），这里精确找密码可见性开关
        var toggle = window.GetVisualDescendants().OfType<ToggleButton>().Single(t => t.Content is string s && (s == "显示" || s == "隐藏"));
        toggle.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal('\0', input.PasswordChar);
        Assert.Equal("隐藏", toggle.Content);

        toggle.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal('•', input.PasswordChar);
        Assert.Equal("显示", toggle.Content);
        window.Close();
    }

    private sealed class FakeKeyStore : IApiKeyStore
    {
        public bool Configured;
        public bool ThrowOnSave;
        public bool IsConfigured() => Configured;
        public void SaveApiKey(string apiKey) { if (ThrowOnSave) throw new InvalidOperationException("Keychain 写入失败"); Configured = true; }
        public void Clear() => Configured = false;
    }

    private sealed class FakeTransport : IObservationTransport
    {
        public bool IsConnected { get; set; }
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeBrowserRunner : IBrowserSetupRunner
    {
        public int Calls { get; private set; }
        public Exception? Error { get; set; }
        public Task InstallAndRestartAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Error is null ? Task.CompletedTask : Task.FromException(Error);
        }
    }
}
