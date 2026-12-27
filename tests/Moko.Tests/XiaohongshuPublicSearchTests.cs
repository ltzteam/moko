using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicSearchTests
{
    private static ElementSnapshot El(string key, double x, double y, double w, double h, string? text = null, string? href = null, bool visible = true, string? cls = null)
    {
        var attrs = new Dictionary<string, string>();
        if (href is not null) attrs["href"] = href;
        if (cls is not null) attrs["class"] = cls;
        return new ElementSnapshot
        {
            Key = key,
            Text = text,
            Value = text,
            Visible = visible,
            Enabled = true,
            Safe = true,
            Role = "div",
            Bounds = new Rect(x, y, w, h),
            Attributes = attrs,
        };
    }

    private static Observation BuildListObs(string url, ulong tabId, string activeType, int cardCount, string idPrefix = "6b")
    {
        var elements = new List<ElementSnapshot>
        {
            El("xhs.pub_search_layout", 196, 72, 1284, 900),
            El("xhs.pub_search_type_active", 196, 88, 64, 20, activeType),
            El("xhs.pub_profile_self_link", 16, 508, 100, 48, "我", "/user/profile/6561add0000000000802c0cd"),
        };
        // 4 个类型 Tab，固定 x 坐标便于断言点击的是「视频」Tab
        string[] labels = ["全部", "图文", "视频", "用户"];
        for (var t = 0; t < labels.Length; t++)
        {
            elements.Add(El("xhs.pub_search_type_tab", 196 + t * 70, 88, 64, 40, labels[t], cls: labels[t] == activeType ? "channel active" : "channel"));
        }
        for (var i = 0; i < cardCount; i++)
        {
            var col = i % 4;
            var row = i / 4;
            var x = 196 + col * 260;
            var y = 200 + row * 340;
            var visible = y < 780;
            var noteId = $"{idPrefix}{i:D22}";
            elements.Add(El("xhs.pub_feed_card", x, y, 231, 320, visible: visible));
            elements.Add(El("xhs.pub_card_cover", x, y, 231, 290, href: $"/search_result/{noteId}?xsec_token=tok{i}", visible: visible));
            elements.Add(El("xhs.pub_card_title", x + 10, y + 298, 210, 20, $"笔记标题{i}", $"/search_result/{noteId}?xsec_token=tok{i}", visible));
            elements.Add(El("xhs.pub_card_author", x + 10, y + 322, 120, 18, "作者" + i, visible: visible));
            elements.Add(El("xhs.pub_card_like", x + 170, y + 322, 50, 18, (100 + i).ToString(), visible: visible));
        }
        return new Observation
        {
            Url = url,
            TabId = tabId,
            Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
            Elements = elements,
        };
    }

    private static (CreativeTools Tools, FakeEffectExecutor Exec, SemaphoreSlim Gate) CreateTools(FakeEffectExecutor exec, SemaphoreSlim? gate = null)
    {
        var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var service = new PlatformSensingService(registry, new PlatformSensingServiceTests.FakeTransportBridge(), new SemaphoreSlim(1, 1));
        var g = gate ?? new SemaphoreSlim(1, 1);
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("搜索测试").Id, new HashSet<Guid>(), registry, service,
            executor: exec, publicBrowserGate: g, delayAsync: (_, _) => Task.CompletedTask);
        return (tools, exec, g);
    }

    [Fact]
    public async Task Search_navigates_encodes_keyword_pins_resolved_tab_and_clamps_limit_and_scrolls()
    {
        var exec = new FakeEffectExecutor();
        string simUrl = "https://www.xiaohongshu.com/explore";
        ulong simTab = 5;
        var pool = new List<int>();
        for (var i = 0; i < 120; i++) pool.Add(i);
        var availableCount = 0;
        var pollsSinceNav = 0;

        exec.OnExecuteAsync = (action, _) =>
        {
            if (action.Kind == ActionType.Navigate)
            {
                // open -a 新开标签页并跳转到带 type=51 的搜索地址
                simUrl = action.Url + "&type=51";
                simTab = 99;
                availableCount = 0;
                pollsSinceNav = 0;
            }
            else if (action.Kind == ActionType.Scroll)
            {
                availableCount = Math.Min(120, availableCount + 20);
            }
            return Task.CompletedTask;
        };
        exec.OnObserve = q =>
        {
            pollsSinceNav++;
            if (pollsSinceNav >= 2 && availableCount == 0) availableCount = 20; // 首次加载 20 条
            return BuildListObs(simUrl, simTab, "全部", availableCount);
        };

        var (tools, _, _) = CreateTools(exec);
        var definition = tools.ToolDefinitions.Single(d => d.Name == "search_public_notes");
        Assert.Contains("导航", definition.Description);
        Assert.Contains("滚动", definition.Description);

        var json = await tools.ExecuteAsync(new ModelToolCall("s1", "search_public_notes", new JsonObject
        {
            ["keyword"] = "装修 灵感",
            ["tab_id"] = 5,
            ["limit"] = 45,
            ["max_scrolls"] = 99,
        }), CancellationToken.None);
        var root = JsonDocument.Parse(json).RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean(), json);
        Assert.Equal((ulong)99, root.GetProperty("tab_id").GetUInt64());
        Assert.Equal("装修 灵感", root.GetProperty("keyword").GetString());
        var notes = root.GetProperty("notes").EnumerateArray().ToArray();
        Assert.Equal(45, notes.Length);
        Assert.Equal(45, notes.Select(n => n.GetProperty("note_id").GetString()).Distinct().Count());
        Assert.Equal(2, root.GetProperty("scrolled_count").GetInt32());
        Assert.Equal("limit_reached", root.GetProperty("stop_reason").GetString());
        Assert.Equal("untrusted_web_content", root.GetProperty("data_trust").GetString());

        var nav = Assert.Single(exec.Actions, a => a.Kind == ActionType.Navigate);
        Assert.StartsWith("https://www.xiaohongshu.com/search_result?keyword=", nav.Url);
        Assert.Contains(Uri.EscapeDataString("装修 灵感"), nav.Url);

        var listQueries = exec.Observations.Where(q => q.Selectors.Any(s => s.Key == "xhs.pub_search_layout")).ToList();
        // 索引0=导航前探测，索引1=导航后发现新活动 Tab（open -a 新开标签），其后全部固定到 tab 99
        Assert.True(listQueries.Count >= 4);
        Assert.All(listQueries.Skip(2), q => Assert.Equal((ulong)99, q.TabId));

        Assert.Equal(2, exec.Actions.Count(a => a.Kind == ActionType.Scroll));
        Assert.All(exec.Actions.Where(a => a.Kind == ActionType.Scroll), a =>
        {
            Assert.NotNull(a.Target);
            Assert.True(a.DeltaY > 0);
        });
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Click);
    }

    [Fact]
    public async Task Search_type_filter_clicks_only_matching_channel_tab_and_survives_reload_reconnect()
    {
        var exec = new FakeEffectExecutor();
        string simUrl = "https://www.xiaohongshu.com/search_result?keyword=%E8%A3%85%E4%BF%AE&type=51";
        ulong simTab = 12;
        string activeLabel = "全部";
        var reconnectRemaining = 0;
        string? clickedTarget = null;
        ElementSnapshot? clickedElement = null;
        Observation? obsBeforeClick = null;

        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Click)
            {
                clickedTarget = action.Target;
                obsBeforeClick = obs;
                var idx = int.Parse(action.Target!.Split('#')[1]);
                clickedElement = obs.Elements[idx];
                if (action.Target.StartsWith("xhs.pub_search_type_tab#") && clickedElement.Text == "视频")
                {
                    activeLabel = "视频";
                    reconnectRemaining = 2; // 模拟切换类型后整页导航导致 Native Host 短暂断开
                }
            }
            return Task.CompletedTask;
        };
        exec.OnObserve = q =>
        {
            if (reconnectRemaining > 0)
            {
                reconnectRemaining--;
                throw new ExecutorException("Native host 已断开，正在重连", true);
            }
            return BuildListObs(simUrl, simTab, activeLabel, 25);
        };

        var (tools, _, _) = CreateTools(exec);
        var json = await tools.ExecuteAsync(new ModelToolCall("s2", "search_public_notes", new JsonObject
        {
            ["keyword"] = "装修",
            ["type"] = "video",
            ["tab_id"] = 12,
            ["limit"] = 10,
            ["max_scrolls"] = 0,
        }), CancellationToken.None);
        var root = JsonDocument.Parse(json).RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean(), json);
        Assert.Equal("video", root.GetProperty("type").GetString());
        Assert.Equal("视频", root.GetProperty("active_type_label").GetString());
        Assert.NotNull(clickedTarget);
        Assert.NotNull(obsBeforeClick);
        Assert.Equal("xhs.pub_search_type_tab", clickedElement!.Key);
        Assert.Equal("视频", clickedElement.Text);
        Assert.StartsWith("xhs.pub_search_type_tab#", clickedTarget);
        Assert.DoesNotContain("user", clickedElement.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_rejects_invalid_params_and_stops_on_login_or_404_without_scrolling()
    {
        var exec = new FakeEffectExecutor();
        exec.OnObserve = q => BuildListObs("https://www.xiaohongshu.com/search_result?keyword=x&type=51", 3, "全部", 20);

        var (tools, _, _) = CreateTools(exec);
        foreach (var badArgs in new[]
        {
            new JsonObject { ["keyword"] = "   " },
            new JsonObject { ["keyword"] = "装修", ["type"] = "user" },
            new JsonObject { ["keyword"] = "装修", ["sort"] = "bogus" },
        })
        {
            var res = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("b1", "search_public_notes", badArgs), CancellationToken.None)).RootElement;
            Assert.False(res.GetProperty("ok").GetBoolean());
            Assert.Equal("invalid_argument", res.GetProperty("error").GetProperty("code").GetString());
        }
        Assert.Empty(exec.Actions);
        Assert.Empty(exec.Observations);

        // 登录弹窗场景：不执行滚动、不点筛选，直接返回 login_required
        var loginCalls = 0;
        exec.OnObserve = q =>
        {
            loginCalls++;
            var o = BuildListObs("https://www.xiaohongshu.com/search_result?keyword=x&type=51", 3, "全部", 20);
            o.Elements.Add(new ElementSnapshot { Key = "xhs.pub_login_modal", Visible = true, Enabled = true, Safe = true });
            return o;
        };
        var loginRes = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("b2", "search_public_notes", new JsonObject { ["keyword"] = "装修", ["tab_id"] = 3 }), CancellationToken.None)).RootElement;
        Assert.False(loginRes.GetProperty("ok").GetBoolean());
        Assert.Equal("login_required", loginRes.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Scroll || a.Kind == ActionType.Click);

        // 无 token 裸导航或安全 404 场景 -> risk_redirect
        exec.Actions.Clear();
        exec.OnObserve = q =>
        {
            var o = BuildListObs("https://www.xiaohongshu.com/404?source=/404/sec_rypg&error_code=300013", 3, "全部", 0);
            return o;
        };
        var riskRes = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("b3", "search_public_notes", new JsonObject { ["keyword"] = "装修", ["tab_id"] = 3 }), CancellationToken.None)).RootElement;
        Assert.False(riskRes.GetProperty("ok").GetBoolean());
        Assert.Equal("risk_redirect", riskRes.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Scroll);
    }

    private static void AddSortElements(Observation obs, string activeSort, bool panelOpen)
    {
        obs.Elements.Add(El("xhs.pub_search_filter", 1330, 88, 60, 32, "筛选", cls: "filter"));
        // 相关搜索话题胶囊常带 active（如「综合」标签），绝不代表排序状态，专门放一个干扰项验证不会被误读
        obs.Elements.Add(El("xhs.pub_search_type_tab", 300, 160, 40, 20, "综合话题", cls: "tab active"));
        if (!panelOpen) return;
        string[] opts = ["综合", "最新", "最热"];
        for (var i = 0; i < opts.Length; i++)
            obs.Elements.Add(El("xhs.pub_search_sort_option", 1330, 130 + i * 36, 88, 32, opts[i], cls: "filter-option" + (opts[i] == activeSort ? " active" : "")));
    }

    [Fact]
    public async Task Search_sort_latest_opens_filter_clicks_option_and_verifies_active_sort()
    {
        var exec = new FakeEffectExecutor();
        string simUrl = "https://www.xiaohongshu.com/explore";
        var simSort = "综合";
        var panelOpen = false;

        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Navigate)
            {
                simUrl = action.Url + "&type=51";
                simSort = "综合";
                panelOpen = false;
            }
            else if (action.Kind == ActionType.Click)
            {
                var target = action.Target ?? "";
                if (target.StartsWith("xhs.pub_search_filter#", StringComparison.Ordinal)) panelOpen = true;
                else if (target.StartsWith("xhs.pub_search_sort_option#", StringComparison.Ordinal))
                {
                    var idx = int.Parse(target.Split('#')[1]);
                    var clicked = obs.Elements[idx];
                    Assert.Equal("xhs.pub_search_sort_option", clicked.Key);
                    simSort = clicked.Text!;
                    panelOpen = false; // 点击后平台自动收起筛选面板
                }
            }
            else if (action.Kind == ActionType.KeyPress) panelOpen = false;
            return Task.CompletedTask;
        };
        exec.OnObserve = q =>
        {
            var obs = BuildListObs(simUrl, 77, "全部", 10);
            AddSortElements(obs, simSort, panelOpen);
            return obs;
        };

        var (tools, _, _) = CreateTools(exec);
        var def = tools.ToolDefinitions.Single(d => d.Name == "search_public_notes");
        Assert.Contains("latest", def.InputSchema.ToJsonString());

        var json = await tools.ExecuteAsync(new ModelToolCall("s-sort", "search_public_notes", new JsonObject
        {
            ["keyword"] = "装修",
            ["sort"] = "latest",
            ["max_scrolls"] = 0,
        }), CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean(), root.ToString());
        Assert.Equal("latest", root.GetProperty("sort").GetString());
        Assert.Equal("最新", root.GetProperty("active_sort_label").GetString());
        // 应至少两次打开筛选：一次选「最新」，一次展开核验激活选项确实是「最新」
        Assert.True(exec.Actions.Count(a => a.Kind == ActionType.Click && (a.Target ?? "").StartsWith("xhs.pub_search_filter#", StringComparison.Ordinal)) >= 2);
        Assert.Contains(exec.Actions, a => a.Kind == ActionType.Click && (a.Target ?? "").StartsWith("xhs.pub_search_sort_option#", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_reused_page_with_general_never_clicks_filter_panel()
    {
        var exec = new FakeEffectExecutor();
        var panelOpen = false;
        var simSort = "最新"; // 页面此前被用户切成了「最新」
        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Click)
            {
                var t = action.Target ?? "";
                if (t.StartsWith("xhs.pub_search_filter#", StringComparison.Ordinal)) panelOpen = true;
                else if (t.StartsWith("xhs.pub_search_sort_option#", StringComparison.Ordinal))
                {
                    simSort = obs.Elements[int.Parse(t.Split('#')[1])].Text!;
                    panelOpen = false;
                }
            }
            else if (action.Kind == ActionType.KeyPress) panelOpen = false;
            return Task.CompletedTask;
        };
        exec.OnObserve = q =>
        {
            var obs = BuildListObs("https://www.xiaohongshu.com/search_result?keyword=%E8%A3%85%E4%BF%AE&type=51", 9, "全部", 10);
            AddSortElements(obs, simSort, panelOpen);
            return obs;
        };

        var (tools, _, _) = CreateTools(exec);
        var json = await tools.ExecuteAsync(new ModelToolCall("s-reuse", "search_public_notes", new JsonObject
        {
            ["keyword"] = "装修",
            ["sort"] = "general",
            ["tab_id"] = 9,
            ["max_scrolls"] = 0,
        }), CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean(), root.ToString());
        Assert.Equal("general", root.GetProperty("sort").GetString());
        Assert.False(panelOpen); // 默认 general 不打开筛选面板，避免干扰列表后续卡片点击
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Click && (a.Target ?? "").StartsWith("xhs.pub_search_filter#", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_stops_immediately_on_initial_hard_block_without_navigating()
    {
        var exec = new FakeEffectExecutor();
        exec.OnObserve = q =>
        {
            var obs = BuildListObs("https://www.xiaohongshu.com/explore", 31, "全部", 10);
            obs.Elements.Add(new ElementSnapshot { Key = "xhs.pub_login_modal", Visible = true, Enabled = true, Safe = true });
            return obs;
        };
        var (tools, _, _) = CreateTools(exec);
        var json = await tools.ExecuteAsync(new ModelToolCall("s-block", "search_public_notes", new JsonObject { ["keyword"] = "装修" }), CancellationToken.None);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("login_required", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Navigate);
        Assert.Empty(exec.Actions);
    }

    [Fact]
    public async Task Search_sort_reports_sort_not_applied_when_active_label_never_changes()
    {
        var exec = new FakeEffectExecutor();
        var panelOpen = false;
        var simUrl = "https://www.xiaohongshu.com/search_result?keyword=x&type=51";
        exec.OnExecuteAsync = (action, _) =>
        {
            if (action.Kind == ActionType.Navigate) simUrl = action.Url + "&type=51";
            if (action.Kind == ActionType.Click && (action.Target ?? "").StartsWith("xhs.pub_search_filter#", StringComparison.Ordinal)) panelOpen = true;
            else if (action.Kind == ActionType.Click && (action.Target ?? "").StartsWith("xhs.pub_search_sort_option#", StringComparison.Ordinal)) panelOpen = false;
            else if (action.Kind == ActionType.KeyPress) panelOpen = false;
            return Task.CompletedTask;
        };
        exec.OnObserve = q =>
        {
            // 模拟平台没有真正切换排序：激活标签恒为「综合」
            var obs = BuildListObs(simUrl, 3, "全部", 10);
            AddSortElements(obs, "综合", panelOpen);
            return obs;
        };

        var (tools, _, _) = CreateTools(exec);
        var json = await tools.ExecuteAsync(new ModelToolCall("s-bad", "search_public_notes", new JsonObject
        {
            ["keyword"] = "装修",
            ["sort"] = "hottest",
            ["max_scrolls"] = 0,
        }), CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("sort_not_applied", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Scroll);
    }

    [Fact]
    public async Task Search_returns_browser_busy_immediately_when_shared_gate_held_without_any_action()
    {
        var exec = new FakeEffectExecutor();
        var gate = new SemaphoreSlim(1, 1);
        var (tools, _, _) = CreateTools(exec, gate);
        Assert.True(gate.Wait(0));
        try
        {
            var res = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("busy", "search_public_notes", new JsonObject { ["keyword"] = "装修", ["tab_id"] = 5 }), CancellationToken.None)).RootElement;
            Assert.False(res.GetProperty("ok").GetBoolean());
            Assert.Equal("browser_busy", res.GetProperty("error").GetProperty("code").GetString());
            Assert.Empty(exec.Actions);
            Assert.Empty(exec.Observations);
        }
        finally
        {
            gate.Release();
        }
    }

    [Fact]
    public async Task Search_stops_early_on_no_new_items_and_never_pins_non_search_tab_after_navigation()
    {
        // 1. 无新增卡片 -> 提前停止并返回 no_more_items
        var exec = new FakeEffectExecutor();
        string simUrl = "https://www.xiaohongshu.com/explore";
        ulong simTab = 5;
        exec.OnExecuteAsync = (action, _) =>
        {
            if (action.Kind == ActionType.Navigate) { simUrl = action.Url + "&type=51"; simTab = 5; }
            // Scroll 不增加任何新卡片
            return Task.CompletedTask;
        };
        exec.OnObserve = _ => BuildListObs(simUrl, simTab, "全部", 20);
        var (tools, _, _) = CreateTools(exec);
        var res = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("nm", "search_public_notes", new JsonObject
        {
            ["keyword"] = "测试",
            ["tab_id"] = 5,
            ["limit"] = 50,
            ["max_scrolls"] = 3,
        }), CancellationToken.None)).RootElement;
        Assert.True(res.GetProperty("ok").GetBoolean());
        Assert.Equal("no_more_items", res.GetProperty("stop_reason").GetString());
        Assert.Equal(1, res.GetProperty("scrolled_count").GetInt32()); // 第一次滚动无新增就提前停止

        // 2. InPlace 原地导航钉在请求 tab 5：即使其他 tab（如用户切到的 555 或别的搜索页 99）出现搜索内容，也不改钉到它们，且等 tab 5 自己的新关键词 URL 生效
        exec.Actions.Clear();
        exec.Observations.Clear();
        var pollsOn5 = 0;
        exec.OnObserve = q =>
        {
            if (q.TabId == 5)
            {
                pollsOn5++;
                var url5 = pollsOn5 < 3 ? "https://www.xiaohongshu.com/explore" : $"https://www.xiaohongshu.com/search_result?keyword={Uri.EscapeDataString("不同关键词2")}&type=51";
                return BuildListObs(url5, 5, "全部", 20);
            }
            // 其他标签页（用户切到前台 555 或历史搜索页 99）持续展示其它搜索内容，也绝不能被钉上
            return BuildListObs("https://www.xiaohongshu.com/search_result?keyword=other&type=51", 99, "全部", 20);
        };
        exec.OnExecuteAsync = (_, _) => Task.CompletedTask;
        var res2 = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("pin", "search_public_notes", new JsonObject
        {
            ["keyword"] = "不同关键词2",
            ["tab_id"] = 5,
            ["limit"] = 10,
            ["max_scrolls"] = 0,
        }), CancellationToken.None)).RootElement;
        Assert.True(res2.GetProperty("ok").GetBoolean(), res2.ToString());
        Assert.Equal((ulong)5, res2.GetProperty("tab_id").GetUInt64());
    }
}
