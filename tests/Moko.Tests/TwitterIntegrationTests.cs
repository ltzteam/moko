using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterIntegrationTests
{
    [Fact]
    public void Store_persists_twitter_platform_across_reopen_copy_and_untitled_session_titles()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("原会话");
        var content = new DraftContent("", "这条推文没有标题但正文足够清晰。", ["Moko"], []);
        var draft = fixture.Store.CreateDraft(session.Id, content, PlatformIds.Twitter);

        Assert.Equal(PlatformIds.Twitter, draft.PlatformId);
        Assert.Equal("这条推文没有标题但正文足够清晰。", fixture.Store.GetSession(session.Id)!.Title);
        Assert.Equal(PlatformIds.Twitter, fixture.Reopen().GetDraft(draft.Id)!.PlatformId);

        var copied = fixture.Store.CopyDraft(draft.Id);
        Assert.Equal(PlatformIds.Twitter, copied.PlatformId);
        Assert.Equal(draft.Content.Body, copied.Content.Body);
        Assert.Equal("", copied.Content.Title);
        Assert.EndsWith("（副本）", fixture.Store.GetSession(copied.SessionId)!.Title, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.CreateDraft(fixture.Store.CreateSession("非法").Id, content, "unknown-platform"));
    }

    [Fact]
    public async Task Creative_tools_create_and_read_twitter_drafts()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("推文会话");
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>());

        var result = await tools.ExecuteAsync(new ModelToolCall("1", "create_draft", new JsonObject
        {
            ["platform"] = "twitter",
            ["title"] = "",
            ["body"] = "用 AI 构建产品的一手记录",
            ["topics"] = new JsonArray("AI", "独立开发"),
            ["asset_ids"] = new JsonArray(),
        }), CancellationToken.None);

        Assert.Contains("\"ok\":true", result, StringComparison.Ordinal);
        Assert.Contains("\"platform_id\":\"twitter\"", result, StringComparison.Ordinal);
        var draft = fixture.Store.GetDraftBySession(session.Id)!;
        Assert.Equal(PlatformIds.Twitter, draft.PlatformId);

        var current = await tools.ExecuteAsync(new ModelToolCall("2", "get_current_draft", new JsonObject()), CancellationToken.None);
        Assert.Contains("\"platform_id\":\"twitter\"", current, StringComparison.Ordinal);

        // 默认平台仍是小红书，保证旧行为兼容。
        using var other = new TestStore();
        var defaultDraft = other.Creations.Create(other.Store.CreateSession("默认").Id, TestData.Content());
        Assert.Equal(PlatformIds.Xiaohongshu, defaultDraft.PlatformId);
    }

    [Fact]
    public async Task Preflight_opens_platform_specific_url_and_returns_account_target()
    {
        using var fixture = new TestStore();
        var twitterDraft = fixture.Creations.Create(fixture.Store.CreateSession("推").Id, new DraftContent("", "正文", [], []), PlatformIds.Twitter);
        var profile = new ElementSnapshot { Key = "twitter.profile_link", Bounds = new Rect(0, 0, 100, 30), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/creator_x" } };
        var transport = new StaticTransport(observation =>
        {
            return observation with { Elements = [profile.DeepCopy()] };
        });
        var input = new RecordingInput();
        var preflight = new BrowserPublishTargetPreflight(transport, input);

        var target = await preflight.CheckAsync(twitterDraft, CancellationToken.None);

        Assert.Equal(["https://x.com/home"], input.OpenedUrls);
        Assert.Equal("creator_x", target.AccountId);
        Assert.Equal("@creator_x", target.DisplayName);
        Assert.Equal("default-chrome:twitter:creator_x", target.Fingerprint);
        Assert.True(target.IsConfirmed);
    }

    [Fact]
    public async Task Publish_task_runner_dispatches_twitter_tasks_to_twitter_adapter()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("推");
        var draft = fixture.Creations.Create(session.Id, new DraftContent("", "准备发推", ["热点"], []), PlatformIds.Twitter);
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(confirmation.Id, new PublishTarget("default-chrome:twitter:creator_x", "@creator_x", "creator_x"));
        confirmation = fixture.Store.GetPublishConfirmation(confirmation.Id)!;
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);

        var capturing = new CapturingTwitterAdapter();
        var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(), new NoopExecutor(), new Dictionary<string, IPlatformAdapter>
        {
            [PlatformIds.Twitter] = capturing,
        });
        await runner.ExecuteAsync(task, CancellationToken.None);

        Assert.NotNull(capturing.Draft);
        Assert.Equal(PlatformIds.Twitter, capturing.Draft!.PlatformId);
        Assert.Equal("creator_x", capturing.Draft.Config["account_id"]!.GetValue<string>());
        Assert.Equal("准备发推", capturing.Draft.Body);
    }

    [AvaloniaFact]
    public void Publish_node_and_history_labels_use_twitter_rules()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("推");
        var draft = fixture.Creations.Create(session.Id, new DraftContent("", "适合推文的短文案", [], []), PlatformIds.Twitter);
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(confirmation.Id, new PublishTarget("default-chrome:twitter:abc", "@abc", "abc"));
        var publish = new PublishService(fixture.Store, new InlineTaskRunner());
        var bound = fixture.Store.GetPublishConfirmation(confirmation.Id)!;
        var node = new PublishNodeViewModel(publish, fixture.Store, draft, bound);

        Assert.Equal("发布到 Twitter？", node.DialogTitle);
        Assert.False(node.HasIssues);
        Assert.True(node.TargetConfirmed);
        Assert.True(node.CanConfirm);
        Assert.Equal("适合推文的短文案", node.BodyPreview);

        // 超长正文在确认卡阶段直接拦截。
        var longSession = fixture.Store.CreateSession("长推");
        var longDraft = fixture.Creations.Create(longSession.Id, new DraftContent("", new string('汉', 141), [], []), PlatformIds.Twitter);
        var longConfirmation = fixture.Store.PreparePublish(longDraft.Id, longDraft.Revision);
        var longNode = new PublishNodeViewModel(publish, fixture.Store, longDraft, longConfirmation);
        Assert.True(longNode.HasIssues);
        Assert.False(longNode.CanConfirm);

        var task = new PublishTask(Guid.NewGuid(), draft.Id, confirmation.Id, PlatformIds.Twitter, PublishRunStatus.Submitted, "{}", null, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var overview = new PublishTaskOverview(task, session.Id, bound);
        var item = new PublishTaskItem(overview, null);
        Assert.Equal("Twitter", item.Platform);
        Assert.Equal("适合推文的短文案", item.Title);
    }

    [AvaloniaFact]
    public async Task Workspace_supports_twitter_blank_draft_and_preview_modes()
    {
        using var fixture = new TestStore();
        var publish = new PublishService(fixture.Store, new InlineTaskRunner());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);

        await workspace.CreateTwitterBlankCommand.ExecuteAsync(null);

        Assert.True(workspace.HasDraft);
        Assert.True(workspace.IsTwitterDraft);
        Assert.False(workspace.ShowTitleField);
        Assert.Equal("Twitter 草稿", workspace.DraftStatusText);
        Assert.Equal(PlatformIds.Twitter, fixture.Store.GetDraftBySession(workspace.CurrentSessionId!.Value)!.PlatformId);

        workspace.EditorBody = "你好 Twitter";
        workspace.EditorTopics = "日常，开发";
        Assert.Equal("#日常 #开发", workspace.PreviewTopicsText);
        workspace.ShowPreviewModeCommand.Execute(null);
        Assert.True(workspace.ShowTwitterPreview);
        Assert.False(workspace.ShowXhsFullPreview);
        Assert.False(workspace.ShowCoverToggle);
    }

    [AvaloniaFact]
    public async Task Diagnostics_switching_to_twitter_flow_uses_twitter_mock_and_scenarios()
    {
        var interactions = new FakeInteractions();
        var executor = new RecordingExecutor();
        var vm = new DiagnosticsViewModel(new SerialRunner(new RunLimits(5, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))), executor, interactions);

        Assert.False(vm.SelectedFlow.ShowTitle is false);
        var twitterFlow = vm.Flows.Single(f => f.PlatformId == PlatformIds.Twitter);
        vm.SelectedFlow = twitterFlow;
        Assert.Equal(11, vm.Scenarios.Count);
        Assert.False(vm.SelectedFlow.ShowTitle);
        Assert.Equal("normal", vm.MockScenario);

        await vm.OpenMockCommand.ExecuteAsync(null);
        Assert.Equal("http://localhost:8765/fixtures/twitter/?scenario=normal", executor.LastEntryUrl);

        await vm.RunSelectedCommand.ExecuteAsync(null);
        Assert.False(string.IsNullOrEmpty(executor.LastQuerySelectorKeys));
        Assert.Contains("twitter.body", executor.LastQuerySelectorKeys);
    }

    private sealed class CapturingTwitterAdapter : IPlatformAdapter
    {
        public PublishDraft? Draft { get; private set; }
        public PlatformDescriptor Descriptor { get; } = new("twitter", "Twitter", "test", 1, []);
        public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft) => [];
        public AdapterState InitialState(PublishDraft draft) { Draft = draft; return AdapterState.Create("start"); }
        public AdapterDecision Next(AdapterState state, Observation observation) => AdapterDecision.NeedsHuman(state, "stop");
    }

    private sealed class StaticTransport(Func<Observation, Observation> mutate) : IObservationTransport
    {
        public bool IsConnected => true;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(mutate(new Observation { Url = "https://x.com/home" }));
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class RecordingInput : IInputController
    {
        public List<string> OpenedUrls { get; } = [];
        public void ActivateChrome() { }
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) => OpenedUrls.Add(url);
        public void MoveTo(ScreenPoint point) { }
        public void Click(ScreenPoint point) { }
        public void ClickCurrent() { }
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() { }
        public void PasteText(string text) { }
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }

    private sealed class InlineTaskRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "已提交", [], []));
    }

    private sealed class NoopExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => Task.FromResult(new Observation());
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingExecutor : IEffectExecutor
    {
        public string? LastEntryUrl { get; private set; }
        public string LastQuerySelectorKeys { get; private set; } = "";
        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken)
        {
            LastEntryUrl = entryUrl;
            return Task.CompletedTask;
        }
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            LastQuerySelectorKeys = string.Join(",", query.Selectors.Select(s => s.Key));
            throw new ExecutorException("模拟观察中断");
        }
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
