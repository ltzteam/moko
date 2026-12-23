using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class UiAndViewModelTests
{
    [AvaloniaFact]
    public async Task Workspace_expands_in_place_only_after_tool_creates_draft()
    {
        using var fixture = new TestStore();
        var call = new ModelToolCall("create", "create_draft", new JsonObject
        {
            ["title"] = "新创作",
            ["body"] = "正文",
            ["topics"] = new JsonArray(),
            ["asset_ids"] = new JsonArray(),
        });
        var model = new FakeChatModel([new ToolCallDelta(call)], [new TextDelta("已生成")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());
        var publish = new PublishService(fixture.Store, new SuccessfulPublishRunner());
        using var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, new FakeInteractions());
        Assert.True(workspace.IsStarting);
        Assert.False(workspace.HasDraft);
        workspace.Composer = "帮我写一篇笔记";
        await workspace.SendCommand.ExecuteAsync(null);
        Assert.True(workspace.HasDraft);
        Assert.True(workspace.ShowSplit);
        Assert.False(workspace.ShowConversationOnly);
        Assert.Equal("新创作", workspace.EditorTitle);
    }

    [AvaloniaFact]
    public async Task Publish_node_opens_without_auto_precheck_and_requires_target_check_before_confirm()
    {
        using var fixture = new TestStore();
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(image, [1]);
        try
        {
            var asset = fixture.Store.RegisterAsset(image, "one.png", "image/png", 1);
            var session = fixture.Store.CreateSession("创作");
            var draft = fixture.Creations.Create(session.Id, TestData.Content() with { AssetIds = [asset.Id] });
            var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
            var publish = new PublishService(fixture.Store, new SuccessfulPublishRunner());
            var preflight = new FakePreflight();
            publish.SetPreflight(preflight);
            var node = new PublishNodeViewModel(publish, fixture.Store, draft, confirmation);
            var window = new Window { Content = new PublishNodeView { DataContext = node }, Width = 520, Height = 500 };
            window.Show();
            Assert.False(node.CanConfirm);
            Assert.False(node.TargetConfirmed);
            Assert.Equal(0, preflight.Calls);
            Assert.True(node.CanCheckTarget);

            await node.CheckTargetCommand.ExecuteAsync(null);

            Assert.Equal(1, preflight.Calls);
            Assert.True(node.TargetConfirmed);
            Assert.Equal("创作者一号", node.TargetName);
            Assert.True(node.CanConfirm);

            await node.ConfirmCommand.ExecuteAsync(null);
            for (var attempt = 0; attempt < 50 && fixture.Store.ListPublishTasks(1).FirstOrDefault()?.Status != PublishRunStatus.Submitted; attempt++) await Task.Delay(20);
            Assert.Equal(PublishRunStatus.Submitted, fixture.Store.ListPublishTasks(1).Single().Status);
            Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(draft.Id)!.Status);
            Assert.Equal(1, preflight.Calls);
            window.Close();
        }
        finally { File.Delete(image); }
    }

    [AvaloniaFact]
    public async Task Failed_publish_can_be_confirmed_again_from_the_same_node()
    {
        using var fixture = new TestStore();
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(image, [1]);
        try
        {
            var asset = fixture.Store.RegisterAsset(image, "one.png", "image/png", 1);
            var session = fixture.Store.CreateSession("创作");
            var draft = fixture.Creations.Create(session.Id, TestData.Content() with { AssetIds = [asset.Id] });
            var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
            var publish = new PublishService(fixture.Store, new FailedPublishRunner());
            var preflight = new FakePreflight();
            publish.SetPreflight(preflight);
            var node = new PublishNodeViewModel(publish, fixture.Store, draft, confirmation);
            publish.PublishCompleted += node.OnPublishCompleted;
            var firstConfirmation = node.ConfirmationId;

            await node.CheckTargetCommand.ExecuteAsync(null);
            Assert.True(node.CanConfirm);
            await node.ConfirmCommand.ExecuteAsync(null);
            for (var attempt = 0; attempt < 50 && node.Busy; attempt++) await Task.Delay(20);

            Assert.False(node.Busy);
            Assert.False(node.CanConfirm, "A newly prepared confirmation requires target check again");
            Assert.NotEqual(firstConfirmation, node.ConfirmationId);
            Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status);
            await node.CheckTargetCommand.ExecuteAsync(null);
            Assert.True(node.CanConfirm);
            await node.ConfirmCommand.ExecuteAsync(null);
            for (var attempt = 0; attempt < 50 && fixture.Store.ListPublishTasks(2).Count < 2; attempt++) await Task.Delay(20);
            Assert.Equal(2, fixture.Store.ListPublishTasks(2).Count);
        }
        finally { File.Delete(image); }
    }

    [AvaloniaFact]
    public void Publish_history_searches_filters_and_loads_snapshot_detail()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content("春日散步", "一份完整正文"));
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(confirmation.Id, new PublishTarget("default-chrome:user-1", "创作者一号", "user-1"));
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, "default-chrome:user-1");
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Submitted, "{}", "已提交", true,
            [new AuditEventRecord(0, DateTimeOffset.UtcNow, "observation", "{}")]));
        var publish = new PublishService(fixture.Store, new SuccessfulPublishRunner());
        using var history = new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions());

        Assert.Single(history.Tasks);
        Assert.Equal("春日散步", history.SelectedTask!.Title);
        Assert.Equal("一份完整正文", history.SelectedDetail!.Body);
        Assert.Single(history.SelectedDetail.Events);
        history.SelectFilterCommand.Execute(PublishHistoryFilter.Attention);
        Assert.Empty(history.Tasks);
        Assert.Null(history.SelectedDetail);
        history.SelectFilterCommand.Execute(PublishHistoryFilter.All);
        history.SearchText = "创作者一号";
        Assert.Single(history.Tasks);
        history.SearchText = "没有匹配内容";
        Assert.Empty(history.Tasks);
        Assert.Contains("没有符合条件", history.EmptyText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Publish_history_retry_requires_commit_warning_and_never_submits_directly()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.NeedsHuman, "{}", "提交结果未知", true, []));
        var publish = new PublishService(fixture.Store, new SuccessfulPublishRunner());
        var interactions = new FakeInteractions();
        using var history = new PublishHistoryViewModel(fixture.Store, publish, interactions);
        Guid? requested = null;
        history.RetryPublishRequested = id => { requested = id; return Task.CompletedTask; };

        await history.RetryPublishCommand.ExecuteAsync(null);

        Assert.True(history.SelectedTask!.CanRetry);
        Assert.Equal(1, interactions.ConfirmationCalls);
        Assert.Equal(draft.Id, requested);
        Assert.Single(fixture.Store.ListPublishTasks(10));

        requested = null;
        interactions.ConfirmationResult = false;
        await history.RetryPublishCommand.ExecuteAsync(null);
        Assert.Null(requested);
        Assert.False(history.Busy);
        Assert.Single(fixture.Store.ListPublishTasks(10));
    }

    [Theory]
    [InlineData(PublishRunStatus.Queued, false)]
    [InlineData(PublishRunStatus.Running, false)]
    [InlineData(PublishRunStatus.NeedsHuman, true)]
    [InlineData(PublishRunStatus.Submitted, false)]
    [InlineData(PublishRunStatus.Failed, true)]
    [InlineData(PublishRunStatus.Cancelled, true)]
    [InlineData(PublishRunStatus.RecordFailed, false)]
    public void Publish_history_only_allows_safe_retry_states(PublishRunStatus status, bool canRetry)
    {
        var draftId = Guid.NewGuid();
        var task = new PublishTask(Guid.NewGuid(), draftId, Guid.NewGuid(), PlatformIds.Xiaohongshu, status, "{}", null, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var confirmation = new PublishConfirmation(task.ConfirmationId, draftId, 1, TestData.Content(), PublishTarget.Unconfirmed, PublishConfirmationStatus.Accepted, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var item = new PublishTaskItem(new PublishTaskOverview(task, Guid.NewGuid(), confirmation), null);
        Assert.Equal(canRetry, item.CanRetry);
    }

    [AvaloniaFact]
    public async Task Publish_history_refreshes_when_publish_completes()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var publish = new PublishService(fixture.Store, new SuccessfulPublishRunner());
        using var history = new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions());
        Assert.Empty(history.Tasks);

        var task = await publish.ConfirmAsync(confirmation.Id);
        for (var attempt = 0; attempt < 50 && history.Tasks.FirstOrDefault()?.Task.Status != PublishRunStatus.Submitted; attempt++) await Task.Delay(20);

        Assert.Equal(task.Id, history.Tasks.Single().Id);
        Assert.Equal(PublishRunStatus.Submitted, history.Tasks.Single().Task.Status);
    }

    [AvaloniaFact]
    public async Task History_actions_open_copy_and_prepare_without_confirming_publish()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("原创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Failed, "{}", "模拟失败", false, []));
        var publish = new PublishService(fixture.Store, new SuccessfulPublishRunner());
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load());
        using var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, new FakeInteractions());

        await workspace.RetryPublishFromHistoryAsync(draft.Id);
        Assert.Equal(session.Id, workspace.CurrentSessionId);
        Assert.True(workspace.ManualPublishOpen);
        Assert.Single(fixture.Store.ListPublishTasks(10));

        await workspace.CopyDraftFromHistoryAsync(draft.Id);
        Assert.NotEqual(session.Id, workspace.CurrentSessionId);
        Assert.False(workspace.ManualPublishOpen);
        Assert.Equal("测试标题（副本）", workspace.EditorTitle);
    }

    [AvaloniaFact]
    public void Redesigned_shell_loads_publish_records_and_nested_diagnostics()
    {
        var window = new Moko.Desktop.MainWindow { Width = 1200, Height = 800 };
        window.Show();
        var labels = window.GetVisualDescendants().OfType<Button>().Select(button => button.Content as string ?? string.Concat(button.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text))).Where(text => text.Length > 0).ToArray();
        Assert.Contains("发布", labels);
        Assert.Contains("发布记录", labels);
        Assert.Contains("诊断工具", labels);
        Assert.DoesNotContain("诊断", labels);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Diagnostics_image_picker_preserves_every_selected_path()
    {
        var interactions = new FakeInteractions { Images = ["/tmp/one.png", "/tmp/two.png"] };
        var diagnostics = new DiagnosticsViewModel(new SerialRunner(), new UnusedExecutor(), interactions);

        await diagnostics.PickAssetCommand.ExecuteAsync(null);

        Assert.Equal($"/tmp/one.png{Environment.NewLine}/tmp/two.png", diagnostics.AssetPath);
        diagnostics.SelectedScenario = diagnostics.Scenarios.Single(item => item.Id == "captcha");
        Assert.Equal("captcha", diagnostics.MockScenario);
        Assert.Equal(11, diagnostics.Scenarios.Count);
    }

    private sealed class UnusedExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakePreflight : IPublishTargetPreflight
    {
        public int Calls { get; private set; }
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new PublishTarget("default-chrome:user-1", "创作者一号", "user-1"));
        }
    }

    private sealed class FailedPublishRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(
            new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Failed, AdapterState.Create("review"), "模拟失败", [], []));
    }

    private sealed class SuccessfulPublishRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(
            new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("confirm"), "已提交", [], []));
    }
}

internal sealed class FakeInteractions : IUserInteractions
{
    public IReadOnlyList<string> Images { get; set; } = [];
    public int ConfirmationCalls { get; private set; }
    public string? LastConfirmationMessage { get; private set; }
    public bool ConfirmationResult { get; set; } = true;
    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel)
    {
        ConfirmationCalls++;
        LastConfirmationMessage = message;
        return Task.FromResult(ConfirmationResult);
    }
    public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult(Images);
    public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
}
