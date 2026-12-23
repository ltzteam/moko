using Moko.Application;
using Moko.Domain;
using Moko.Desktop.ViewModels;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterDerivationTests
{
    [Fact]
    public void Store_derives_xiaohongshu_to_twitter_in_same_creation_and_preserves_source()
    {
        using var fixture = new TestStore();
        var imageIds = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var file = Path.Combine(Path.GetTempPath(), $"moko-derive-{Guid.NewGuid()}.png");
            File.WriteAllBytes(file, [(byte)i, 2, 3]);
            imageIds.Add(fixture.Store.RegisterAsset(file, $"p{i}.png", "image/png", 3).Id);
        }
        var session = fixture.Store.CreateSession("原小红书创作");
        var source = fixture.Store.CreateDraft(session.Id, new DraftContent("原标题", "原笔记正文", ["分享"], imageIds), PlatformIds.Xiaohongshu);

        var sessionTitleBefore = fixture.Store.GetSession(session.Id)!.Title;
        var derived = fixture.Store.DeriveDraft(source.Id, PlatformIds.Twitter);

        Assert.Equal(source.SessionId, derived.SessionId);
        Assert.Equal(source.CreationId, derived.CreationId);
        Assert.Equal(PlatformIds.Twitter, derived.PlatformId);
        Assert.Equal(DraftStatus.Draft, derived.Status);
        Assert.Equal(source.Content.Body, derived.Content.Body);
        Assert.Equal(source.Content.Topics, derived.Content.Topics);
        Assert.Equal(imageIds.Take(4), derived.Content.AssetIds); // 仅取前 4 张并保序

        var unchanged = fixture.Store.GetDraft(source.Id)!;
        Assert.Equal(source.Revision, unchanged.Revision);
        Assert.Equal(PlatformIds.Xiaohongshu, unchanged.PlatformId);
        Assert.Equal(imageIds, unchanged.Content.AssetIds);
        Assert.Equal(6, fixture.Store.GetDraft(source.Id)!.Content.AssetIds.Count);

        var reopened = fixture.Reopen().GetDraft(derived.Id)!;
        Assert.Equal(PlatformIds.Twitter, reopened.PlatformId);
        Assert.Equal(4, reopened.Content.AssetIds.Count);
        Assert.Equal(sessionTitleBefore, fixture.Store.GetSession(derived.SessionId)!.Title);
        Assert.Equal(DraftChangeKind.Copied, fixture.Store.GetLatestTrackedRevision(derived.Id)!.Kind);
    }

    [Fact]
    public void Store_derives_twitter_to_xiaohongshu_with_provisional_title()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("推文会话");
        var source = fixture.Store.CreateDraft(session.Id, new DraftContent("", "第一条推文的第一句话，作为笔记临时标题。", ["Moko"], []), PlatformIds.Twitter);

        var sessionTitleBefore = fixture.Store.GetSession(session.Id)!.Title;
        var derived = fixture.Store.DeriveDraft(source.Id, PlatformIds.Xiaohongshu);

        Assert.Equal(PlatformIds.Xiaohongshu, derived.PlatformId);
        Assert.False(string.IsNullOrWhiteSpace(derived.Content.Title));
        Assert.Equal(source.Content.Body, derived.Content.Body);
        Assert.Equal(sessionTitleBefore, fixture.Store.GetSession(derived.SessionId)!.Title);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.DeriveDraft(source.Id, "not-a-platform"));
    }

    [Fact]
    public void Creation_service_reports_dropped_image_count_and_rejects_same_platform()
    {
        using var fixture = new TestStore();
        var ids = Enumerable.Range(0, 6).Select(i =>
        {
            var file = Path.Combine(Path.GetTempPath(), $"moko-derive-svc-{Guid.NewGuid()}.png");
            File.WriteAllBytes(file, [1]);
            return fixture.Store.RegisterAsset(file, $"i{i}.png", "image/png", 1).Id;
        }).ToArray();
        var source = fixture.Creations.Create(fixture.Store.CreateSession("多图").Id, new DraftContent("标题", "正文", [], ids));

        var result = fixture.Creations.Derive(source.Id, PlatformIds.Twitter);

        Assert.Equal(2, result.DroppedImageCount);
        Assert.Equal(4, result.Draft.Content.AssetIds.Count);
        Assert.Throws<InvalidOperationException>(() => fixture.Creations.Derive(source.Id, PlatformIds.Xiaohongshu));
    }
}

