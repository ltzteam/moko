using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicEngagementToolTests
{
    private const string NoteId = "6b0fd40b000000003201d001";
    private const string SelfUserId = "6561add0000000000802c0cd";

    private static ElementSnapshot El(string key, string? text = null, Dictionary<string, string>? attrs = null) => new()
    {
        Key = key,
        Text = text,
        Value = text,
        Visible = true,
        Enabled = true,
        Safe = true,
        Bounds = new Rect(900, 700, 60, 24),
        Attributes = attrs ?? new(),
    };

    private static (CreativeTools Tools, FakeEffectExecutor Exec, TestStore Fixture, Action SetLiked, Func<bool> GetLiked) CreateToolHarness(Func<bool>? autoConfirm = null, Func<DateTimeOffset>? clock = null)
    {
        var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var liked = false;
        var exec = new FakeEffectExecutor();
        exec.OnObserve = q =>
        {
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "xhs.pub_note_container", Visible = true, Enabled = true, Safe = true },
                El("xhs.pub_note_title", "测试笔记标题"),
                El("xhs.pub_profile_self_link", "我", new() { ["href"] = $"/user/profile/{SelfUserId}" }),
                El("xhs.pub_note_like", "1731", new() { ["class"] = "like-wrapper like-active" }),
                El("xhs.pub_note_like_count", "1731"),
                El("xhs.pub_note_like_use", null, new() { ["href"] = liked ? "#liked" : "#like_b" }),
                El("xhs.pub_note_collect", "557"),
                El("xhs.pub_note_collect_use", null, new() { ["href"] = "sprite.svg#collect" }),
            };
            return new Observation
            {
                Url = $"https://www.xiaohongshu.com/explore/{NoteId}?xsec_token=t",
                TabId = q.TabId ?? 9,
                Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
                Elements = elements,
            };
        };
        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Click)
            {
                var idx = int.Parse(action.Target!.Split('#')[1]);
                Assert.Equal("xhs.pub_note_like", obs.Elements[idx].Key);
                liked = !liked;
            }
            return Task.CompletedTask;
        };
        var sessionId = fixture.Store.CreateSession("赞藏票据").Id;
        var tools = new CreativeTools(fixture.Store, fixture.Creations, sessionId, new HashSet<Guid>(), registry, null,
            executor: exec, publicBrowserGate: new SemaphoreSlim(1, 1),
            delayAsync: (_, _) => Task.CompletedTask,
            isPublicLikeCollectAutoConfirm: autoConfirm, clock: clock);
        return (tools, exec, fixture, () => liked = true, () => liked);
    }

    [Fact]
    public async Task Default_mode_creates_pending_ticket_and_never_touches_browser()
    {
        var (tools, exec, fixture, _, _) = CreateToolHarness();
        using (fixture)
        {
            Assert.Contains(tools.ToolDefinitions, d => d.Name == "set_note_like");
            Assert.Contains(tools.ToolDefinitions, d => d.Name == "set_note_collection");

            var json = await tools.ExecuteAsync(new ModelToolCall("l1", "set_note_like", new JsonObject
            {
                ["note_id"] = NoteId,
                ["enabled"] = true,
                ["tab_id"] = 9,
                ["account_id"] = SelfUserId,
            }), CancellationToken.None);
            var root = JsonDocument.Parse(json).RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean(), json);
            Assert.Equal("pending_confirmation", root.GetProperty("status").GetString());
            Assert.Equal("public_like_collect", root.GetProperty("confirmation_kind").GetString());
            Assert.False(root.GetProperty("editable_text").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("confirmation_token").GetString()));
            Assert.Empty(exec.Actions);
            Assert.Empty(exec.Observations);
        }
    }

    [Fact]
    public async Task Ticket_executor_consumes_once_cancels_and_rejects_expired_tickets()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var (tools, exec, fixture, _, getLiked) = CreateToolHarness(clock: () => now);
        using (fixture)
        {
            var json = await tools.ExecuteAsync(new ModelToolCall("l2", "set_note_like", new JsonObject { ["note_id"] = NoteId, ["tab_id"] = 9, ["account_id"] = SelfUserId }), CancellationToken.None);
            var token = JsonDocument.Parse(json).RootElement.GetProperty("confirmation_token").GetString()!;

            var tickets = new PublicEngagementTickets(fixture.Store, () => now);
            Assert.NotNull(tickets.Peek(token));
            Assert.NotNull(tickets.Peek(token)); // 非消费查询可以重复读

            var registry = PlatformCatalog.CreateRegistry();
            var limiter = new PublicInteractionRateLimiter(fixture.Store);
            var executor = new PublicActionTicketExecutor(fixture.Store, registry, exec, new SemaphoreSlim(1, 1), limiter, () => now, (_, _) => Task.CompletedTask);

            var r1 = await executor.ExecuteTicketAsync(token);
            Assert.True(r1.Ok, $"{r1.Code}: {r1.Message}");
            Assert.True(getLiked());
            Assert.Single(exec.Actions);

            // 同一票据第二次执行必拒绝且不再点浏览器
            var r2 = await executor.ExecuteTicketAsync(token);
            Assert.False(r2.Ok);
            Assert.Equal("token_invalid", r2.Code);
            Assert.Single(exec.Actions);

            // 取消票据后不可执行
            var t2Json = await tools.ExecuteAsync(new ModelToolCall("l3", "set_note_like", new JsonObject { ["note_id"] = NoteId, ["enabled"] = false }), CancellationToken.None);
            var token2 = JsonDocument.Parse(t2Json).RootElement.GetProperty("confirmation_token").GetString()!;
            executor.CancelTicket(token2);
            var r3 = await executor.ExecuteTicketAsync(token2);
            Assert.False(r3.Ok);
            Assert.Single(exec.Actions);

            // 过期票据拒绝
            var t3Json = await tools.ExecuteAsync(new ModelToolCall("l4", "set_note_like", new JsonObject { ["note_id"] = NoteId }), CancellationToken.None);
            var token3 = JsonDocument.Parse(t3Json).RootElement.GetProperty("confirmation_token").GetString()!;
            now = now.AddMinutes(11);
            var r4 = await executor.ExecuteTicketAsync(token3);
            Assert.False(r4.Ok);
            Assert.Equal("token_invalid", r4.Code);
            Assert.Single(exec.Actions);
        }
    }

    [Fact]
    public async Task Auto_confirm_setting_executes_directly_with_guards()
    {
        var (tools, exec, fixture, _, getLiked) = CreateToolHarness(autoConfirm: () => true);
        using (fixture)
        {
            var json = await tools.ExecuteAsync(new ModelToolCall("a1", "set_note_like", new JsonObject { ["note_id"] = NoteId, ["enabled"] = true }), CancellationToken.None);
            var root = JsonDocument.Parse(json).RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean(), json);
            Assert.Equal("changed", root.GetProperty("status").GetString());
            Assert.True(getLiked());
            Assert.Single(exec.Actions);

            // 已是目标态 -> 幂等不再点击
            var json2 = await tools.ExecuteAsync(new ModelToolCall("a2", "set_note_like", new JsonObject { ["note_id"] = NoteId, ["enabled"] = true }), CancellationToken.None);
            Assert.Equal("already_satisfied", JsonDocument.Parse(json2).RootElement.GetProperty("status").GetString());
            Assert.Single(exec.Actions);
        }
    }

    [Fact]
    public async Task CreativeAgent_emits_PublicActionPrepared_for_pending_engagement_without_browser_writes()
    {
        var fixture = new TestStore();
        using (fixture)
        {
            var registry = PlatformCatalog.CreateRegistry();
            var exec = new FakeEffectExecutor();
            var model = new FakeChatModel(
                [new ToolCallDelta(new ModelToolCall("c1", "set_note_like", new JsonObject { ["note_id"] = NoteId }))],
                [new TextDelta("我已生成点赞确认卡，请你在界面确认。")]);
            var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load(), registry, null, exec, new SemaphoreSlim(1, 1));

            var events = new List<AgentEvent>();
            await agent.SendAsync(new AgentRequest(null, "帮我给这篇笔记点赞", [], []), e => { events.Add(e); return Task.CompletedTask; }, CancellationToken.None);

            var cardEvent = events.FirstOrDefault(e => e.Type == AgentEventType.PublicActionPrepared);
            Assert.NotNull(cardEvent);
            Assert.NotNull(cardEvent.PublicCard);
            Assert.Equal("public_like_collect", cardEvent.PublicCard!.Kind);
            Assert.False(cardEvent.PublicCard.EditableText);
            Assert.Equal(NoteId, cardEvent.PublicCard.TargetSummary.Contains(NoteId) ? NoteId : "");
            Assert.Empty(exec.Actions);
            Assert.Empty(exec.Observations);
        }
    }
}
