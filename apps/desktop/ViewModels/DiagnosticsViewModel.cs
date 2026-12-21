using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed partial class DiagnosticsViewModel(SerialRunner runner, IEffectExecutor executor) : ViewModelBase
{
    [ObservableProperty] private string _title = "本地测试标题";
    [ObservableProperty] private string _body = "这是一篇只发布到本地测试页的正文。";
    [ObservableProperty] private string _assetPath = "";
    [ObservableProperty] private string _output = "先启动 make fixture，再运行本地流程。不会连接真实社区。";
    [ObservableProperty] private bool _busy;
    private CancellationTokenSource? _cancellation;

    [RelayCommand]
    private async Task ObserveAsync()
    {
        try { Output = JsonSerializer.Serialize(await executor.ObserveAsync(new ObservationQuery(), CancellationToken.None), MokoJson.Options); }
        catch (Exception error) { Output = error.Message; }
    }

    [RelayCommand]
    private async Task RunFixtureAsync()
    {
        if (Busy) return;
        Busy = true;
        _cancellation = new CancellationTokenSource();
        try
        {
            var draft = new PublishDraft(Guid.NewGuid().ToString(), "local-fixture", 1, 1, Title, Body, [AssetPath], [], []);
            var result = await runner.RunAsync(new LocalFixtureAdapter(), executor, draft, _cancellation.Token);
            Output = $"{result.Status} · {result.Message}\n\n{MokoJson.Serialize(result)}";
        }
        catch (Exception error) { Output = error.Message; }
        finally
        {
            Busy = false;
            _cancellation.Dispose();
            _cancellation = null;
        }
    }

    [RelayCommand]
    private void Cancel() => _cancellation?.Cancel();
}
