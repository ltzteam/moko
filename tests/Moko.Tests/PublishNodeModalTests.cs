using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublishNodeModalTests
{
    [AvaloniaFact]
    public async Task Manual_publish_modal_keeps_actions_visible_and_blocks_top_navigation_at_minimum_size()
    {
        using var fixture = new TestStore();
        var (main, window, publish) = CreateShell(fixture);
        var draft = SeedDraft(fixture);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        await main.Creative.OpenDraftFromHistoryAsync(draft.Id);
        await main.Creative.OpenPublishCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(main.Creative.ManualPublishOpen);
        var navPublish = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("nav") && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "发布"));
        Assert.False(navPublish.IsEnabled);
        main.NavigateCommand.Execute(AppPage.Publish);
        Assert.True(main.IsCreative);

        window.Width = 960;
        window.Height = 640;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var confirmButton = window.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, "确认发布") && b.IsEffectivelyVisible);
        Assert.True(confirmButton.IsVisible);
        var bottomRight = confirmButton.TranslatePoint(new Point(confirmButton.Bounds.Width, confirmButton.Bounds.Height), window);
        Assert.NotNull(bottomRight);
        Assert.InRange(bottomRight!.Value.Y, 1, 640);

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(main.Creative.ManualPublishOpen);

        main.NavigateCommand.Execute(AppPage.Publish);
        Assert.True(main.IsPublish);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Busy_publish_cannot_be_dismissed_by_cancel_escape_or_backdrop()
    {
        using var fixture = new TestStore();
        var gate = new TaskCompletionSource<PublishTaskResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new GatedPublishRunner(gate);
        var (main, window, publish) = CreateShell(fixture, runner);
        var draft = SeedDraft(fixture);
        window.Show();
        await main.Creative.OpenDraftFromHistoryAsync(draft.Id);
        await main.Creative.OpenPublishCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        var node = main.Creative.PublishNode!;
        Assert.False(node.CanConfirm);
        await node.CheckTargetCommand.ExecuteAsync(null);
        Assert.True(node.CanConfirm);

        await node.ConfirmCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(node.Busy);
        Assert.False(node.CanClose);

        node.CancelCommand.Execute(null);
        Assert.True(main.Creative.ManualPublishOpen);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.True(main.Creative.ManualPublishOpen);

        gate.SetResult(new PublishTaskResult(Guid.Empty, PlatformIds.Xiaohongshu, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "已提交", [], []));
        for (var i = 0; i < 100 && node.Busy; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.False(node.Busy);
        Assert.True(node.Submitted);
        node.CancelCommand.Execute(null);
        Assert.False(main.Creative.ManualPublishOpen);
        window.Close();
    }

    [Theory]
    [InlineData(PublishRunStatus.Submitted, false)]
    [InlineData(PublishRunStatus.RecordFailed, false)]
    [InlineData(PublishRunStatus.NeedsHuman, true)]
    [InlineData(PublishRunStatus.Failed, true)]
    [InlineData(PublishRunStatus.Cancelled, true)]
    public void Commit_warning_only_shows_when_result_is_uncertain(PublishRunStatus status, bool expected)
    {
        var task = new PublishTask(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), PlatformIds.Xiaohongshu, status, "{}", null, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var confirmation = new PublishConfirmation(task.ConfirmationId, task.DraftId, 1, TestData.Content(), PublishTarget.Unconfirmed, PublishConfirmationStatus.Accepted, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var item = new PublishTaskItem(new PublishTaskOverview(task, Guid.NewGuid(), confirmation), null);
        Assert.Equal(expected, item.ShowCommitWarning);
    }

    [AvaloniaFact]
    public void Validation_errors_use_neutral_error_status_instead_of_green_prompt()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("空白");
        var draft = fixture.Creations.CreateBlank(session.Id);
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var publish = new PublishService(fixture.Store, new GatedPublishRunner(null));
        var node = new PublishNodeViewModel(publish, fixture.Store, draft, confirmation);

        Assert.True(node.HasIssues);
        Assert.False(node.CanConfirm);
        Assert.Equal("请先修复以上问题后再确认发布。", node.Status);
    }

    private static CreationDraft SeedDraft(TestStore fixture)
    {
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(image, [137, 80, 78, 71]);
        var asset = fixture.Store.RegisterAsset(image, "cover.png", "image/png", 4);
        var session = fixture.Store.CreateSession("创作");
        return fixture.Creations.Create(session.Id, TestData.Content("有效标题", "有效正文") with { AssetIds = [asset.Id] });
    }

    private static (MainViewModel Main, MainWindow Window, PublishService Publish) CreateShell(TestStore fixture, IPublishTaskRunner? runner = null)
    {
        var publish = new PublishService(fixture.Store, runner ?? new GatedPublishRunner(null));
        publish.SetPreflight(new StubPreflight());
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load());
        var interactions = new FakeInteractions();
        var creative = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, interactions);
        var history = new PublishHistoryViewModel(fixture.Store, publish, interactions);
        var settings = new SettingsViewModel(new KeychainSecretStore(), new DisconnectedTransportStub(), interactions);
        var diagnostics = new DiagnosticsViewModel(new SerialRunner(), new NoopExecutor(), interactions);
        var main = new MainViewModel(creative, history, settings, diagnostics);
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 872 };
        return (main, window, publish);
    }

    private sealed class StubPreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTarget("default-chrome:test-account", "测试账号", "test-account"));
    }

    private sealed class DisconnectedTransportStub : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoopExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class GatedPublishRunner(TaskCompletionSource<PublishTaskResult>? gate) : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
        {
            if (gate is not null) return gate.Task;
            return Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "已提交", [], []));
        }
    }
}
