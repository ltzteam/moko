using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublicCommentAgentFlowTests
{
    private const string NoteA = "6b0fd40b000000003201c001";

    [Fact]
    public async Task Agent_forces_final_text_answer_on_last_round_instead_of_throwing_budget_error()
    {
        using var fixture = new TestStore();
        var model = new ForceBudgetModel();
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());

        var result = await agent.SendAsync(new AgentRequest(null, "随便选一篇评论", [], []), _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(MessageStatus.Complete, result.AssistantMessage.Status);
        Assert.True(model.SawToolFreeFinalRequest, "最后一轮应去掉 tools 强制模型给出最终文字答复");
        Assert.DoesNotContain("本轮工具调用次数过多", result.AssistantMessage.Content);
        Assert.Contains("已挑好第一篇", result.AssistantMessage.Content);
    }

    [Fact]
    public async Task Tool_note_ids_from_previous_turn_remain_available_in_next_turn_model_context()
    {
        using var fixture = new TestStore();
        var simUrl = "https://www.xiaohongshu.com/search_result?keyword=%E5%92%96%E5%95%A1&type=51";
        var exec = new FakeEffectExecutor
        {
            OnExecuteAsync = (a, _) => { if (a.Kind == ActionType.Navigate) simUrl = a.Url + "&type=51"; return Task.CompletedTask; },
            OnObserve = _ => SearchObs(simUrl),
        };
        var model = new QueueModel(
            [new ToolCallDelta(new ModelToolCall("c1", "search_public_notes", new JsonObject { ["keyword"] = "咖啡店", ["limit"] = 3, ["max_scrolls"] = 0 }))],
            [new TextDelta("找到几家株洲咖啡店，标题见列表。")],
            [new TextDelta("好，我接着挑第一篇准备评论。")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load(), PlatformCatalog.CreateRegistry(), null, exec);

        var t1 = await agent.SendAsync(new AgentRequest(null, "搜一下咖啡店", [], []), _ => Task.CompletedTask, CancellationToken.None);
        await agent.SendAsync(new AgentRequest(t1.SessionId, "随便选一个", [], []), _ => Task.CompletedTask, CancellationToken.None);

        // 第二轮模型的请求上下文里应包含上一轮 search_public_notes 返回过的 note_id（即便助手文案没写出 ID）
        var reqAfterTurn2User = model.Requests.Last();
        Assert.Contains(reqAfterTurn2User.Messages, m => m.Text.Contains(NoteA, StringComparison.Ordinal));
    }

    [Fact]
    public async Task In_place_search_does_not_return_stale_old_keyword_results_before_navigation_commits()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var exec = new FakeEffectExecutor();
        var currentUrl = "https://www.xiaohongshu.com/search_result?keyword=%E5%92%96%E5%95%A1&type=51";
        var pendingNavUrl = "";
        var pollsAfterNav = 0;
        var noteForPage = "6b0fd40b000000003201a001";
        const string NoteB = "6b0fd40b000000003201b002";

        exec.OnExecuteAsync = (action, _) =>
        {
            if (action.Kind == ActionType.Navigate)
            {
                pendingNavUrl = action.Url + "&type=51";
                pollsAfterNav = 0;
            }
            return Task.CompletedTask;
        };
        exec.OnObserve = q =>
        {
            if (!string.IsNullOrEmpty(pendingNavUrl))
            {
                pollsAfterNav++;
                if (pollsAfterNav >= 3) { currentUrl = pendingNavUrl; pendingNavUrl = ""; }
            }
            return SearchObs(currentUrl, currentUrl.Contains("%E5%A5%B6%E8%8C%B6") ? NoteB : noteForPage, q.TabId ?? 42);
        };

        var r = await new PublicNoteSearchService(registry, exec, new SemaphoreSlim(1, 1), (_, _) => Task.CompletedTask)
            .SearchAsync(new PublicSearchRequest { Keyword = "奶茶", Sort = "general", TabId = 42, Limit = 5, MaxScrolls = 0 }, CancellationToken.None);

        Assert.True(r.Ok, r.Error?.Message);
        Assert.Equal(NoteB, Assert.Single(r.Notes).NoteId);
    }

    [Fact]
    public async Task BrowserExecutor_refuses_to_click_reordered_card_with_different_href()
    {
        var orig = CardObs("https://www.xiaohongshu.com/explore/aaaaaaaaaaaaaaaaaaaaaaaa?xsec_token=t1");
        var moved = CardObs("https://www.xiaohongshu.com/explore/bbbbbbbbbbbbbbbbbbbbbbbb?xsec_token=t2");
        var transport = new SequenceTransport(orig, moved);
        var input = new SimpleInput();
        var executor = new BrowserExecutor(transport, input, new Random(1));

        var ex = await Assert.ThrowsAsync<ExecutorException>(() =>
            executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Click, Target = "xhs.pub_card_cover#0" }, orig, CancellationToken.None));

        Assert.DoesNotContain("ClickCurrent", input.Calls);
    }

    [Fact]
    public async Task Prepare_note_comment_rejects_missing_account_id_without_creating_ticket_and_tools_describe_sources()
    {
        using var fixture = new TestStore();
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("s").Id, new HashSet<Guid>(), PlatformCatalog.CreateRegistry());

        var json = await tools.ExecuteAsync(new ModelToolCall("p1", "prepare_note_comment", new JsonObject
        {
            ["note_id"] = NoteA,
            ["comment_text"] = "咖啡不错",
            ["account_id"] = "",
        }), CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("confirmation_token", out _));
        Assert.DoesNotContain("confirmation_token", json);

        Assert.Contains("account_id", tools.ToolDefinitions.Single(d => d.Name == "open_public_note").Description);
        Assert.Contains("open_public_note", tools.ToolDefinitions.Single(d => d.Name == "prepare_note_comment").Description);
    }

    private static Observation SearchObs(string url = "https://www.xiaohongshu.com/search_result?keyword=%E5%92%96%E5%95%A1&type=51", string? noteId = null, ulong tab = 42) => new()
    {
        Url = url,
        TabId = tab,
        Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
        Elements =
        [
            new ElementSnapshot { Key = "xhs.pub_search_layout", Safe = true, Visible = true, Enabled = true, Value = "layout" },
            new ElementSnapshot { Key = "xhs.pub_search_type_active", Safe = true, Visible = true, Enabled = true, Text = "全部", Value = "全部" },
            new ElementSnapshot { Key = "xhs.pub_feed_card", Safe = true, Visible = true, Enabled = true, Bounds = new Rect(100, 100, 240, 320) },
            new ElementSnapshot { Key = "xhs.pub_card_cover", Safe = true, Visible = true, Enabled = true, Bounds = new Rect(100, 100, 240, 280), Attributes = new Dictionary<string, string> { ["href"] = $"/search_result/{noteId ?? NoteA}?xsec_token=t" } },
            new ElementSnapshot { Key = "xhs.pub_card_title", Safe = true, Visible = true, Enabled = true, Text = "株洲咖啡店", Value = "株洲咖啡店", Bounds = new Rect(105, 390, 200, 20), Attributes = new Dictionary<string, string> { ["href"] = $"/search_result/{noteId ?? NoteA}?xsec_token=t" } },
        ],
    };

    private static Observation CardObs(string href) => new()
    {
        Url = "https://www.xiaohongshu.com/search_result?keyword=x",
        TabId = 1,
        Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
        Elements =
        [
            new ElementSnapshot { Key = "xhs.pub_card_cover", Role = "link", Text = "", Value = "", Safe = true, Visible = true, Enabled = true, Bounds = new Rect(200, 250, 200, 280), Attributes = new Dictionary<string, string> { ["href"] = href } },
        ],
    };

    private sealed class ForceBudgetModel : IChatModel
    {
        public bool SawToolFreeFinalRequest;
        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (request.Tools.Count == 0)
            {
                SawToolFreeFinalRequest = true;
                yield return new TextDelta("已挑好第一篇咖啡店笔记，给你生成确认卡。");
            }
            else
            {
                yield return new ToolCallDelta(new ModelToolCall(Guid.NewGuid().ToString("N"), "get_current_draft", new JsonObject()));
            }
            await Task.CompletedTask;
        }
    }

    private sealed class QueueModel(params IReadOnlyList<ChatModelEvent>[] rounds) : IChatModel
    {
        private int _i;
        public List<ChatModelRequest> Requests { get; } = new();
        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            var r = rounds[_i < rounds.Length ? _i++ : rounds.Length - 1];
            foreach (var e in r) { ct.ThrowIfCancellationRequested(); yield return e; }
            await Task.CompletedTask;
        }
    }

    private sealed class SequenceTransport(Observation a, Observation b) : IObservationTransport
    {
        public bool IsConnected => true;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(b);
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class SimpleInput : IInputController
    {
        public List<string> Calls { get; } = new();
        public void ActivateChrome() { }
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) { }
        public void MoveTo(ScreenPoint point) => Calls.Add("MoveTo");
        public void Click(ScreenPoint point) => Calls.Add("Click");
        public void ClickCurrent() => Calls.Add("ClickCurrent");
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() { }
        public void PasteText(string text) { }
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }
}
