using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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
    public async Task Publish_node_requires_explicit_target_check_and_user_confirm()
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
            publish.SetPreflight(new FakePreflight());
            var node = new PublishNodeViewModel(publish, fixture.Store, draft, confirmation);
            var window = new Window { Content = new PublishNodeView { DataContext = node }, Width = 520, Height = 500 };
            window.Show();
            Assert.False(node.CanConfirm);
            await node.CheckTargetCommand.ExecuteAsync(null);
            Assert.True(node.CanConfirm);
            await node.ConfirmCommand.ExecuteAsync(null);
            for (var attempt = 0; attempt < 50 && fixture.Store.ListPublishTasks(1).FirstOrDefault()?.Status != PublishRunStatus.Submitted; attempt++) await Task.Delay(20);
            Assert.Equal(PublishRunStatus.Submitted, fixture.Store.ListPublishTasks(1).Single().Status);
            Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(draft.Id)!.Status);
            window.Close();
        }
        finally { File.Delete(image); }
    }

    private sealed class FakePreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTarget("default-chrome:user-1", "创作者一号", "user-1"));
    }

    private sealed class SuccessfulPublishRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(
            new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("confirm"), "已提交", [], []));
    }
}

internal sealed class FakeInteractions : IUserInteractions
{
    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel) => Task.FromResult(true);
    public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
}
