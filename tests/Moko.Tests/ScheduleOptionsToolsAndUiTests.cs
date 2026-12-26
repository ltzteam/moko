using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ScheduleOptionsToolsAndUiTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [Fact]
    public async Task Creative_tools_set_clear_and_preserve_schedule_options()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("工具定时");
        var bytes = Convert.FromBase64String(OnePixelPngBase64);
        var assetPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(assetPath, bytes);
        var asset = fixture.Store.RegisterAsset(assetPath, "a.png", "image/png", bytes.Length);
        var registry = PlatformCatalog.CreateRegistry();
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid> { asset.Id }, registry);
        var when = DateTimeOffset.UtcNow.AddHours(4);
        var timeText = PlatformScheduleTime.FormatShanghai(when);

        var createJson = await tools.ExecuteAsync(new ModelToolCall("t1", "create_draft", new System.Text.Json.Nodes.JsonObject
        {
            ["platform"] = "xiaohongshu",
            ["title"] = "测试标题",
            ["body"] = "测试正文",
            ["asset_ids"] = new System.Text.Json.Nodes.JsonArray(asset.Id.ToString()),
            ["schedule_time"] = timeText,
        }), CancellationToken.None);
        var draftId = Guid.Parse(System.Text.Json.JsonDocument.Parse(createJson).RootElement.GetProperty("draft_id").GetString()!);
        var draft = fixture.Store.GetDraft(draftId)!;
        Assert.True(draft.Content.Options?.ScheduleEnabled);
        Assert.Equal(when.ToUniversalTime(), draft.Content.Options!.ScheduleTime!.Value.ToUniversalTime(), TimeSpan.FromMinutes(1));

        // upsert_platform_variant 省略 schedule_time 时保留目标草稿自身定时
        await tools.ExecuteAsync(new ModelToolCall("t2", "upsert_platform_variant", new System.Text.Json.Nodes.JsonObject
        {
            ["target_platform"] = "xiaohongshu",
            ["body"] = "改写后的正文",
        }), CancellationToken.None);
        Assert.True(fixture.Store.GetDraft(draftId)!.Content.Options?.ScheduleEnabled);

        // update_draft 清空定时
        var current = fixture.Store.GetDraft(draftId)!;
        var clearJson = await tools.ExecuteAsync(new ModelToolCall("t3", "update_draft", new System.Text.Json.Nodes.JsonObject
        {
            ["draft_id"] = draftId.ToString(),
            ["expected_revision"] = current.Revision,
            ["title"] = "测试标题",
            ["body"] = "测试正文",
            ["topics"] = new System.Text.Json.Nodes.JsonArray(),
            ["asset_ids"] = new System.Text.Json.Nodes.JsonArray(asset.Id.ToString()),
            ["schedule_time"] = "",
        }), CancellationToken.None);
        Assert.True(System.Text.Json.JsonDocument.Parse(clearJson).RootElement.GetProperty("ok").GetBoolean());
        Assert.False(fixture.Store.GetDraft(draftId)!.Content.Options?.ScheduleEnabled ?? false);

        // 格式非法返回工具错误而不是静默丢失
        var afterClear = fixture.Store.GetDraft(draftId)!;
        var badJson = await tools.ExecuteAsync(new ModelToolCall("t4", "update_draft", new System.Text.Json.Nodes.JsonObject
        {
            ["draft_id"] = draftId.ToString(),
            ["expected_revision"] = afterClear.Revision,
            ["title"] = "测试标题",
            ["body"] = "测试正文",
            ["topics"] = new System.Text.Json.Nodes.JsonArray(),
            ["asset_ids"] = new System.Text.Json.Nodes.JsonArray(asset.Id.ToString()),
            ["schedule_time"] = "随便什么时候",
        }), CancellationToken.None);
        Assert.False(System.Text.Json.JsonDocument.Parse(badJson).RootElement.GetProperty("ok").GetBoolean());
        File.Delete(assetPath);
    }

    [AvaloniaFact]
    public async Task Workspace_schedule_fields_validate_save_and_restore()
    {
        using var fixture = new TestStore();
        var draft = SeedDraft(fixture);
        var publish = new PublishService(fixture.Store, new NoopRunner());
        var interactions0 = new FakeInteractions();
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, interactions0);
        var interactions = new FakeInteractions();
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        var window = new MainWindow { DataContext = main, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            await workspace.OpenDraftFromHistoryAsync(draft.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.True(workspace.ShowScheduleField);
            Assert.False(workspace.EditorScheduleEnabled);

            workspace.EditorScheduleEnabled = true;
            workspace.EditorScheduleTimeText = "2020-01-01 10:00";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(workspace.LiveValidationIssues, issue => issue.Contains("定时"));

            var validText = PlatformScheduleTime.FormatShanghai(DateTimeOffset.UtcNow.AddHours(4));
            workspace.EditorScheduleTimeText = validText;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(workspace.LiveValidationIssues, issue => issue.Contains("定时"));

            Assert.True(await workspace.FlushPendingSaveAsync());
            var saved = fixture.Store.GetDraft(draft.Id)!;
            Assert.True(saved.Content.Options?.ScheduleEnabled);
            Assert.Equal(validText, PlatformScheduleTime.FormatShanghai(saved.Content.Options!.ScheduleTime!.Value));

            // 从数据库重载后控件恢复定时状态与文本
            await workspace.OpenDraftFromHistoryAsync(draft.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.True(workspace.EditorScheduleEnabled);
            Assert.Equal(validText, workspace.EditorScheduleTimeText);
        }
        finally
        {
            window.Close();
            workspace.Dispose();
        }
    }

    private static CreationDraft SeedDraft(TestStore fixture)
    {
        var bytes = Convert.FromBase64String(OnePixelPngBase64);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(path, bytes);
        var assetId = fixture.Store.RegisterAsset(path, "one.png", "image/png", bytes.Length).Id;
        var session = fixture.Store.CreateSession("画布定时");
        return fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [assetId]), PlatformIds.Xiaohongshu);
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

    private sealed class NoopRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }
}
