using Microsoft.Data.Sqlite;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class GroupedHistoryTests
{
    [AvaloniaFact]
    public async Task History_groups_by_work_and_opens_published_url_safely()
    {
        using var fixture = new TestStore();
        var opener = new RecordingUrlOpener();
        var publish = new PublishService(fixture.Store, new InlineRunner());
        var history = new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions(), opener);

        var session = fixture.Store.CreateSession("作品甲");
        var xhs = fixture.Creations.Create(session.Id, TestData.Content("作品标题", "正文"), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, TestData.Content("", "推文"), PlatformIds.Twitter);

        PublishViaStore(fixture.Store, xhs, PublishRunStatus.Submitted, "https://www.xiaohongshu.com/explore/65f0000000000000000000aa");
        PublishViaStore(fixture.Store, tw, PublishRunStatus.Failed, null);
        // 另一个无关作品
        var other = fixture.Store.CreateDraft(fixture.Store.CreateSession("作品乙").Id, TestData.Content("别的", "正文"), PlatformIds.Xiaohongshu);
        PublishViaStore(fixture.Store, other, PublishRunStatus.Submitted, null);

        history.RefreshCommand.Execute(null);

        Assert.True(history.GroupByWork);
        Assert.Equal(2, history.Groups.Count);
        var group = Assert.Single(history.Groups, g => g.Items.Any(i => i.DraftId == xhs.Id));
        Assert.Equal(2, group.Items.Count);
        Assert.Contains("小红书", group.SummaryText);
        Assert.Contains("已提交", group.SummaryText);

        history.SelectedTask = group.Items.Single(i => i.Task.PlatformId == PlatformIds.Xiaohongshu);
        Assert.True(history.SelectedTask.CanOpenPublishedUrl);
        await history.OpenPublishedUrlCommand.ExecuteAsync(null);
        Assert.Equal(["https://www.xiaohongshu.com/explore/65f0000000000000000000aa"], opener.OpenedUrls);

        // 非法 scheme 拒绝打开
        var taskId = history.SelectedTask.Task.Id;
        using (var connection = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE publish_tasks SET published_url='javascript:alert(1)' WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", taskId.ToString());
            cmd.ExecuteNonQuery();
        }
        history.RefreshCommand.Execute(null);
        var refreshedItem = Assert.Single(history.Tasks, t => t.Task.Id == taskId);
        Assert.False(refreshedItem.CanOpenPublishedUrl);
        history.SelectedTask = refreshedItem;
        await history.OpenPublishedUrlCommand.ExecuteAsync(null);
        Assert.Single(opener.OpenedUrls);

        // 切换平铺与分组视图在真实窗口中显示
        history.SelectedTask = group.Items[0];
        var settings = new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), new FakeInteractions());
        var main = new MainViewModel(CreateWorkspace(fixture, publish), history, settings, new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), new FakeInteractions()));
        var window = new MainWindow { DataContext = main, Width = 1280, Height = 860 };
        window.Show();
        main.NavigateCommand.Execute(AppPage.Publish);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.NotNull(window.GetVisualDescendants().OfType<ItemsControl>().FirstOrDefault(c => c.Name == "GroupedHistoryList" && c.IsEffectivelyVisible));
        Assert.Null(window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(c => c.Name == "FlatTasksList" && c.IsEffectivelyVisible));

        history.ToggleGroupModeCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.NotNull(window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(c => c.Name == "FlatTasksList" && c.IsEffectivelyVisible));

        window.Close();
    }

    [AvaloniaFact]
    public async Task History_refreshes_live_when_task_progress_events_arrive_before_completion()
    {
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("实时进度").Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ProgressReportingRunner(async (task, ct, progress) =>
        {
            progress!.Report(new PublishTaskProgress("title", "{\"step\":\"title\"}", "正在上传图片", false, []));
            reported.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []);
        });
        var publish = new PublishService(fixture.Store, runner);
        var history = new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions(), new RecordingUrlOpener());

        var conf = publish.Prepare(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(conf.Id, new PublishTarget("fp", "账号", "acc"));
        await publish.ConfirmAsync(conf.Id);
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(2));

        for (var i = 0; i < 100; i++)
        {
            Dispatcher.UIThread.RunJobs();
            var item = history.Tasks.FirstOrDefault(t => t.Task.DraftId == draft.Id);
            if (item is { Task.Status: PublishRunStatus.Running }) break;
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(history.Tasks, t => t.Task.DraftId == draft.Id && t.Task.Status == PublishRunStatus.Running && t.Task.Message == "正在上传图片");

        release.TrySetResult();
        for (var i = 0; i < 200; i++)
        {
            if (fixture.Store.GetDraft(draft.Id)!.Status == DraftStatus.Submitted) break;
            await Task.Delay(20);
        }
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(draft.Id)!.Status);
    }

    private static void PublishViaStore(IMokoStore store, CreationDraft draft, PublishRunStatus status, string? url)
    {
        var conf = store.PreparePublish(draft.Id, draft.Revision);
        store.BindPublishTarget(conf.Id, new PublishTarget("fp:" + draft.PlatformId, "账号", "acc"));
        var task = store.ConfirmPublish(conf.Id, draft.Revision, "fp:" + draft.PlatformId);
        store.CompletePublish(new PublishCompletion(task.Id, status, "{}", "结果", status == PublishRunStatus.Submitted, [], url, null));
    }

    private sealed class InlineRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ProgressReportingRunner(Func<PublishTask, CancellationToken, IProgress<PublishTaskProgress>?, Task<PublishTaskResult>> fn) : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => fn(task, cancellationToken, null);
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken, IProgress<PublishTaskProgress>? progress) => fn(task, cancellationToken, progress);
    }

    private sealed class RecordingUrlOpener : IExternalUrlOpener
    {
        public List<string> OpenedUrls { get; } = [];
        public Task OpenAsync(string url) { OpenedUrls.Add(url); return Task.CompletedTask; }
    }

    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture, PublishService publish) =>
        new(fixture.Store, fixture.Creations, fixture.Assets, new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, new FakeInteractions());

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