public sealed class TwitterDerivationWorkspaceTests
{
    private static (TestStore Fixture, CreativeWorkspaceViewModel Workspace) CreateWorkspace()
    {
        var fixture = new TestStore();
        var publish = new PublishService(fixture.Store, new NoopTaskRunner());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        return (fixture, workspace);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Derive_to_twitter_command_switches_to_new_draft_and_warns_about_dropped_images()
    {
        var (fixture, workspace) = CreateWorkspace();
        using (fixture)
        using (workspace)
        {
            var ids = Enumerable.Range(0, 6).Select(i =>
            {
                var file = Path.Combine(Path.GetTempPath(), $"moko-ws-derive-{Guid.NewGuid()}.png");
                File.WriteAllBytes(file, [1, 2, 3]);
                return fixture.Store.RegisterAsset(file, $"p{i}.png", "image/png", 3).Id;
            }).ToArray();
            var source = fixture.Creations.Create(fixture.Store.CreateSession("源笔记").Id, new DraftContent("源标题", "源正文", ["话题"], ids));
            await workspace.OpenDraftFromHistoryAsync(source.Id);
            Assert.True(workspace.ShowDeriveToTwitter);
            Assert.False(workspace.ShowDeriveToXiaohongshu);
            Assert.True(workspace.CanDerive);

            await workspace.DeriveToTwitterCommand.ExecuteAsync(null);

            Assert.True(workspace.IsTwitterDraft);
            Assert.Equal(source.SessionId, workspace.CurrentSessionId);
            Assert.Equal(source.CreationId, workspace.CurrentCreationId);
            Assert.True(workspace.ShowDeriveToXiaohongshu);
            Assert.False(workspace.ShowDeriveToTwitter);
            Assert.Equal(4, workspace.Assets.Count);
            Assert.Equal(6, fixture.Store.GetDraft(source.Id)!.Content.AssetIds.Count); // 原草稿未变
            Assert.True(workspace.IsStatusWarning);
            Assert.Contains("2", workspace.StatusMessage, StringComparison.Ordinal);
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Derive_to_xiaohongshu_from_readonly_twitter_draft_creates_editable_new_draft()
    {
        var (fixture, workspace) = CreateWorkspace();
        using (fixture)
        using (workspace)
        {
            var source = fixture.Store.CreateDraft(fixture.Store.CreateSession("推").Id, new DraftContent("", "已经发过的推文内容", ["热点"], []), PlatformIds.Twitter);
            fixture.Store.SetDraftStatus(source.Id, DraftStatus.Submitted);
            await workspace.OpenDraftFromHistoryAsync(source.Id);
            Assert.True(workspace.ReadOnly);
            Assert.True(workspace.CanDerive);

            await workspace.DeriveToXiaohongshuCommand.ExecuteAsync(null);

            Assert.False(workspace.IsTwitterDraft);
            Assert.False(workspace.ReadOnly);
            Assert.Equal("已经发过的推文内容", workspace.EditorBody);
            Assert.False(string.IsNullOrWhiteSpace(workspace.EditorTitle));
            Assert.Contains("临时标题", workspace.StatusMessage, StringComparison.Ordinal);
            Assert.Equal(PlatformIds.Twitter, fixture.Store.GetDraft(source.Id)!.PlatformId);
        }
    }

    private sealed class NoopTaskRunner : IPublishTaskRunner
    {
        public Task<Publishing.PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, Publishing.PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }
}

public sealed class TwitterPlatformBadgeAndLimitTests
{
    [Fact]
    public void Session_summaries_carry_platform_for_sidebar_badges()
    {
        using var fixture = new TestStore();
        var xhs = fixture.Store.CreateDraft(fixture.Store.CreateSession("小红书").Id, new DraftContent("标题", "正文", [], []), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateDraft(fixture.Store.CreateSession("推文").Id, new DraftContent("", "推文正文", [], []), PlatformIds.Twitter);
        var chat = fixture.Store.CreateSession("纯聊天");

        var summaries = fixture.Store.ListSessions().ToDictionary(s => s.Id);
        Assert.Equal(PlatformIds.Xiaohongshu, summaries[xhs.SessionId].PlatformId);
        Assert.Equal(PlatformIds.Twitter, summaries[tw.SessionId].PlatformId);
        Assert.Null(summaries[chat.Id].PlatformId);

        var xhsItem = new SessionItemViewModel(summaries[xhs.SessionId], new AsyncRelayCommand(() => Task.CompletedTask), (_, _) => { }, _ => Task.CompletedTask, _ => Task.CompletedTask);
        var twItem = new SessionItemViewModel(summaries[tw.SessionId], new AsyncRelayCommand(() => Task.CompletedTask), (_, _) => { }, _ => Task.CompletedTask, _ => Task.CompletedTask);
        var chatItem = new SessionItemViewModel(summaries[chat.Id], new AsyncRelayCommand(() => Task.CompletedTask), (_, _) => { }, _ => Task.CompletedTask, _ => Task.CompletedTask);
        Assert.True(xhsItem.HasPlatformBadge);
        Assert.Equal("小红书", xhsItem.PlatformTag);
        Assert.True(twItem.HasPlatformBadge);
        Assert.Equal("Twitter", twItem.PlatformTag);
        Assert.False(chatItem.HasPlatformBadge);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Note_canvas_toolbar_shows_derive_action_and_over_limit_brush()
    {
        using var fixture = new TestStore();
        var source = fixture.Store.CreateDraft(fixture.Store.CreateSession("推").Id, new DraftContent("", "短文", [], []), PlatformIds.Twitter);
        var publish = new PublishService(fixture.Store, new InlineNoopRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, new FakeInteractions());
        var view = new Moko.Desktop.Views.NoteCanvasView { DataContext = workspace };
        var window = new Avalonia.Controls.Window { Content = view, Width = 960, Height = 640 };
        window.Show();
        await workspace.OpenDraftFromHistoryAsync(source.Id);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var deriveButtons = window.GetVisualDescendants().OfType<Avalonia.Controls.Button>()
            .Where(b => Equals(b.Content, "派生为小红书草稿") && b.IsEffectivelyVisible).ToList();
        Assert.Single(deriveButtons);

        var counter = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
            .First(t => t.Classes.Contains("char-count") && t.IsEffectivelyVisible);
        Assert.DoesNotContain("over-limit", counter.Classes);
        var normalBrush = counter.Foreground;

        workspace.EditorBody = new string('汉', 200);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        Assert.True(workspace.ContentLengthIsError);
        Assert.Contains("over-limit", counter.Classes);
        Assert.NotNull(counter.Foreground);
        Assert.NotEqual(normalBrush, counter.Foreground);

        window.Close();
    }

    [Fact]
    public async Task Creative_agent_system_prompt_includes_multimodal_derivation_guidance()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("多平台");
        var model = new FakeChatModel(new ChatModelEvent[] { new TextDelta("好的") });
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());

        await agent.SendAsync(new AgentRequest(session.Id, "帮我把这篇同步改成小红书版", [], []), _ => Task.CompletedTask, CancellationToken.None);

        Assert.NotEmpty(model.Requests);
        Assert.Contains("派生为 Twitter 草稿", model.Requests[0].SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("派生为小红书草稿", model.Requests[0].SystemPrompt, StringComparison.Ordinal);
    }

    private sealed class InlineNoopRunner : IPublishTaskRunner
    {
        public Task<Publishing.PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, Publishing.PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }
}
