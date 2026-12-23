using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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

public sealed class InlinePublishCollapseTests
{
    [AvaloniaFact]
    public async Task Inline_publish_card_can_collapse_without_discarding_confirmation()
    {
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("核对收起测试").Id, TestData.Content("标题", "正文内容"), PlatformIds.Xiaohongshu);
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);

        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, new FakeInteractions());
        await workspace.OpenDraftFromHistoryAsync(draft.Id);
        workspace.PublishNode = new PublishNodeViewModel(publish, fixture.Store, draft, confirmation);
        workspace.HasPublishNode = true;

        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions()),
            new SettingsViewModel(new FakeKeyStore(), new NullTransport(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), new FakeInteractions()));
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.True(workspace.InlinePublishExpanded);
        var expandedCard = window.GetVisualDescendants().OfType<PublishNodeView>().Single(c => c.IsEffectivelyVisible);
        Assert.True(expandedCard.Bounds.Height > 100);

        workspace.ToggleInlinePublishExpandedCommand.Execute(null);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.False(workspace.InlinePublishExpanded);
        Assert.True(workspace.HasInlinePublishNode);
        Assert.NotNull(workspace.PublishNode);
        Assert.All(window.GetVisualDescendants().OfType<PublishNodeView>(), c => Assert.False(c.IsEffectivelyVisible));
        Assert.Contains("展开核对", window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible).Select(b => b.Content?.ToString()));

        workspace.ToggleInlinePublishExpandedCommand.Execute(null);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.InlinePublishExpanded);
        Assert.Contains(window.GetVisualDescendants().OfType<PublishNodeView>(), c => c.IsEffectivelyVisible);

        window.Close();
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Failed, AdapterState.Create("x"), "fail", [], []));
    }

    private sealed class NullExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeKeyStore : IApiKeyStore
    {
        public bool IsConfigured() => false;
        public void SaveApiKey(string apiKey) { }
        public void Clear() { }
    }

    private sealed class NullTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
