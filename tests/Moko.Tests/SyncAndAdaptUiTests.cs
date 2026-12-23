using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class SyncAndAdaptUiTests
{
    [AvaloniaFact]
    public async Task Sync_panel_defaults_to_skip_for_independent_edits_and_applies_explicit_overwrite()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture, new FakeChatModel());
        var source = fixture.Creations.Create(fixture.Store.CreateSession("同步 UI").Id, new DraftContent("主稿", "主稿 v1", ["咖啡"], []), PlatformIds.Xiaohongshu);
        var derived = fixture.Creations.DeriveVariant(source.Id, PlatformIds.Twitter).Draft;
        derived = fixture.Creations.UpdateManually(derived.Id, derived.Revision, derived.Content with { Body = "Twitter 独立润色" });
        source = fixture.Creations.UpdateManually(source.Id, source.Revision, source.Content with { Body = "主稿 v2" });

        await workspace.OpenDraftFromHistoryAsync(source.Id);
        await workspace.OpenSyncPanelCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(workspace.SyncPanelOpen);
        var item = Assert.Single(workspace.SyncTargets);
        Assert.True(item.HasIndependentEdits);
        Assert.Equal("跳过", item.SelectedChoice);

        await workspace.ApplySyncPanelCommand.ExecuteAsync(null);
        Assert.Equal("Twitter 独立润色", fixture.Store.GetDraft(derived.Id)!.Content.Body);

        // 显式选择覆盖
        await workspace.OpenSyncPanelCommand.ExecuteAsync(null);
        Assert.Single(workspace.SyncTargets).SelectedChoice = "覆盖同步";
        await workspace.ApplySyncPanelCommand.ExecuteAsync(null);
        Assert.False(workspace.SyncPanelOpen);
        Assert.Equal("主稿 v2", fixture.Store.GetDraft(derived.Id)!.Content.Body);

        workspace.Dispose();
    }

    [AvaloniaFact]
    public async Task Adapt_current_variant_invokes_agent_upsert_and_supports_undo()
    {
        using var fixture = new TestStore();
        var model = new FakeChatModel(
            [new ToolCallDelta(new ModelToolCall("t1", "upsert_platform_variant", new JsonObject
            {
                ["target_platform"] = "twitter",
                ["body"] = "AI 浓缩后的推文",
                ["topics"] = new JsonArray("咖啡"),
            }))],
            [new TextDelta("已为 Twitter 版本完成浓缩适配。")]);
        var workspace = CreateWorkspace(fixture, model);

        var source = fixture.Creations.Create(fixture.Store.CreateSession("适配 UI").Id, new DraftContent("长文", string.Concat(Enumerable.Repeat("长段落内容。", 80)), ["咖啡"], []), PlatformIds.Xiaohongshu);
        var tw = fixture.Creations.DeriveVariant(source.Id, PlatformIds.Twitter).Draft;
        await workspace.OpenDraftFromHistoryAsync(source.Id);
        await workspace.SelectVariantCommand.ExecuteAsync(tw.Id);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.ShowAdaptCurrentVariant);

        await workspace.AdaptCurrentVariantCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("AI 浓缩后的推文", fixture.Store.GetDraft(tw.Id)!.Content.Body);
        Assert.Equal("AI 浓缩后的推文", workspace.EditorBody);
        Assert.True(workspace.CanUndo);

        await workspace.UndoCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(tw.Content.Body, fixture.Store.GetDraft(tw.Id)!.Content.Body);

        workspace.Dispose();
    }

    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture, FakeChatModel model)
    {
        var publish = new PublishService(fixture.Store, new NoopRunner());
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load(), PlatformCatalog.CreateRegistry());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, new FakeInteractions());
        return workspace;
    }

    private sealed class NoopRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }
}
