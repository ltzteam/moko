using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuVisibilityAndDeclarationTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [Fact]
    public void Validate_enforces_visibility_enum_and_declaration_rules()
    {
        var adapter = new XiaohongshuAdapter();
        Assert.Contains(adapter.Validate(WithOptions(new PlatformDraftOptions(Visibility: "everyone"))), issue => issue.Code == "visibility_invalid");
        Assert.Contains(adapter.Validate(WithOptions(new PlatformDraftOptions(Visibility: "custom_friends"))), issue => issue.Code == "visibility_invalid");
        Assert.Contains(adapter.Validate(WithOptions(new PlatformDraftOptions(OriginalDeclaration: true, RepostSource: "来源作者"))), issue => issue.Code == "declaration_conflict");
        Assert.DoesNotContain(adapter.Validate(WithOptions(new PlatformDraftOptions(Visibility: "private", OriginalDeclaration: true))), issue => issue.Field is "visibility" or "declarations");
    }

    [Fact]
    public void Options_visibility_declarations_roundtrip_sqlite()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("声明存储");
        var created = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [], new PlatformDraftOptions
        {
            Visibility = "private",
            OriginalDeclaration = false,
            AiContentDeclaration = true,
            RepostSource = "来源作者",
        }), PlatformIds.Xiaohongshu);
        var loaded = fixture.Reopen().GetDraft(created.Id)!;
        Assert.Equal("private", loaded.Content.Options?.Visibility);
        Assert.True(loaded.Content.Options?.AiContentDeclaration);
        Assert.Equal("来源作者", loaded.Content.Options?.RepostSource);
    }

    [Fact]
    public async Task Runner_configures_visibility_declarations_and_repost_source_before_single_commit()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new VisibilityDeclarationSimulator();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var draft = MakeDraft(path, new PlatformDraftOptions(Visibility: "friends", OriginalDeclaration: true, AiContentDeclaration: true));
            var result = await new SerialRunner().RunAsync(adapter, sim, draft, CancellationToken.None);

            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Equal("friends", sim.Visibility);
            Assert.True(sim.Original);
            Assert.True(sim.Ai);
            Assert.Equal(1, sim.CommitCount);

            var sim2 = new VisibilityDeclarationSimulator();
            var draft2 = MakeDraft(path, new PlatformDraftOptions(Visibility: "private", RepostSource: "某公众号作者"));
            var result2 = await new SerialRunner().RunAsync(adapter, sim2, draft2, CancellationToken.None);
            Assert.True(result2.Status == PublishTaskStatus.Succeeded, $"{result2.Status}: {result2.Message}");
            Assert.Equal("private", sim2.Visibility);
            Assert.False(sim2.Original);
            Assert.False(sim2.Ai);
            Assert.Equal("某公众号作者", sim2.Repost);
            Assert.Equal(1, sim2.CommitCount);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Visibility_that_never_applies_never_commits()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new VisibilityDeclarationSimulator(visibilityApplies: false);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var draft = MakeDraft(path, new PlatformDraftOptions(Visibility: "private"));
            var result = await new SerialRunner().RunAsync(adapter, sim, draft, CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
            Assert.DoesNotContain(sim.Actions, action => action.Committing);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Creative_tools_set_and_clear_visibility_and_declarations()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("工具可见范围");
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(path, Convert.FromBase64String(OnePixelPngBase64));
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid> { asset.Id }, PlatformCatalog.CreateRegistry());

        var createdJson = await tools.ExecuteAsync(new ModelToolCall("1", "create_draft", new JsonObject
        {
            ["platform"] = "xiaohongshu",
            ["title"] = "标题",
            ["body"] = "正文",
            ["asset_ids"] = new JsonArray(asset.Id.ToString()),
            ["visibility"] = "private",
            ["original_declaration"] = true,
        }), CancellationToken.None);
        var id = Guid.Parse(JsonDocument.Parse(createdJson).RootElement.GetProperty("draft_id").GetString()!);
        Assert.Equal("private", fixture.Store.GetDraft(id)!.Content.Options?.Visibility);
        Assert.True(fixture.Store.GetDraft(id)!.Content.Options?.OriginalDeclaration);

        // 同时传互斥声明，Validate 在工具返回的 validation_issues 中提示
        var d = fixture.Store.GetDraft(id)!;
        await tools.ExecuteAsync(new ModelToolCall("2", "update_draft", new JsonObject
        {
            ["draft_id"] = id.ToString(),
            ["expected_revision"] = d.Revision,
            ["title"] = "标题",
            ["body"] = "正文",
            ["topics"] = new JsonArray(),
            ["asset_ids"] = new JsonArray(asset.Id.ToString()),
            ["repost_source"] = "某作者",
        }), CancellationToken.None);
        var conflicted = await tools.ExecuteAsync(new ModelToolCall("3", "update_draft", new JsonObject
        {
            ["draft_id"] = id.ToString(),
            ["expected_revision"] = fixture.Store.GetDraft(id)!.Revision,
            ["title"] = "标题",
            ["body"] = "正文",
            ["topics"] = new JsonArray(),
            ["asset_ids"] = new JsonArray(asset.Id.ToString()),
            ["original_declaration"] = true,
            ["repost_source"] = "某作者",
        }), CancellationToken.None);
        Assert.Contains(JsonDocument.Parse(conflicted).RootElement.GetProperty("validation_issues").EnumerateArray(), item => (item.GetString() ?? "").Contains("转载", StringComparison.Ordinal));
        File.Delete(path);
    }

    [AvaloniaFact]
    public async Task Workspace_visibility_and_declaration_fields_save_and_validate()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("画布声明");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [], new PlatformDraftOptions { Visibility = "public" }), PlatformIds.Xiaohongshu);
        var publish = new PublishService(fixture.Store, new NullTaskRunner());
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, interactions);
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullObsTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullEffectExec(), interactions));
        var window = new MainWindow { DataContext = main, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            await workspace.OpenDraftFromHistoryAsync(draft.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.True(workspace.ShowVisibilityField);
            Assert.True(workspace.ShowDeclarationFields);
            Assert.Equal("public", workspace.SelectedVisibility.Value);

            workspace.SelectedVisibility = workspace.VisibilityChoices.First(c => c.Value == "private");
            workspace.EditorOriginalDeclaration = true;
            workspace.EditorRepostSource = "转载作者";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(workspace.LiveValidationIssues, issue => issue.Contains("转载") || issue.Contains("声明"));

            workspace.EditorRepostSource = "";
            workspace.EditorAiContentDeclaration = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(await workspace.FlushPendingSaveAsync());
            var saved = fixture.Store.GetDraft(draft.Id)!.Content.Options!;
            Assert.Equal("private", saved.Visibility);
            Assert.True(saved.OriginalDeclaration);
            Assert.True(saved.AiContentDeclaration);
            Assert.Null(saved.RepostSource);
        }
        finally
        {
            window.Close();
            workspace.Dispose();
        }
    }

    [Fact]
    public void Sensing_declares_visibility_and_declaration_features_and_mock_has_controls()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        Assert.Contains(profile.Features, f => f.Id == "compose.visibility");
        Assert.Contains(profile.Features, f => f.Id == "compose.declaration");
        var keys = ((IPlatformSelectorSource)adapter).Selectors.Select(s => s.Key).ToHashSet();
        foreach (var key in new[] { "xhs.visibility_option", "xhs.visibility_trigger", "xhs.original_switch", "xhs.ai_declaration_option", "xhs.repost_input" })
            Assert.Contains(key, keys);
    }

    private static PublishDraft WithOptions(PlatformDraftOptions options) => new(
        "d1", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/a.png"], [],
        new JsonObject { ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options) });

    private static PublishDraft MakeDraft(string imagePath, PlatformDraftOptions options) => new(
        "d1", "xiaohongshu", 1, 1, "测试标题", "测试正文", [imagePath], [],
        new JsonObject
        {
            ["account_id"] = "user-1",
            ["red_id"] = "red-1",
            ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options),
        });

    private sealed class VisibilityDeclarationSimulator(bool visibilityApplies = true) : IEffectExecutor
    {
        public string Visibility { get; private set; } = "public";
        public bool Original { get; private set; }
        public bool Ai { get; private set; }
        public string Repost { get; private set; } = "";
        public int CommitCount { get; private set; }
        public List<BrowserAction> Actions { get; } = [];

        private bool _uploaded;
        private string _title = "";
        private string _body = "";
        private bool _committed;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var success = Editor() with { Url = "https://creator.xiaohongshu.com/publish/success" };
                success.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(success);
            }
            var page = Editor();
            page.Elements.Single(e => e.Key == "xhs.title").Value = _title;
            page.Elements.Single(e => e.Key == "xhs.body").Value = _body;
            if (_uploaded) page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "blob:one", Attributes = { ["src"] = "blob:one" }, Visible = true, Enabled = true, Safe = true });

            AddVis(page, "public", "公开 · 所有人可见", Visibility == "public");
            AddVis(page, "private", "仅自己可见", Visibility == "private");
            AddVis(page, "friends", "好友可见", Visibility == "friends");
            page.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.visibility_trigger",
                Text = Visibility == "private" ? "仅自己可见" : Visibility == "friends" ? "好友可见" : "公开",
                Visible = true,
                Enabled = true,
                Safe = true,
            });
            page.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.original_switch",
                Role = "switch",
                Visible = true,
                Enabled = true,
                Safe = true,
                Attributes = { ["class"] = Original ? "d-switch checked" : "d-switch", ["aria-checked"] = Original ? "true" : "false" },
            });
            page.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.ai_declaration_option",
                Role = "checkbox",
                Text = "AI 生成内容声明",
                Visible = true,
                Enabled = true,
                Safe = true,
                Attributes = { ["class"] = Ai ? "ai-declaration-option checked" : "ai-declaration-option", ["aria-checked"] = Ai ? "true" : "false" },
            });
            page.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.repost_input",
                Value = Repost,
                Text = Repost,
                Visible = true,
                Enabled = true,
                Safe = true,
            });
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.UploadFiles) _uploaded = true;
            if (action.Kind == ActionType.PasteText)
            {
                if (action.Target == "xhs.title") _title = action.Text ?? "";
                if (action.Target == "xhs.body") _body = action.Text ?? "";
                if (action.Target == "xhs.repost_input") Repost = action.Text ?? "";
            }
            if (action.Kind == ActionType.Click && action.Target is { } target)
            {
                var el = ResolveTarget(observation, target);
                if (el is not null)
                {
                    if (el.Key == "xhs.visibility_option" && visibilityApplies)
                    {
                        var t = el.Text ?? "";
                        Visibility = t.Contains("仅自己") ? "private" : t.Contains("好友") ? "friends" : "public";
                    }
                    else if (el.Key == "xhs.original_switch") Original = !Original;
                    else if (el.Key == "xhs.ai_declaration_option") Ai = !Ai;
                }
            }
            if (action.Committing)
            {
                CommitCount++;
                _committed = true;
            }
            return Task.CompletedTask;
        }

        private static ElementSnapshot? ResolveTarget(Observation obs, string target)
        {
            var parts = target.Split('#');
            if (parts.Length == 2 && int.TryParse(parts[1], out var idx)) return obs.Elements.ElementAtOrDefault(idx);
            return obs.Elements.FirstOrDefault(e => e.Key == target);
        }

        private static void AddVis(Observation page, string code, string label, bool selected)
        {
            page.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.visibility_option",
                Text = label,
                Visible = true,
                Enabled = true,
                Safe = true,
                Attributes = new Dictionary<string, string>
                {
                    ["data-visibility"] = code,
                    ["class"] = selected ? "visibility-option selected" : "visibility-option",
                    ["aria-checked"] = selected ? "true" : "false",
                },
            });
        }

        private static Observation Editor() => JsonSerializer.Deserialize<Observation>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;
    }

    private sealed class NullTaskRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }

    private sealed class NullObsTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullEffectExec : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
