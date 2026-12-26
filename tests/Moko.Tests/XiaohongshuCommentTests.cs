using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuCommentTests
{
    [Fact]
    public async Task Read_comments_tool_reads_only_parses_and_saves_snapshot_and_stops_on_login()
    {
        using var fixture = new TestStore();
        var registry = new PlatformRegistry([new XiaohongshuAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        transport.NextObservation = CommentPage();
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1));
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("评论").Id, new HashSet<Guid>(), registry, service);

        Assert.Contains(tools.ToolDefinitions, d => d.Name == "read_note_comments");
        var json = await tools.ExecuteAsync(new ModelToolCall("r1", "read_note_comments", new JsonObject { ["note_id"] = "note-123", ["tab_id"] = 8 }), CancellationToken.None);
        var root = JsonDocument.Parse(json).RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        var items = root.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Contains(items, i => i.GetProperty("comment_id").GetString() == "c2" && (i.GetProperty("text").GetString() ?? "").Contains("封面好看"));

        var saved = fixture.Store.GetLatestNoteComments("xiaohongshu", "note-123");
        Assert.Equal(2, saved.Count);
        Assert.All(transport.CommandLog, c => Assert.Equal("observe", c));
        Assert.Empty(transport.Invocations);

        // 登录守卫页：停止并返回 login_required，不覆盖旧快照
        transport.NextObservation = CommentPage() with { Url = "https://creator.xiaohongshu.com/login" };
        var blockedJson = await tools.ExecuteAsync(new ModelToolCall("r2", "read_note_comments", new JsonObject { ["note_id"] = "note-123" }), CancellationToken.None);
        var blockedRoot = JsonDocument.Parse(blockedJson).RootElement;
        Assert.False(blockedRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("login_required", blockedRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(2, fixture.Store.GetLatestNoteComments("xiaohongshu", "note-123").Count);
    }

    [Fact]
    public async Task Reply_happy_path_verifies_input_before_single_submit_and_token_single_use()
    {
        var selectors = ((IPlatformSelectorSource)new XiaohongshuAdapter()).Selectors;
        var now = DateTimeOffset.UtcNow;
        var manager = new NoteCommentManager(selectors, () => now);
        var ticket = manager.CreateReplyTicket(new ReplyCommentSnapshot("note-123", "c2", "读者小王", "感谢喜欢！", "user-1"));

        var exec = new ReplySimulator();
        var r1 = await manager.ReplyToCommentAsync(ticket.Token, exec, CancellationToken.None);
        Assert.True(r1.Ok, $"{r1.Code}: {r1.Message}");
        Assert.True(exec.SubmitClicks == 1, "即使提交后按钮仍可见也绝不能重复点击提交");

        var pasteIdx = exec.Actions.FindLastIndex(a => a.Kind == ActionType.PasteText && a.Target != null && a.Target.Contains("comment_reply_input"));
        var submitIdx = exec.Actions.FindIndex(a => a.Kind == ActionType.Click && a.Target != null && a.Target.Contains("comment_reply_submit"));
        Assert.True(pasteIdx >= 0 && submitIdx > pasteIdx, "必须先回读确认输入框内容，再点击提交");
        Assert.DoesNotContain(exec.Actions, a => a.Committing);

        var before = exec.Actions.Count;
        var r2 = await manager.ReplyToCommentAsync(ticket.Token, exec, CancellationToken.None);
        Assert.False(r2.Ok);
        Assert.Equal(before, exec.Actions.Count);
    }

    [Fact]
    public async Task Reply_rejects_expired_token_wrong_account_and_broken_input_readback()
    {
        var selectors = ((IPlatformSelectorSource)new XiaohongshuAdapter()).Selectors;
        var now = DateTimeOffset.UtcNow;
        var manager = new NoteCommentManager(selectors, () => now);

        var tExpired = manager.CreateReplyTicket(new ReplyCommentSnapshot("note-123", "c2", "读者小王", "好文", "user-1"));
        now = now.AddMinutes(6);
        var expExec = new ReplySimulator();
        var expResult = await manager.ReplyToCommentAsync(tExpired.Token, expExec, CancellationToken.None);
        Assert.False(expResult.Ok);
        Assert.Equal("token_expired", expResult.Code);
        Assert.Empty(expExec.Actions);

        now = DateTimeOffset.UtcNow;
        var manager2 = new NoteCommentManager(selectors, () => now);
        var tAccount = manager2.CreateReplyTicket(new ReplyCommentSnapshot("note-123", "c2", "读者小王", "好文", "user-1"));
        var accExec = new ReplySimulator(accountId: "user-other");
        var accResult = await manager2.ReplyToCommentAsync(tAccount.Token, accExec, CancellationToken.None);
        Assert.False(accResult.Ok);
        Assert.Equal("target_mismatch", accResult.Code);
        Assert.Equal(0, accExec.SubmitClicks);

        var tBadInput = manager2.CreateReplyTicket(new ReplyCommentSnapshot("note-123", "c2", "读者小王", "好文", "user-1"));
        var badInputExec = new ReplySimulator(inputIgnoresPaste: true);
        var badResult = await manager2.ReplyToCommentAsync(tBadInput.Token, badInputExec, CancellationToken.None);
        Assert.False(badResult.Ok);
        Assert.Equal(0, badInputExec.SubmitClicks);
    }

    [Fact]
    public async Task Moderation_defaults_to_human_and_prepare_reply_tool_never_touches_browser()
    {
        var selectors = ((IPlatformSelectorSource)new XiaohongshuAdapter()).Selectors;
        var manager = new NoteCommentManager(selectors);
        var mod = await manager.ModerateCommentAsync("delete", "c1", new NeverCalledExecutor(), CancellationToken.None);
        Assert.False(mod.Ok);
        Assert.Equal("needs_human", mod.Code);

        using var fixture = new TestStore();
        var registry = new PlatformRegistry([new XiaohongshuAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1));
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("t").Id, new HashSet<Guid>(), registry, service);

        Assert.DoesNotContain(tools.ToolDefinitions, d =>
        {
            var n = d.Name.ToLowerInvariant();
            return n.Contains("delete_comment") || n.Contains("pin_comment") || n.Contains("execute_reply") || n.Contains("send_comment");
        });
        var prepJson = await tools.ExecuteAsync(new ModelToolCall("p1", "prepare_comment_reply", new JsonObject
        {
            ["note_id"] = "note-123",
            ["comment_id"] = "c2",
            ["comment_author"] = "读者小王",
            ["reply_text"] = "谢谢支持",
            ["account_id"] = "user-1",
        }), CancellationToken.None);
        var root = JsonDocument.Parse(prepJson).RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("confirmation_token").GetString()));
        Assert.True(root.GetProperty("requires_human_confirmation").GetBoolean());
        Assert.Empty(transport.CommandLog);
        Assert.Empty(transport.Invocations);
    }

    private static Observation CommentPage() => new()
    {
        Url = "https://creator.xiaohongshu.com/comment-manage?note_id=note-123",
        TabId = 8,
        Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" },
        Elements =
        [
            new ElementSnapshot { Key = "xhs.comment_row", Text = "读者小张\n讲得很清楚\n2 赞", Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c1", ["data-author"] = "读者小张" } },
            new ElementSnapshot { Key = "xhs.comment_row", Text = "读者小王\n封面好看\n5 赞", Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2", ["data-author"] = "读者小王" } },
        ],
    };

    private sealed class ReplySimulator(string accountId = "user-1", bool inputIgnoresPaste = false) : IEffectExecutor
    {
        private bool _replyBoxOpenForC2;
        private string _inputValue = "";
        private bool _posted;

        public int SubmitClicks { get; private set; }
        public List<BrowserAction> Actions { get; } = [];

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var page = new Observation
            {
                Url = "https://creator.xiaohongshu.com/comment-manage?note_id=note-123",
                TabId = 33,
                Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = $"{{\"userId\":\"{accountId}\",\"redId\":\"red-1\"}}" },
                Elements =
                [
                    new ElementSnapshot { Key = "xhs.comment_row", Text = "读者小张\n讲得很清楚", Bounds = new Rect(0, 100, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c1", ["data-author"] = "读者小张" } },
                    new ElementSnapshot { Key = "xhs.comment_row", Text = _posted ? "读者小王\n封面好看\n我的回复：感谢喜欢！" : "读者小王\n封面好看", Bounds = new Rect(0, 200, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2", ["data-author"] = "读者小王" } },
                    new ElementSnapshot { Key = "xhs.comment_reply_trigger", Text = "回复", Bounds = new Rect(520, 110, 60, 24), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c1" } },
                    new ElementSnapshot { Key = "xhs.comment_reply_trigger", Text = "回复", Bounds = new Rect(520, 210, 60, 24), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2" } },
                ],
            };
            if (_replyBoxOpenForC2)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_reply_input", Value = _inputValue, Bounds = new Rect(100, 265, 300, 40), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2" } });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_reply_submit", Role = "button", Text = "发送", Bounds = new Rect(420, 265, 60, 32), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2" } });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.PasteText && action.Target is not null && action.Target.Contains("comment_reply_input") && !inputIgnoresPaste)
                _inputValue = action.Text ?? "";
            if (action.Kind == ActionType.Click && action.Target is { } t)
            {
                var parts = t.Split('#');
                var el = parts.Length == 2 && int.TryParse(parts[1], out var idx) ? observation.Elements.ElementAtOrDefault(idx) : observation.Elements.FirstOrDefault(e => e.Key == t);
                if (el?.Key == "xhs.comment_reply_trigger" && el.Attributes.GetValueOrDefault("data-comment-id") == "c2") _replyBoxOpenForC2 = true;
                if (el?.Key == "xhs.comment_reply_submit") { SubmitClicks++; _posted = true; }
            }
            return Task.CompletedTask;
        }
    }

    private sealed class NeverCalledExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new InvalidOperationException("不应调用浏览器");
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new InvalidOperationException("不应点击");
    }
}
