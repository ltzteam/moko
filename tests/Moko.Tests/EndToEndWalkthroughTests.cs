using System.Text.Json.Nodes;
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

public sealed class EndToEndWalkthroughTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [AvaloniaFact]
    public async Task Full_creative_to_needs_human_and_history_retry_flow_is_coherent()
    {
        using var fixture = new TestStore();
        var imagePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(imagePath, Convert.FromBase64String(OnePixelPngBase64));
        var model = new FakeChatModel();

        var runner = new MutableRunner(PublishTaskStatus.NeedsHuman);
        var publish = new PublishService(fixture.Store, runner);
        publish.SetPreflight(new DemoPreflight());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()), publish, interactions);
        var history = new PublishHistoryViewModel(fixture.Store, publish, interactions);
        var main = new MainViewModel(workspace, history, new SettingsViewModel(new FakeKeyStore(), new NullTransport(), interactions), new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();

        // 1. Attach chat image then ask AI to create draft using it.
        await workspace.AttachImageFilesAsync([imagePath]);
        Assert.Single(workspace.PendingAttachments);
        var authorizedImageId = workspace.PendingImageIds.Single();
        var createCall = new ModelToolCall("t1", "create_draft", new JsonObject
        {
            ["title"] = "周末手冲咖啡指南",
            ["body"] = "水温 92 度，粉水比 1:15。",
            ["topics"] = new JsonArray("咖啡", "周末"),
            ["asset_ids"] = new JsonArray(authorizedImageId.ToString()),
        });
        model.Rounds = [[new ToolCallDelta(createCall)], [new TextDelta("已为你整理好初稿，可以在右侧直接修改。")]];
        workspace.Composer = "把手冲咖啡参数整理成笔记，配图用我上传的封面";
        await workspace.SendCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(workspace.HasDraft, workspace.StatusMessage);
        Assert.True(workspace.ShowSplit);
        Assert.Equal("周末手冲咖啡指南", workspace.EditorTitle);
        Assert.Single(workspace.Assets);
        Assert.Empty(workspace.PendingAttachments);

        // 2. Manual edit saved as snapshot during publish preparation; modal opens without precheck.
        workspace.EditorBody = "修改后：水温 90 度，粉水比 1:16。";
        await workspace.OpenPublishCommand.ExecuteAsync(null);
        Assert.True(main.Creative.ManualPublishOpen);
        var node = main.Creative.PublishNode!;
        Assert.False(node.CanConfirm);

        // 3. Explicit target precheck binds real account.
        await node.CheckTargetCommand.ExecuteAsync(null);
        Assert.True(node.TargetConfirmed);
        Assert.Equal("手冲爱好者小M", node.TargetName);
        Assert.True(node.CanConfirm);
        Assert.Equal("修改后：水温 90 度，粉水比 1:16。", fixture.Store.GetPublishConfirmation(node.ConfirmationId)!.Snapshot.Body);

        // 4. Confirm -> simulated NeedsHuman outcome updates history and unlocks draft for follow-up.
        await node.ConfirmCommand.ExecuteAsync(null);
        for (var i = 0; i < 100 && fixture.Store.ListPublishTasks(1).FirstOrDefault()?.Status is not PublishRunStatus.NeedsHuman; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(node.Submitted == false);
        Assert.False(node.Busy);
        Assert.Equal("本次发布未完成，可核对当前页面后继续发布。", node.Status);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraftBySession(workspace.CurrentSessionId!.Value)!.Status);

        // Close the completed modal and navigate to publish history.
        node.CancelCommand.Execute(null);
        Assert.False(main.Creative.ManualPublishOpen);
        main.NavigateCommand.Execute(AppPage.Publish);
        Dispatcher.UIThread.RunJobs();
        Assert.True(main.IsPublish);
        Assert.Single(history.Tasks);
        Assert.Equal("需要人工核对", history.SelectedTask!.Status);
        Assert.True(history.SelectedTask.CanRetry);

        // 5. Retry from history never submits directly; returns to creative with fresh publish check modal.
        await history.RetryPublishCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(main.IsCreative);
        Assert.True(main.Creative.ManualPublishOpen);
        Assert.Single(fixture.Store.ListPublishTasks(10));
        Assert.Equal(1, runner.Calls);

        window.Close();
    }

    [AvaloniaFact]
    public void Diagnostics_view_exposes_mock_scenarios_and_busy_states()
    {
        var interactions = new FakeInteractions();
        var vm = new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions);
        var view = new DiagnosticsView { DataContext = vm };
        var window = new Window { Content = view, Width = 1440, Height = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(11, vm.Scenarios.Count);
        var mockFlow = vm.Flows.First(f => f.IsMock);
        vm.SelectedFlow = mockFlow;
        Assert.True(vm.SelectedFlow.IsMock);
        Assert.NotNull(view.FindControl<ComboBox>("ScenarioCombo"));

        vm.Busy = true;
        var runButton = window.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, "运行本地诊断"));
        Assert.False(runButton.IsEnabled);
        vm.Busy = false;
        Assert.True(runButton.IsEnabled);
        window.Close();
    }

    private sealed class MutableRunner(PublishTaskStatus initial) : IPublishTaskRunner
    {
        public int Calls { get; private set; }
        public PublishTaskStatus Status = initial;
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, Status, AdapterState.Create("done"), "模拟需人工核对", [], []));
        }
    }

    private sealed class DemoPreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTarget("default-chrome:coffee-user", "手冲爱好者小M", "coffee-user"));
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

    private sealed class NullExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
