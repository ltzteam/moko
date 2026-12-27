using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublicNoteScrollDiagnosisTests
{
    private static readonly string[] Ids = Enumerable.Range(1, 10).Select(i => $"6b0fd40b000000003201d{i:D3}").ToArray();

    /// <summary>模拟真实 content.js 的 visible 公式（视口相交判定）与滚轮滚动对 Bounds.Y 的影响。</summary>
    private sealed class ViewportSim
    {
        public double ScrollY = 1800; // 模拟 search_public_notes 已经把列表向下滚了很远
        public ulong TabId = 100;
        public string Url = "https://www.xiaohongshu.com/search_result?keyword=%E5%92%96%E5%95%A1&type=51";
        public string? OpenNoteId;
        public HashSet<string> MountedCards { get; } = new(Ids);
        public bool FilterPanelOpen;

        public double CardBaseY(int index) => 144 + index * 360; // 单列便于精确模拟

        public Observation BuildObs(ulong? requestedTab = null)
        {
            var els = new List<ElementSnapshot>();
            for (var i = 0; i < Ids.Length; i++)
            {
                if (!MountedCards.Contains(Ids[i])) continue;
                var y = CardBaseY(i) - ScrollY;
                var cardVis = y + 320 > 0 && y < 810;
                var coverY = y; var coverH = 280.0;
                var coverVis = coverY + coverH > 0 && coverY < 810;
                var href = $"/search_result/{Ids[i]}?xsec_token=tok{i}";
                els.Add(El("xhs.pub_feed_card", 200, y, 240, 320, cardVis, cls: "note-item"));
                els.Add(El("xhs.pub_card_cover", 200, coverY, 240, coverH, coverVis, href: href));
                els.Add(El("xhs.pub_card_title", 210, y + 285, 220, 20, coverVis, $"标题{i}", href));
            }
            if (OpenNoteId is not null)
            {
                els.Add(El("xhs.pub_note_container", 500, 60, 800, 700, true));
                els.Add(El("xhs.pub_modal_close", 32, 32, 40, 40, true));
                els.Add(El("xhs.pub_note_title", 540, 90, 400, 30, true, $"详情-{OpenNoteId[^4..]}"));
                els.Add(El("xhs.pub_note_desc", 540, 140, 400, 200, true, "正文内容"));
            }
            return new Observation
            {
                Url = OpenNoteId is null ? Url : $"https://www.xiaohongshu.com/explore/{OpenNoteId}?xsec_token=session",
                TabId = TabId,
                Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
                Elements = els,
            };
        }

        private static ElementSnapshot El(string key, double x, double y, double w, double h, bool visible, string? text = null, string? href = null, string? cls = null)
        {
            var attrs = new Dictionary<string, string>();
            if (href is not null) attrs["href"] = href;
            if (cls is not null) attrs["class"] = cls;
            return new ElementSnapshot { Key = key, Text = text, Value = text, Visible = visible, Enabled = true, Safe = true, Bounds = new Rect(x, y, w, h), Attributes = attrs };
        }

        public FakeEffectExecutor CreateExecutor(Action<BrowserAction>? extraOnAction = null)
        {
            var exec = new FakeEffectExecutor();
            exec.OnExecuteAsync = (action, obs) =>
            {
                extraOnAction?.Invoke(action);
                if (action.Kind == ActionType.Scroll)
                {
                    ScrollY += action.DeltaY ?? 0; // 正 DeltaY = 向下滚 = 卡片上移
                    if (ScrollY < 0) ScrollY = 0;
                }
                else if (action.Kind == ActionType.Click)
                {
                    var el = obs.Elements[int.Parse(action.Target!.Split('#')[1])];
                    // 与 BrowserExecutor.TargetElement 一致：非视口可见元素不可点击
                    if (!el.Visible) throw new ExecutorException($"页面元素当前不可操作：{el.Key}", true);
                    if (el.Key is "xhs.pub_card_cover" or "xhs.pub_card_title")
                        OpenNoteId = PublicNoteParser.ExtractNoteId(el.Attributes.GetValueOrDefault("href"));
                    else if (el.Key == "xhs.pub_modal_close") OpenNoteId = null;
                    else if (el.Key == "xhs.pub_search_filter") FilterPanelOpen = !FilterPanelOpen;
                }
                else if (action.Kind == ActionType.KeyPress && action.Key == "Escape")
                {
                    if (OpenNoteId is not null) OpenNoteId = null;
                    else FilterPanelOpen = false;
                }
                return Task.CompletedTask;
            };
            exec.OnObserve = q => BuildObs(q.TabId);
            return exec;
        }
    }

    private static PlatformRegistry Registry() => PlatformCatalog.CreateRegistry();

    [Fact]
    public async Task OpenDetail_finds_first_card_above_viewport_by_scrolling_up()
    {
        var sim = new ViewportSim { ScrollY = 1800 }; // 第 1 张卡片在 y = 144-1800 = -1656（上方视口外）
        var exec = sim.CreateExecutor();
        var navigator = new PublicNoteModalNavigator(Registry(), exec, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask);

        var result = await navigator.OpenDetailByNoteIdAsync(sim.TabId, Ids[0], CancellationToken.None);

        Assert.True(result.Ok, $"{result.Code}: {result.Message}；滚动动作：{string.Join(",", exec.Actions.Where(a => a.Kind == ActionType.Scroll).Select(a => a.DeltaY))}");
        Assert.Equal(Ids[0], sim.OpenNoteId);
        Assert.Contains(exec.Actions, a => a.Kind == ActionType.Scroll && (a.DeltaY ?? 0) < 0); // 必须向上滚回去找
    }

    [Fact]
    public async Task Collect_does_not_scroll_through_all_ten_targets_when_cards_cannot_be_found()
    {
        var sim = new ViewportSim { ScrollY = 0 };
        sim.MountedCards.Clear(); // 列表里只有别的卡片，目标 7 张全不在 DOM
        foreach (var other in Ids.Take(3)) sim.MountedCards.Add(other);
        var exec = sim.CreateExecutor();
        var wantedMissing = Ids.Skip(3).ToArray();

        var result = await new PublicNoteCollectService(Registry(), exec, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask).CollectAsync(
            new PublicCollectRequest { TabId = sim.TabId, NoteIds = wantedMissing, MaxNotes = 10 }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Empty(result.Collected);
        Assert.True(result.FailedOrSkipped.Count <= 3, $"找不到卡片时应快速熔断而非逐个滚完 10 个目标，实际失败处理数 {result.FailedOrSkipped.Count}");
        Assert.True(exec.Actions.Count(a => a.Kind == ActionType.Scroll) <= 9, $"滚动次数过多：{exec.Actions.Count(a => a.Kind == ActionType.Scroll)}");
    }

    [Fact]
    public async Task Reused_search_page_with_default_general_does_not_touch_filter_panel()
    {
        var sim = new ViewportSim { ScrollY = 0, Url = "https://www.xiaohongshu.com/search_result?keyword=%E5%92%96%E5%95%A1&type=51" };
        var filterClicks = 0;
        var exec = sim.CreateExecutor(a =>
        {
            if (a.Kind == ActionType.Click) { /* counted via target below */ }
        });
        // BuildObs 默认不带搜索布局/type_active 和筛选按钮，这里包一层 OnObserve 补充
        var baseOnObserve = exec.OnObserve;
        exec.OnObserve = q =>
        {
            var obs = baseOnObserve(q);
            obs.Elements.Add(new ElementSnapshot { Key = "xhs.pub_search_layout", Safe = true, Visible = true, Enabled = true, Text = "", Value = "" });
            obs.Elements.Add(new ElementSnapshot { Key = "xhs.pub_search_type_active", Safe = true, Visible = true, Enabled = true, Text = "全部", Value = "全部" });
            obs.Elements.Add(new ElementSnapshot { Key = "xhs.pub_search_filter", Safe = true, Visible = true, Enabled = true, Text = "筛选", Value = "筛选", Attributes = new Dictionary<string, string> { ["class"] = "filter" } });
            return obs;
        };
        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Click)
            {
                var el = obs.Elements[int.Parse(action.Target!.Split('#')[1])];
                if (el.Key == "xhs.pub_search_filter")
                {
                    filterClicks++;
                    sim.FilterPanelOpen = true;
                }
            }
            return Task.CompletedTask;
        };

        var registry = Registry();
        var service = new PublicNoteSearchService(registry, exec, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask);
        var r = await service.SearchAsync(new PublicSearchRequest { Keyword = "咖啡", Sort = "general", TabId = sim.TabId, Limit = 10, MaxScrolls = 0 }, CancellationToken.None);

        Assert.True(r.Ok, r.Error?.Message);
        Assert.Equal(0, filterClicks);
        Assert.False(sim.FilterPanelOpen);
    }

    [Fact]
    public async Task Open_public_note_without_tab_id_uses_remembered_search_tab_instead_of_unrelated_active_tab()
    {
        var mem = new PublicNoteSearchMemory();
        // 曾在 tab 100 搜索到目标笔记，随后当前活动标签变成了另一个不含该笔记的 tab 200
        mem.Remember("株洲咖啡", new[] { Ids[0] }, tabId: 100);
        var sim = new ViewportSim { ScrollY = 0, TabId = 200, Url = "https://www.xiaohongshu.com/search_result?keyword=other&type=51" };
        sim.MountedCards.Clear();
        sim.MountedCards.Add(Ids[1]); // tab 200 上没有目标卡片
        var activeTab = 200UL;
        var exec = new FakeEffectExecutor();
        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Navigate) { sim.Url = action.Url ?? sim.Url; sim.TabId = 100; activeTab = 100; }
            else if (action.Kind == ActionType.Click)
            {
                var el = obs.Elements[int.Parse(action.Target!.Split('#')[1])];
                if (el.Key is "xhs.pub_card_cover" or "xhs.pub_card_title")
                    sim.OpenNoteId = PublicNoteParser.ExtractNoteId(el.Attributes.GetValueOrDefault("href"));
            }
            else if (action.Kind == ActionType.KeyPress) sim.OpenNoteId = null;
            return Task.CompletedTask;
        };
        // Observe 需要按请求 tab 区分：tab 100 有 Ids[0]，tab 200 只有 Ids[1]
        exec.OnObserve = q =>
        {
            var tid = q.TabId ?? activeTab;
            var obs = new Observation { Url = sim.OpenNoteId is not null && tid == 100 ? $"https://www.xiaohongshu.com/explore/{sim.OpenNoteId}?xsec_token=s" : "https://www.xiaohongshu.com/search_result?keyword=x", TabId = tid, Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2) };
            var id = tid == 100 ? Ids[0] : Ids[1];
            if (sim.OpenNoteId is not null && tid == 100)
            {
                obs.Elements.Add(new ElementSnapshot { Key = "xhs.pub_note_container", Safe = true, Visible = true });
                obs.Elements.Add(new ElementSnapshot { Key = "xhs.pub_note_title", Safe = true, Visible = true, Text = "详情", Value = "详情" });
            }
            else if (sim.OpenNoteId is null || tid != 100)
            {
                obs.Elements.Add(new ElementSnapshot { Key = "xhs.pub_card_cover", Safe = true, Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = $"/search_result/{id}?xsec_token=t" } });
            }
            return obs;
        };

        var fixture = new TestStore();
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("s").Id, new HashSet<Guid>(),
            Registry(), null, executor: exec, publicBrowserGate: new SemaphoreSlim(1, 1), delayAsync: (_, _) => Task.CompletedTask, searchMemory: mem);

        // 注意：如果 OpenAsync 在 current active tab 找不到后会重搜，为了精确测「优先直接用记忆中的 tab」，
        // 这里断言它第一次尝试就在 tab 100 上成功（不产生多余导航）。
        var json = await tools.ExecuteAsync(new ModelToolCall("t1", "open_public_note", new JsonObject { ["note_id"] = Ids[0] }), CancellationToken.None);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.ToString());
        Assert.Equal(100UL, doc.RootElement.GetProperty("tab_id").GetUInt64());
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Navigate);
    }

    [Fact]
    public async Task Search_new_keyword_navigates_in_place_on_requested_tab_instead_of_opening_new_tab()
    {
        var exec = new FakeEffectExecutor();
        var currentUrl = "https://www.xiaohongshu.com/search_result?keyword=old&type=51";
        var tabId = 42UL;
        exec.OnExecuteAsync = (action, _) =>
        {
            if (action.Kind == ActionType.Navigate)
            {
                Assert.True(action.InPlace, "公域搜索应使用 InPlace 原地导航而非 open -a 新开标签页");
                currentUrl = action.Url + "&type=51";
            }
            return Task.CompletedTask;
        };
        exec.OnObserve = _ => new Observation
        {
            Url = currentUrl,
            TabId = tabId,
            Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
            Elements =
            [
                new ElementSnapshot { Key = "xhs.pub_search_layout", Safe = true, Visible = true, Value = "layout" },
                new ElementSnapshot { Key = "xhs.pub_search_type_active", Safe = true, Visible = true, Text = "全部", Value = "全部" },
                new ElementSnapshot { Key = "xhs.pub_card_cover", Safe = true, Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = $"/search_result/{Ids[0]}?xsec_token=t" } },
                new ElementSnapshot { Key = "xhs.pub_feed_card", Safe = true, Visible = true, Enabled = true, Bounds = new Rect(100, 100, 200, 300) },
            ],
        };

        var r = await new PublicNoteSearchService(Registry(), exec, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask)
            .SearchAsync(new PublicSearchRequest { Keyword = "新关键词", Sort = "general", TabId = tabId, MaxScrolls = 0 }, CancellationToken.None);

        Assert.True(r.Ok, r.Error?.Message);
        Assert.Equal(tabId, r.TabId);
        Assert.All(exec.Actions.Where(a => a.Kind == ActionType.Navigate), a => Assert.True(a.InPlace));
    }

    [Fact]
    public async Task OpenDetail_and_scroll_steps_activate_chrome_target_tab_so_moko_focus_does_not_block()
    {
        var sim = new ViewportSim { ScrollY = 1800 };
        var mokoFrontmost = true;
        var exec = sim.CreateExecutor();
        exec.OnPrepareAsync = _ => { mokoFrontmost = false; return Task.CompletedTask; };
        var original = exec.OnExecuteAsync!;
        exec.OnExecuteAsync = async (action, obs) =>
        {
            if (action.Kind is ActionType.Scroll or ActionType.Click && mokoFrontmost)
                throw new ExecutorException("Chrome 已失去前台焦点，请人工接管", true);
            await original(action, obs);
        };

        var navigator = new PublicNoteModalNavigator(Registry(), exec, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask);
        var result = await navigator.OpenDetailByNoteIdAsync(sim.TabId, Ids[0], CancellationToken.None);

        Assert.True(result.Ok, $"{result.Code}: {result.Message}");
        Assert.NotEmpty(exec.PreparedTabs);
    }
}
