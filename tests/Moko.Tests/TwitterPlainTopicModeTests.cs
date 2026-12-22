using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterPlainTopicModeTests
{
    [Fact]
    public async Task Default_mode_pastes_body_with_hashtags_together_without_popup_and_posts()
    {
        var sim = new SimpleBrowser();
        var draft = new PublishDraft("t", "twitter", 1, 1, null, "第一段\n\n第二段", [], ["mac", "macos", "airmirror"],
            new JsonObject { ["editor_url"] = "https://x.com/home" });

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), sim, draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Single(sim.Actions, a => a.Kind == ActionType.PasteText);
        Assert.DoesNotContain(sim.Actions, a => a.Kind == ActionType.InsertText); // 不做逐字符弹窗输入
        Assert.Single(sim.Actions, a => a.Committing);
        Assert.Contains("#mac #macos #airmirror", sim.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Default_mode_reuses_already_filled_text_on_page_and_clicks_post()
    {
        var recorded = System.Text.Json.JsonSerializer.Deserialize<Observation>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "recorded-bodyverify.json")), MokoJson.Options)!;
        var sim = new SimpleBrowser { PrefilledValue = recorded.Elements.First(e => e.Key == "twitter.body").Value ?? "" };
        var count = recorded.Elements.Count(e => e.Key == "twitter.preview");
        var draft = new PublishDraft("t", "twitter", 1, 1, null, "花了半年时间，我一个人做完了这款 Mac App。\n\n做 AirMirror 的念头很朴素：每次想把 iPhone 画面投到 Mac 上，都要被各种弹窗、水印和断连折磨一遍。既然没人做好，那就自己做一个。\n\n但真上手才发现，独立开发没有想象中浪漫👇",
            [], ["mac", "macos", "airmirror"], new JsonObject { ["editor_url"] = "https://x.com/home" });
        var paths = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var p = Path.Combine(Path.GetTempPath(), $"moko-plain-{Guid.NewGuid()}.png");
            File.WriteAllBytes(p, [1, 2, 3]);
            paths.Add(p);
        }
        draft = draft with { AssetIds = paths };
        try
        {
            var result = await new SerialRunner().RunAsync(new TwitterAdapter(), sim, draft, CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.DoesNotContain(sim.Actions, a => a.Kind == ActionType.PasteText); // 已有完整文本不重写
            Assert.Single(sim.Actions, a => a.Committing);
        }
        finally { foreach (var p in paths) File.Delete(p); }
    }

    [Fact]
    public async Task Runner_recovers_when_pinned_tab_is_closed_before_any_mutating_action()
    {
        var executor = new ClosedTabExecutor();
        var draft = new PublishDraft("t", "twitter", 1, 1, null, "正文", [], [], new JsonObject { ["editor_url"] = "https://x.com/home" });
        var runner = new SerialRunner(new RunLimits(100, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)));
        // 预置一个带 tab_id=999（已关闭标签）的 initial 状态无法直接从 SerialRunner 注入，通过 executor 第一次观察抛 No tab with id 模拟
        var result = await runner.RunAsync(new TabPinAdapter(), executor, draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.True(executor.SawTabReset);
    }

    private sealed class TabPinAdapter : IPlatformAdapter
    {
        public PlatformDescriptor Descriptor { get; } = new("probe", "probe", "1", 1, []);
        public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft) => [];
        public AdapterState InitialState(PublishDraft draft) => new("start", new JsonObject { ["tab_id"] = 999 });
        public ObservationQuery ObservationQuery(AdapterState state) => new() { TabId = ulong.TryParse(state.Data["tab_id"]?.ToJsonString(), out var id) ? id : null };
        public AdapterDecision Next(AdapterState state, Observation observation) =>
            AdapterDecision.Succeeded(state, "ok");
    }

    private sealed class ClosedTabExecutor : IEffectExecutor
    {
        public bool SawTabReset { get; private set; }
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (query.TabId == 999) throw new ExecutorException("Error: No tab with id: 999.");
            SawTabReset = query.TabId is null;
            return Task.FromResult(new Observation { Url = "https://x.com/home", TabId = 42 });
        }
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SimpleBrowser : IEffectExecutor
    {
        public string? PrefilledValue { get; init; }
        private string _body = "";
        private bool _posted;
        private int _previews;
        public List<BrowserAction> Actions { get; } = [];
        public string Body => _body;

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var bodyText = PrefilledValue is not null && !_modified ? PrefilledValue : _body;
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "twitter.body", Role = "textbox", Value = bodyText, Bounds = new Rect(100, 100, 500, 160), Visible = true, Enabled = true },
                new() { Key = "twitter.file", Role = "file", Visible = false, Enabled = true, Bounds = new Rect(0, 0, 0, 0), Attributes = new Dictionary<string, string> { ["accept"] = "image/png" } },
                new() { Key = "twitter.upload_surface", Role = "button", Text = "图", Visible = true, Enabled = true, Bounds = new Rect(100, 300, 50, 30), Attributes = new Dictionary<string, string> { ["aria-label"] = "Add photos or video" } },
                new() { Key = "twitter.post", Role = "button", Text = "Post", Visible = true, Enabled = bodyText.Length > 0, Safe = bodyText.Length > 0, Bounds = new Rect(400, 400, 90, 36) },
                new() { Key = "twitter.profile_link", Role = "link", Visible = true, Enabled = true, Bounds = new Rect(10, 400, 120, 40), Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
            };
            for (var i = 0; i < _previews; i++)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.preview", Visible = true, Enabled = true, Bounds = new Rect(100 + i * 110, 280, 100, 80) });
            }
            if (_posted) elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Visible = true, Enabled = true, Bounds = new Rect(200, 10, 250, 40) });
            return Task.FromResult(new Observation { Url = "https://x.com/home", TabId = 5, Elements = elements, Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2) });
        }
        private bool _modified;
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.PasteText) { _body = action.Text ?? ""; _modified = true; }
            if (action.Kind == ActionType.InsertText) { _body += action.Text ?? ""; _modified = true; }
            if (action.Kind == ActionType.UploadFiles) _previews += action.Paths!.Count;
            if (action.Committing) _posted = true;
            return Task.CompletedTask;
        }
    }
}
