using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuLocationTests
{
    [Fact]
    public void Validate_location_rules_and_storage_roundtrip()
    {
        var adapter = new XiaohongshuAdapter();
        Assert.True(adapter.Capability.SupportsLocation);
        Assert.Contains(adapter.Validate(WithLocation("超长的地点名称".PadRight(60, '名'))), i => i.Code == "location_invalid");
        Assert.Contains(adapter.Validate(WithLocation("第一行\n第二行")), i => i.Code == "location_invalid");
        Assert.DoesNotContain(adapter.Validate(WithLocation("西湖风景区")), i => i.Field == "location");

        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("地点存储");
        var d = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [], new PlatformDraftOptions { Location = "西湖风景区" }), PlatformIds.Xiaohongshu);
        Assert.Equal("西湖风景区", fixture.Reopen().GetDraft(d.Id)!.Content.Options?.Location);
    }

    [Fact]
    public async Task Runner_picks_unique_exact_poi_and_ignores_fuzzy_candidates()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new LocationSimulator(candidates: input => input == "西湖风景区"
            ? ["西湖风景区周边停车场\n杭州市西湖区", "西湖风景区\n浙江省杭州市西湖区"]
            : []);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var result = await new SerialRunner().RunAsync(adapter, sim, Draft(path, "西湖风景区"), CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Equal("西湖风景区", sim.AttachedChip);
            Assert.True(sim.AttachedChipClicks >= 1);
            Assert.Equal(1, sim.Commits);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Duplicate_exact_poi_candidates_never_click_and_require_human()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new LocationSimulator(candidates: _ => ["西湖风景区\n地址 A", "西湖风景区\n地址 B"]);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var result = await new SerialRunner().RunAsync(adapter, sim, Draft(path, "西湖风景区"), CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
            Assert.Equal(0, sim.CandidateClicks);
            Assert.Equal(0, sim.Commits);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task No_poi_match_clears_search_input_safely_without_touching_body()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new LocationSimulator(candidates: _ => []);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var result = await new SerialRunner().RunAsync(adapter, sim, Draft(path, "不存在的遥远地点XYZ"), CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.NeedsHuman, $"{result.Status}: {result.Message}");
            Assert.Equal("", sim.SearchValue);
            Assert.True(sim.BodyValue == "测试正文", "清理地点搜索框时绝不能污染正文");
            Assert.Equal(0, sim.Commits);
            Assert.Contains("地点", result.Message, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async System.Threading.Tasks.Task Sensing_selectors_and_ai_tool_location_param_are_wired()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        Assert.Contains(profile.Features, f => f.Id == "compose.location");
        var keys = ((IPlatformSelectorSource)adapter).Selectors.Select(s => s.Key).ToHashSet();
        foreach (var k in new[] { "xhs.location_add_trigger", "xhs.location_search_input", "xhs.location_candidate", "xhs.location_chip" }) Assert.Contains(k, keys);

        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("工具地点");
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), Moko.Desktop.Services.PlatformCatalog.CreateRegistry());
        var created = await tools.ExecuteAsync(new ModelToolCall("1", "create_draft", new JsonObject { ["platform"] = "xiaohongshu", ["title"] = "地点标题", ["body"] = "正文", ["location"] = "西湖风景区" }), CancellationToken.None);
        var id = Guid.Parse(JsonDocument.Parse(created).RootElement.GetProperty("draft_id").GetString()!);
        Assert.Equal("西湖风景区", fixture.Store.GetDraft(id)!.Content.Options?.Location);
    }

    private static PublishDraft WithLocation(string loc) => new(
        "d", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/a.png"], [],
        new JsonObject { ["platform_options"] = JsonSerializer.SerializeToNode(new PlatformDraftOptions { Location = loc }, MokoJson.Options) });

    private static PublishDraft Draft(string img, string loc) => new(
        "d", "xiaohongshu", 1, 1, "测试标题", "测试正文", [img], [],
        new JsonObject
        {
            ["account_id"] = "user-1",
            ["red_id"] = "red-1",
            ["platform_options"] = JsonSerializer.SerializeToNode(new PlatformDraftOptions { Location = loc }, MokoJson.Options),
        });

    private sealed class LocationSimulator(Func<string, IReadOnlyList<string>> candidates) : IEffectExecutor
    {
        private bool _panelOpen;
        private bool _uploaded;
        private string _search = "";
        private bool _searchFocused;
        private string _title = "";
        private bool _committed;

        public string SearchValue => _search;
        public string BodyValue => _body;
        public string? AttachedChip { get; private set; }
        public int AttachedChipClicks { get; private set; }
        public int CandidateClicks { get; private set; }
        public int Commits { get; private set; }
        private string _body = "";

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var done = new Observation { Url = "https://creator.xiaohongshu.com/publish/success", Storage = Storage() };
                done.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(done);
            }
            var page = new Observation { Url = XiaohongshuAdapter.EditorUrl, TabId = 31, Storage = Storage() };
            page.Elements.Add(new ElementSnapshot { Key = "xhs.file", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "image/*" } });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.title", Role = "textbox", Value = _title, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.body", Role = "textbox", Value = _body, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = true, Safe = true });
            if (_uploaded) page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "blob:loc", Attributes = { ["src"] = "blob:loc" }, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.location_add_trigger", Role = "button", Text = "添加地点", Visible = true, Enabled = true, Safe = true });

            if (AttachedChip is not null)
                page.Elements.Add(new ElementSnapshot { Key = "xhs.location_chip", Text = AttachedChip, Visible = true, Enabled = true, Safe = true });

            if (_panelOpen)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.location_search_input", Value = _search, Text = _search, Visible = true, Enabled = true, Safe = true, Focused = _searchFocused, CaretAtEnd = _searchFocused });
                foreach (var c in candidates(_search))
                    page.Elements.Add(new ElementSnapshot { Key = "xhs.location_candidate", Text = c, Visible = true, Enabled = true, Safe = true });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.UploadFiles) _uploaded = true;
            if (action.Kind == ActionType.PasteText)
            {
                if (action.Target == "xhs.title") _title = action.Text ?? "";
                else if (action.Target == "xhs.body") _body = action.Text ?? "";
                else if (action.Target is { } locTarget && locTarget.StartsWith("xhs.location_search_input", StringComparison.Ordinal))
                {
                    _search = action.Text ?? "";
                    _searchFocused = true;
                }
            }
            if (action.Kind == ActionType.Click && action.Target is { } t)
            {
                var parts = t.Split('#');
                ElementSnapshot? el = parts.Length == 2 && int.TryParse(parts[1], out var idx) ? observation.Elements.ElementAtOrDefault(idx) : observation.Elements.FirstOrDefault(e => e.Key == t);
                if (el?.Key == "xhs.location_add_trigger") _panelOpen = true;
                else if (el?.Key == "xhs.location_candidate")
                {
                    CandidateClicks++;
                    AttachedChipClicks++;
                    AttachedChip = (el.Text ?? "").Split('\n')[0];
                    _panelOpen = false;
                    _search = "";
                }
            }
            if (action.Kind == ActionType.KeyPress)
            {
                if (action.Key == "Backspace" && _panelOpen)
                {
                    var rep = action.Repeat ?? 1;
                    _search = _search.Length <= rep ? "" : _search[..(_search.Length - (int)rep)];
                }
                if (action.Key == "Escape") _panelOpen = false;
            }
            if (action.Committing) { Commits++; _committed = true; }
            return Task.CompletedTask;
        }

        private static Dictionary<string, string> Storage() => new() { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" };
    }
}
