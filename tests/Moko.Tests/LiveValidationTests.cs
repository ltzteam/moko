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

public sealed class LiveValidationTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [AvaloniaFact]
    public async Task Xiaohongshu_canvas_shows_live_title_body_topic_and_image_validation()
    {
        using var fixture = new TestStore();
        var (workspace, window) = CreateWorkspace(fixture);
        var draft = SeedDraft(fixture, PlatformIds.Xiaohongshu, imageCount: 1);
        window.Show();
        await workspace.OpenDraftFromHistoryAsync(draft.Id);
        Dispatcher.UIThread.RunJobs();

        Assert.True(workspace.ShowTitleField);
        Assert.True(workspace.ShowTitleLengthHint);
        Assert.True(workspace.ShowContentLengthHint);
        Assert.Contains("20", workspace.TitleLengthHint);
        Assert.Contains("1000", workspace.ContentLengthHint);
        Assert.False(workspace.ContentLengthIsError);

        workspace.EditorTitle = new string('题', 21);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.TitleLengthIsError);
        Assert.Contains(workspace.LiveValidationIssues, issue => issue.Contains("标题最多 20"));
        var summary = window.GetVisualDescendants().OfType<ItemsControl>().FirstOrDefault(c => c.Name == "LiveValidationItems");
        Assert.NotNull(summary);
        Assert.True(summary!.IsEffectivelyVisible);

        workspace.EditorTitle = "合适标题";
        workspace.EditorTopics = string.Join(",", Enumerable.Range(0, 11).Select(i => $"话题{i}"));
        Dispatcher.UIThread.RunJobs();
        Assert.False(workspace.TitleLengthIsError);
        Assert.DoesNotContain(workspace.LiveValidationIssues, issue => issue.Contains("标题最多 20"));
        Assert.Contains(workspace.LiveValidationIssues, issue => issue.Contains("话题最多 10"));
        Assert.True(workspace.TopicsCountIsError);

        workspace.EditorTopics = "";
        workspace.EditorBody = new string('文', 1001);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.ContentLengthIsError);
        Assert.Contains(workspace.LiveValidationIssues, issue => issue.Contains("1000"));

        window.Close();
        workspace.Dispose();
    }

    [AvaloniaFact]
    public async Task Twitter_canvas_shows_weighted_length_and_media_limit_from_capability()
    {
        using var fixture = new TestStore();
        var (workspace, window) = CreateWorkspace(fixture);
        var draft = SeedDraft(fixture, PlatformIds.Twitter, imageCount: 0);
        window.Show();
        await workspace.OpenDraftFromHistoryAsync(draft.Id);
        Dispatcher.UIThread.RunJobs();

        Assert.False(workspace.ShowTitleField);
        Assert.False(workspace.ShowTitleLengthHint);
        Assert.True(workspace.ShowContentLengthHint);
        Assert.Contains("280", workspace.ContentLengthHint);

        workspace.EditorBody = new string('汉', 141);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.ContentLengthIsError);
        Assert.Contains(workspace.LiveValidationIssues, issue => issue.Contains("280"));

        workspace.EditorBody = "短推文";
        var imageIds = Enumerable.Range(0, 5).Select(i => RegisterImage(fixture, i)).ToArray();
        var updated = fixture.Creations.UpdateManually(draft.Id, draft.Revision, draft.Content with { Body = "短推文", AssetIds = imageIds });
        workspace.ApplyRemoteDraft(updated);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(workspace.LiveValidationIssues, issue => issue.Contains("配图最多 4 张"));

        window.Close();
        workspace.Dispose();
    }

    private static Guid RegisterImage(TestStore fixture, int index)
    {
        var bytes = Convert.FromBase64String(OnePixelPngBase64);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(path, bytes);
        return fixture.Store.RegisterAsset(path, $"image-{index}.png", "image/png", bytes.Length).Id;
    }

    private static CreationDraft SeedDraft(TestStore fixture, string platformId, int imageCount)
    {
        var session = fixture.Store.CreateSession("实时校验");
        var ids = Enumerable.Range(0, imageCount).Select(i => RegisterImage(fixture, i)).ToArray();
        return fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", [], ids), platformId);
    }

    private static (CreativeWorkspaceViewModel Workspace, MainWindow Window) CreateWorkspace(TestStore fixture)
    {
        var publish = new PublishService(fixture.Store, new NoopRunner());
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, interactions);
        var main = new MainViewModel(
            workspace,
            new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        return (workspace, new MainWindow { DataContext = main, Width = 1280, Height = 860 });
    }

    private sealed class NoopRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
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
