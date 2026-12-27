using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicCollectTests
{
    private static readonly string[] NoteIds =
    [
        "6b0fd40b000000003201d001",
        "6b0fd40b000000003201d002",
        "6b0fd40b000000003201d003",
        "6b0fd40b000000003201d004",
        "6b0fd40b000000003201d005",
        "6b0fd40b000000003201d006",
        "6b0fd40b000000003201d007",
        "6b0fd40b000000003201d008",
        "6b0fd40b000000003201d009",
        "6b0fd40b000000003201d00a",
        "6b0fd40b000000003201d00b",
        "6b0fd40b000000003201d00c",
        "6b0fd40b000000003201d00d",
        "6b0fd40b000000003201d00e",
        "6b0fd40b000000003201d00f",
    ];

    private sealed class ListSim
    {
        public string BaseUrl = "https://www.xiaohongshu.com/search_result?keyword=%E8%A3%85%E4%BF%AE&type=51";
        public ulong TabId = 7;
        public string? OpenNoteId;
        public bool LoginModal;
        public int ScrollOffset;
        public bool ModalStuck;
        public HashSet<string> CardPool { get; } = new(NoteIds.Take(12));

        public Observation BuildObs()
        {
            var url = OpenNoteId is null ? BaseUrl : $"https://www.xiaohongshu.com/explore/{OpenNoteId}?xsec_token=session";
            var els = new List<ElementSnapshot>
            {
                El("xhs.pub_profile_self_link", 16, 508, 100, 40, "/user/profile/6561add0000000000802c0cd"),
            };
            for (var i = 0; i < 12; i++)
            {
                var id = NoteIds[i];
                if (!CardPool.Contains(id)) continue;
                var y = 200 + i * 340 - ScrollOffset;
                var visible = y >= 0 && y < 750;
                els.Add(El("xhs.pub_feed_card", 200 + (i % 4) * 260, y, 231, 320));
                els.Add(El("xhs.pub_card_cover", 200 + (i % 4) * 260, y, 231, 280, href: $"/search_result/{id}?xsec_token=c{i}", visible: visible));
            }

            if (OpenNoteId is not null)
            {
                els.Add(El("xhs.pub_note_container", 500, 80, 900, 780));
                els.Add(El("xhs.pub_modal_close", 32, 32, 40, 40, null, null));
                els.Add(El("xhs.pub_note_title", 831, 121, 391, 25, $"标题-{OpenNoteId[^4..]}"));
                els.Add(El("xhs.pub_note_desc", 831, 154, 391, 200, new string('详', 2500)));
                els.Add(El("xhs.pub_note_like_count", 1015, 707, 30, 16, "88"));
                els.Add(El("xhs.pub_note_like_use", 989, 707, 20, 18, null, null, new() { ["href"] = "#like_b" }));
                els.Add(El("xhs.pub_note_collect_use", 1063, 707, 20, 18, null, null, new() { ["href"] = "sprite.svg#collect" }));
                els.Add(El("xhs.pub_comment_item", 600, 200, 360, 60, null, null, new() { ["id"] = "comment-c100", ["class"] = "comment-item" }));
                els.Add(El("xhs.pub_comment_body", 610, 215, 300, 20, $"评论正文-{OpenNoteId[^4..]}"));
                els.Add(El("xhs.pub_comment_author", 610, 200, 100, 15, "读者甲"));
            }

            if (LoginModal)
            {
                els.Add(new ElementSnapshot { Key = "xhs.pub_login_modal", Visible = true, Enabled = true, Safe = true });
            }

            return new Observation
            {
                Url = url,
                TabId = TabId,
                Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
                Elements = els,
            };
        }

        private static ElementSnapshot El(string key, double x, double y, double w, double h, string? text = null, string? href = null, Dictionary<string, string>? attrs = null, bool visible = true) => new()
        {
            Key = key,
            Text = text,
            Value = text,
            Visible = visible,
            Enabled = true,
            Safe = true,
            Bounds = new Rect(x, y, w, h),
            Attributes = href is not null ? new Dictionary<string, string> { ["href"] = href } : attrs ?? new(),
        };
    }

    private static (CreativeTools Tools, FakeEffectExecutor Exec, ListSim Sim) CreateCollectHarness()
    {
        var sim = new ListSim();
        var exec = new FakeEffectExecutor();
        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Navigate)
            {
                sim.BaseUrl = action.Url ?? sim.BaseUrl;
                sim.OpenNoteId = null;
            }
            else if (action.Kind == ActionType.Scroll)
            {
                sim.ScrollOffset += (int)(action.DeltaY ?? 0);
            }
            else if (action.Kind == ActionType.Click)
            {
                var parts = action.Target!.Split('#');
                var idx = int.Parse(parts[1]);
                var el = obs.Elements[idx];
                Assert.Equal(parts[0], el.Key);
                // 铁律：组合采集状态机绝不允许点击赞、藏、关注、评论输入框或发送按钮
                Assert.True(el.Key is "xhs.pub_card_cover" or "xhs.pub_card_title" or "xhs.pub_modal_close",
                    $"collect_public_notes 点击了不允许的目标：{el.Key}");

                if (el.Key is "xhs.pub_card_cover" or "xhs.pub_card_title")
                {
                    var id = PublicNoteParser.ExtractNoteId(el.Attributes.GetValueOrDefault("href"));
                    sim.OpenNoteId = id;
                }
                else if (el.Key == "xhs.pub_modal_close" && !sim.ModalStuck)
                {
                    sim.OpenNoteId = null;
                }
            }
            else if (action.Kind == ActionType.KeyPress && action.Key == "Escape")
            {
                if (!sim.ModalStuck) sim.OpenNoteId = null;
            }
            return Task.CompletedTask;
        };
        exec.OnObserve = q => sim.BuildObs();

        var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var service = new PlatformSensingService(registry, new PlatformSensingServiceTests.FakeTransportBridge(), new SemaphoreSlim(1, 1));
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("采集").Id, new HashSet<Guid>(), registry, service,
            executor: exec, publicBrowserGate: new SemaphoreSlim(1, 1), delayAsync: (_, _) => Task.CompletedTask);
        return (tools, exec, sim);
    }

    [Fact]
    public async Task Collect_clicks_cards_reads_details_comments_and_closes_each_modal_cleanly()
    {
        var (tools, exec, sim) = CreateCollectHarness();
        var definition = tools.ToolDefinitions.Single(d => d.Name == "collect_public_notes");
        Assert.Contains("可信点击", definition.Description);
        Assert.Contains("不会点赞", definition.Description);

        var wanted = new[] { NoteIds[0], NoteIds[1], NoteIds[2] };
        var json = await tools.ExecuteAsync(new ModelToolCall("c1", "collect_public_notes", new JsonObject
        {
            ["tab_id"] = 7,
            ["note_ids"] = new JsonArray(wanted.Select(w => (JsonNode)w).ToArray()),
            ["max_notes"] = 5,
            ["include_comments"] = true,
            ["max_comments"] = 10,
        }), CancellationToken.None);
        var root = JsonDocument.Parse(json).RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean(), json);
        Assert.False(root.GetProperty("partial").GetBoolean());
        Assert.False(root.GetProperty("modal_stuck_open").GetBoolean());
        var collected = root.GetProperty("collected").EnumerateArray().ToArray();
        Assert.Equal(3, collected.Length);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(wanted[i], collected[i].GetProperty("note_id").GetString());
            Assert.Equal($"标题-{wanted[i][^4..]}", collected[i].GetProperty("detail").GetProperty("title").GetString());
            // 组合工具单篇正文截断到 2000 字并标注
            Assert.True(collected[i].GetProperty("detail").GetProperty("body").GetString()!.Length <= 2000);
            Assert.True(collected[i].GetProperty("detail").GetProperty("body_truncated").GetBoolean());
            Assert.Single(collected[i].GetProperty("comments").EnumerateArray());
            Assert.Contains("评论正文-", collected[i].GetProperty("comments")[0].GetProperty("body").GetString());
        }

        // 纯 note_ids 模式不导航 URL，只点卡片与关闭按钮
        Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Navigate);
        Assert.True(sim.OpenNoteId is null); // 最后弹层已干净关闭
        Assert.Contains(exec.Actions, a => a.Kind == ActionType.Click);
        Assert.Contains("untrusted_web_content", root.GetProperty("data_trust").GetString());
    }

    [Fact]
    public async Task Collect_skips_unmatched_cards_and_aborts_immediately_on_login_guard()
    {
        var (tools, exec, sim) = CreateCollectHarness();
        var missingId = NoteIds[10];
        sim.CardPool.Remove(missingId);
        var clickCounter = 0;

        // 在第二张不存在的卡处理完后注入登录弹窗，验证后续第三篇不再执行任何点击
        var innerHandler = exec.OnExecuteAsync!;
        exec.OnExecuteAsync = async (action, obs) =>
        {
            await innerHandler(action, obs);
            if (action.Kind == ActionType.Click) clickCounter++;
            if (sim.ScrollOffset >= 1400 && !sim.LoginModal && sim.OpenNoteId is null)
            {
                sim.LoginModal = true; // 模拟滚到底部触发风控登录弹窗
            }
        };

        var wanted = new[] { NoteIds[0], missingId, NoteIds[1] };
        var json = await tools.ExecuteAsync(new ModelToolCall("c2", "collect_public_notes", new JsonObject
        {
            ["tab_id"] = 7,
            ["note_ids"] = new JsonArray(wanted.Select(w => (JsonNode)w).ToArray()),
        }), CancellationToken.None);
        var root = JsonDocument.Parse(json).RootElement;

        Assert.False(root.GetProperty("ok").GetBoolean(), json);
        Assert.Equal("login_required", root.GetProperty("error").GetProperty("code").GetString());
        Assert.True(root.GetProperty("partial").GetBoolean()); // 第一篇已成功采集保留
        Assert.Single(root.GetProperty("collected").EnumerateArray());
        Assert.True(sim.LoginModal);
        // 登录弹窗出现后没有任何新的写/卡片点击（仅允许安全关闭或根本不点）
        Assert.True(clickCounter <= 4, $"login wall 后出现了额外点击，共 {clickCounter} 次");
        Assert.Equal("untrusted_web_content", root.GetProperty("data_trust").GetString());
    }

    [Fact]
    public async Task Collect_clamps_max_notes_to_10_validates_ids_and_stops_when_modal_stuck()
    {
        var (tools, exec, sim) = CreateCollectHarness();
        // 非法 note_id 直接拒绝且不点击
        var bad = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("c3", "collect_public_notes", new JsonObject
        {
            ["tab_id"] = 7,
            ["note_ids"] = new JsonArray("not-a-note-id"),
        }), CancellationToken.None)).RootElement;
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.Equal("invalid_argument", bad.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(exec.Actions);

        // 弹层卡死无法关闭时熔断后续篇目
        sim.ModalStuck = true;
        var json = await tools.ExecuteAsync(new ModelToolCall("c4", "collect_public_notes", new JsonObject
        {
            ["tab_id"] = 7,
            ["note_ids"] = new JsonArray(NoteIds.Take(3).Select(w => (JsonNode)w).ToArray()),
        }), CancellationToken.None);
        var root = JsonDocument.Parse(json).RootElement;
        Assert.True(root.GetProperty("modal_stuck_open").GetBoolean());
        Assert.Single(root.GetProperty("collected").EnumerateArray());
        // 只点击了 1 张卡片（其余点击都是关闭尝试），绝不带着未关弹层去点第 2 张卡
        var cardClicks = exec.Actions.Count(a => a.Kind == ActionType.Click && a.Target != null && a.Target.StartsWith("xhs.pub_card_"));
        Assert.Equal(1, cardClicks);

        // max_notes 硬上限 10
        exec.Actions.Clear();
        sim.ModalStuck = false;
        sim.OpenNoteId = null;
        var all15 = NoteIds.ToArray();
        var clamped = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("c5", "collect_public_notes", new JsonObject
        {
            ["tab_id"] = 7,
            ["note_ids"] = new JsonArray(all15.Select(w => (JsonNode)w).ToArray()),
            ["max_notes"] = 50,
        }), CancellationToken.None)).RootElement;
        var totalProcessed = clamped.GetProperty("collected").GetArrayLength() + clamped.GetProperty("failed_or_skipped").GetArrayLength();
        Assert.Equal(10, totalProcessed);
        Assert.Equal(10, clamped.GetProperty("requested_count").GetInt32());
    }

    [Fact]
    public async Task Collect_all_failed_is_not_ok_and_executor_errors_or_budget_keep_partial_results()
    {
        var registry = PlatformCatalog.CreateRegistry();

        // A. 全部卡片缺失 -> ok=false
        var simA = new ListSim { CardPool = { } };
        var execA = new FakeEffectExecutor { OnObserve = _ => simA.BuildObs() };
        var rAllMissing = await new PublicNoteCollectService(registry, execA, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask).CollectAsync(
            new PublicCollectRequest { TabId = 7, NoteIds = new[] { NoteIds[0], NoteIds[1] }, MaxNotes = 5 });
        Assert.False(rAllMissing.Ok);
        Assert.Equal(2, rAllMissing.FailedOrSkipped.Count);
        Assert.Empty(rAllMissing.Collected);

        // B. 预算耗尽：第 1 篇成功后时钟推进超出 targets*25s，剩余进入 skipped(budget_exceeded) 且保留已完成部分
        var now = DateTimeOffset.UtcNow;
        var simB = new ListSim();
        var execB = new FakeEffectExecutor { OnObserve = _ => simB.BuildObs() };
        execB.OnExecuteAsync = async (action, obs) =>
        {
            if (action.Kind == ActionType.Click)
            {
                var idx = int.Parse(action.Target!.Split('#')[1]);
                var el = obs.Elements[idx];
                if (el.Key is "xhs.pub_card_cover" or "xhs.pub_card_title")
                {
                    simB.OpenNoteId = PublicNoteParser.ExtractNoteId(el.Attributes["href"]);
                    now = now.AddMinutes(10); // 模拟打开首篇花了很久超出总预算
                }
                else if (el.Key == "xhs.pub_modal_close") simB.OpenNoteId = null;
            }
            else if (action.Kind == ActionType.Scroll) simB.ScrollOffset += (int)(action.DeltaY ?? 0);
            await Task.CompletedTask;
        };
        var rBudget = await new PublicNoteCollectService(registry, execB, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask, () => now).CollectAsync(
            new PublicCollectRequest { TabId = 7, NoteIds = new[] { NoteIds[0], NoteIds[1], NoteIds[2] }, MaxNotes = 3 });
        Assert.True(rBudget.Partial);
        Assert.Single(rBudget.Collected);
        Assert.Contains(rBudget.FailedOrSkipped, s => s.ReasonCode == "budget_exceeded");

        // C. 单篇 ExecutorException 不丢已采集结果：第 2 篇抛异常、第 3 篇正常
        var simC = new ListSim();
        var execC = new FakeEffectExecutor { OnObserve = q => simC.BuildObs() };
        var failOnce = true;
        execC.OnExecuteAsync = async (action, obs) =>
        {
            if (action.Kind == ActionType.Click)
            {
                var idx = int.Parse(action.Target!.Split('#')[1]);
                var el = obs.Elements[idx];
                if (el.Key is "xhs.pub_card_cover" or "xhs.pub_card_title")
                {
                    var id = PublicNoteParser.ExtractNoteId(el.Attributes["href"]);
                    if (id == NoteIds[1] && failOnce)
                    {
                        failOnce = false;
                        throw new ExecutorException("native host transient disconnect", true);
                    }
                    simC.OpenNoteId = id;
                }
                else if (el.Key == "xhs.pub_modal_close") simC.OpenNoteId = null;
            }
            else if (action.Kind == ActionType.Scroll) simC.ScrollOffset += (int)(action.DeltaY ?? 0);
            await Task.CompletedTask;
        };
        var rPartial = await new PublicNoteCollectService(registry, execC, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask).CollectAsync(
            new PublicCollectRequest { TabId = 7, NoteIds = new[] { NoteIds[0], NoteIds[1], NoteIds[2] }, MaxNotes = 3 });
        Assert.True(rPartial.Partial, rPartial.Error?.Message);
        Assert.True(rPartial.Collected.Count == 2, string.Join(" | ", rPartial.FailedOrSkipped.Select(s => s.NoteId + " => " + s.ReasonCode + ":" + s.Message)));
        Assert.Single(rPartial.FailedOrSkipped);
        _ = simA;
    }

}
