using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class BatchPublishNodeTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [AvaloniaFact]
    public async Task Batch_modal_lists_all_variants_disables_invalid_and_expands_full_text()
    {
        using var fixture = new TestStore();
        var runner = new FunctionalRunner((task, _) => OkResult(task));
        var (workspace, window, publish) = CreateShell(fixture, runner);
        var session = fixture.Store.CreateSession("批次弹窗");
        var longBody = string.Concat(Enumerable.Repeat("这是一段足够长的小红书正文用来测试展开全文功能。", 8));
        var imageId = RegisterImage(fixture);
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("小红书标题", longBody, ["咖啡"], [imageId]), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", new string('汉', 141), ["咖啡"], []), PlatformIds.Twitter);

        window.Show();
        await workspace.OpenDraftFromHistoryAsync(xhs.Id);
        await workspace.OpenPublishCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var node = Assert.IsType<PublishNodeViewModel>(workspace.PublishNode);
        Assert.Equal(2, node.Items.Count);
        Assert.False(node.Items.Single(i => i.PlatformId == PlatformIds.Twitter).IsSelected);
        Assert.False(node.Items.Single(i => i.PlatformId == PlatformIds.Twitter).CanSelectItem);
        Assert.Contains(node.Items.Single(i => i.PlatformId == PlatformIds.Twitter).Issues, m => m.Contains("280"));

        var xhsItem = node.Items.Single(i => i.PlatformId == PlatformIds.Xiaohongshu);
        Assert.True(xhsItem.IsSelected);
        Assert.True(xhsItem.BodyPreview.Length <= 181);
        Assert.True(xhsItem.FullBodyText.Contains(longBody, StringComparison.Ordinal));

        xhsItem.ToggleExpandCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(xhsItem.IsExpanded);
        var fullTextBlocks = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "FullBodyTextBlock" && t.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(fullTextBlocks);

        Assert.False(node.CanConfirm); // 未核对账号
        await xhsItem.CheckTargetCommand.ExecuteAsync(null);
        Assert.True(xhsItem.TargetConfirmed);
        Assert.True(node.CanConfirm); // 只勾选通过校验且已核对账号的小红书即可确认

        node.CancelCommand.Execute(null);
        window.Close();
        workspace.Dispose();
    }

    [AvaloniaFact]
    public async Task Batch_confirm_once_publishes_selected_and_reports_partial_failure()
    {
        using var fixture = new TestStore();
        var runner = new FunctionalRunner((task, _) => task.PlatformId == PlatformIds.Xiaohongshu ? OkResult(task) : FailResult(task));
        var (workspace, window, publish) = CreateShell(fixture, runner);
        var session = fixture.Store.CreateSession("批次执行 UI");
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", [], [RegisterImage(fixture)]), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "推文正文", [], []), PlatformIds.Twitter);

        window.Show();
        await workspace.OpenDraftFromHistoryAsync(xhs.Id);
        await workspace.OpenPublishCommand.ExecuteAsync(null);
        var node = workspace.PublishNode!;
        Assert.Equal(2, node.Items.Count);
        Assert.True(node.Items.All(i => i.IsSelected));

        foreach (var item in node.Items.ToArray()) await item.CheckTargetCommand.ExecuteAsync(null);
        Assert.True(node.CanConfirm);

        await node.ConfirmCommand.ExecuteAsync(null);
        for (var i = 0; i < 200 && node.Busy; i++) await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();

        Assert.False(node.Busy);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(xhs.Id)!.Status);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(tw.Id)!.Status);
        Assert.Contains("1", node.BatchProgressText);
        Assert.False(string.IsNullOrWhiteSpace(node.Items.Single(i => i.PlatformId == PlatformIds.Xiaohongshu).ItemStatus));
        Assert.Contains("已提交", node.Items.Single(i => i.PlatformId == PlatformIds.Xiaohongshu).ItemStatus);
        Assert.DoesNotContain("已提交", node.Items.Single(i => i.PlatformId == PlatformIds.Twitter).ItemStatus);

        window.Close();
        workspace.Dispose();
    }

    private static PublishTaskResult OkResult(PublishTask task) => new(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []);
    private static PublishTaskResult FailResult(PublishTask task) => new(task.Id, task.PlatformId, PublishTaskStatus.Failed, AdapterState.Create("fail"), "发布失败原因", [], []);

    private static Guid RegisterImage(TestStore fixture)
    {
        var bytes = Convert.FromBase64String(OnePixelPngBase64);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(path, bytes);
        return fixture.Store.RegisterAsset(path, "img.png", "image/png", bytes.Length).Id;
    }

    private static (CreativeWorkspaceViewModel, MainWindow, PublishService) CreateShell(TestStore fixture, IPublishTaskRunner runner)
    {
        var publish = new PublishService(fixture.Store, runner);
        publish.SetPreflight(new FakePreflight());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        var main = new MainViewModel(workspace,
            new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        return (workspace, new MainWindow { DataContext = main, Width = 1280, Height = 860 }, publish);
    }

    private sealed class FunctionalRunner(Func<PublishTask, int, PublishTaskResult> fn) : IPublishTaskRunner
    {
        private int _n;
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(fn(task, _n++));
    }

    private sealed class FakePreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTarget("fp:" + draft.PlatformId, "已核对账号", "acc-" + draft.PlatformId));
    }

    private sealed class NullTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
