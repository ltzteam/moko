using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuManagedNotesAndCancelTests
{
    private const string IdA = "66aa0000000000000000000a";
    private const string IdB = "66bb0000000000000000000b";

    [Fact]
    public async Task Read_managed_notes_tool_parses_status_reject_reason_and_schedule_read_only()
    {
        using var fixture = new TestStore();
        var registry = new PlatformRegistry([new XiaohongshuAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var page = new Observation { Url = XiaohongshuNoteLookup.NoteManagementUrl, TabId = 7 };
        page.Elements.Add(Row("第一篇笔记\n已发布", IdA));
        page.Elements.Add(Row("第二篇笔记\n未通过原因：包含敏感词营销\n审核未通过", IdB));
        page.Elements.Add(Row("第三篇笔记\n定时发布 2026-12-30 20:00\n定时中", "66cc0000000000000000000c"));
        transport.NextObservation = page;
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1));
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("t").Id, new HashSet<Guid>(), registry, service);

        Assert.Contains(tools.ToolDefinitions, d => d.Name == "read_managed_notes");
        var rejectedJson = await tools.ExecuteAsync(new ModelToolCall("m1", "read_managed_notes", new JsonObject { ["status_filter"] = "rejected", ["tab_id"] = 7 }), CancellationToken.None);
        var rejectedItems = JsonDocument.Parse(rejectedJson).RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(rejectedItems);
        Assert.Equal(IdB, rejectedItems[0].GetProperty("note_id").GetString());
        Assert.Contains("敏感词营销", rejectedItems[0].GetProperty("reject_reason").GetString()!);

        var schedJson = await tools.ExecuteAsync(new ModelToolCall("m2", "read_managed_notes", new JsonObject { ["status_filter"] = "scheduled" }), CancellationToken.None);
        var schedItems = JsonDocument.Parse(schedJson).RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(schedItems);
        Assert.Equal("2026-12-30 20:00", schedItems[0].GetProperty("schedule_time").GetString());

        Assert.All(transport.CommandLog, c => Assert.Equal("observe", c));
        Assert.Empty(transport.Invocations);
    }

    [Fact]
    public void Backfill_match_carries_reject_reason()
    {
        var page = new Observation
        {
            Url = XiaohongshuNoteLookup.NoteManagementUrl,
            Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"r1\"}" },
        };
        page.Elements.Add(Row("被驳回笔记\n未通过原因：图片含二维码\n审核未通过", IdA));
        IPlatformPostPublishReader reader = new XiaohongshuAdapter();
        var match = reader.FindUniqueNoteMatch(page, "user-1", "被驳回笔记", "");
        Assert.NotNull(match);
        Assert.Equal("rejected", match!.StatusCode);
        Assert.Contains("二维码", match.RejectReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancel_schedule_happy_path_only_touches_target_row_and_token_is_single_use()
    {
        var adapter = new XiaohongshuAdapter();
        var selectors = ((IPlatformSelectorSource)adapter).Selectors;
        var clockNow = DateTimeOffset.UtcNow;
        var manager = new ScheduledNoteManager(selectors, () => clockNow);
        var ticket = manager.CreateCancelTicket(new CancelScheduleSnapshot(IdB, "定时笔记B", "user-1", "2026-12-30 20:00"));

        var exec = new CancelBrowserSimulator();
        var r1 = await manager.CancelScheduledNoteAsync(ticket.Token, exec, CancellationToken.None);
        Assert.True(r1.Ok, $"{r1.Code}: {r1.Message}");
        Assert.Equal(["idB"], exec.CancelRowIdsClicked);
        Assert.Equal(1, exec.ConfirmClicks);
        Assert.DoesNotContain(exec.Actions, a => a.Committing);

        // 同一 token 第二次执行必须被拒绝且零新点击
        var beforeActions = exec.Actions.Count;
        var r2 = await manager.CancelScheduledNoteAsync(ticket.Token, exec, CancellationToken.None);
        Assert.False(r2.Ok);
        Assert.Equal(beforeActions, exec.Actions.Count);
    }

    [Fact]
    public async Task Cancel_schedule_rejects_expired_account_mismatch_and_dialog_mismatch()
    {
        var adapter = new XiaohongshuAdapter();
        var selectors = ((IPlatformSelectorSource)adapter).Selectors;
        var now = DateTimeOffset.UtcNow;
        var manager = new ScheduledNoteManager(selectors, () => now);

        var t1 = manager.CreateCancelTicket(new CancelScheduleSnapshot(IdB, "定时笔记B", "user-1", "2026-12-30 20:00"));
        now = now.AddMinutes(10);
        var expiredExec = new CancelBrowserSimulator();
        var expired = await manager.CancelScheduledNoteAsync(t1.Token, expiredExec, CancellationToken.None);
        Assert.False(expired.Ok);
        Assert.Equal("token_expired", expired.Code);
        Assert.Empty(expiredExec.Actions);

        now = DateTimeOffset.UtcNow;
        var manager2 = new ScheduledNoteManager(selectors, () => now);
        var t2 = manager2.CreateCancelTicket(new CancelScheduleSnapshot(IdB, "定时笔记B", "user-1", "2026-12-30 20:00"));
        var wrongAccountExec = new CancelBrowserSimulator(accountId: "user-2");
        var wrongAccount = await manager2.CancelScheduledNoteAsync(t2.Token, wrongAccountExec, CancellationToken.None);
        Assert.False(wrongAccount.Ok);
        Assert.DoesNotContain(wrongAccountExec.Actions, a => a.Kind == ActionType.Click);

        var t3 = manager2.CreateCancelTicket(new CancelScheduleSnapshot(IdB, "定时笔记B", "user-1", "2026-12-30 20:00"));
        var wrongDialogExec = new CancelBrowserSimulator(dialogTitleMismatch: true);
        var wrongDialog = await manager2.CancelScheduledNoteAsync(t3.Token, wrongDialogExec, CancellationToken.None);
        Assert.False(wrongDialog.Ok);
        Assert.Equal(0, wrongDialogExec.ConfirmClicks);
        Assert.NotEmpty(wrongDialogExec.Actions); // 只点了取消入口，绝未点确认
    }

    [Fact]
    public void Model_tools_never_expose_cancel_or_destructive_comment_actions()
    {
        using var fixture = new TestStore();
        var registry = new PlatformRegistry([new XiaohongshuAdapter()]);
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("m").Id, new HashSet<Guid>(), registry);
        Assert.DoesNotContain(tools.ToolDefinitions, d =>
        {
            var n = d.Name.ToLowerInvariant();
            return n.Contains("cancel") || n.Contains("delete") || n.Contains("reply_comment") || n.Contains("publish_now");
        });
    }

    private static ElementSnapshot Row(string text, string noteId) => new()
    {
        Key = "xhs.note_row",
        Text = text,
        Visible = true,
        Enabled = true,
        Safe = true,
        Attributes = { ["href"] = $"https://www.xiaohongshu.com/explore/{noteId}" },
    };

    private sealed class CancelBrowserSimulator(string accountId = "user-1", bool dialogTitleMismatch = false) : IEffectExecutor
    {
        private bool _onManagePage;
        private bool _dialogOpen;
        private bool _bCancelled;

        public List<string> CancelRowIdsClicked { get; } = [];
        public int ConfirmClicks { get; private set; }
        public List<BrowserAction> Actions { get; } = [];

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var page = new Observation
            {
                Url = _onManagePage ? XiaohongshuNoteLookup.NoteManagementUrl : "https://creator.xiaohongshu.com/",
                TabId = 91,
                Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = $"{{\"userId\":\"{accountId}\",\"redId\":\"red-1\"}}" },
            };
            // 两行，每行各带一个自己的取消按钮（用 Y 坐标或 data-note-id 区分行归属）
            page.Elements.Add(new ElementSnapshot { Key = "xhs.note_row", Text = "定时笔记A\n定时发布 2026-12-30 19:00\n定时中", Bounds = new Rect(0, 100, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-note-id"] = IdA } });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.cancel_schedule_button", Text = "取消定时", Bounds = new Rect(500, 110, 80, 30), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-note-id"] = IdA } });

            if (!_bCancelled)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.note_row", Text = "定时笔记B\n定时发布 2026-12-30 20:00\n定时中", Bounds = new Rect(0, 200, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-note-id"] = IdB } });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.cancel_schedule_button", Text = "取消定时", Bounds = new Rect(500, 210, 80, 30), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-note-id"] = IdB } });
            }
            else
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.note_row", Text = "定时笔记B\n已取消定时\n已发布", Bounds = new Rect(0, 200, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-note-id"] = IdB } });
            }

            if (_dialogOpen)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.confirm_dialog", Text = dialogTitleMismatch ? "确认取消「另一篇笔记」的定时发布吗？" : "确认取消「定时笔记B」的定时发布吗？", Visible = true, Enabled = true, Safe = true });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.confirm_dialog_button", Role = "button", Text = "确认", Visible = true, Enabled = true, Safe = true });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.Navigate) { _onManagePage = true; return Task.CompletedTask; }
            if (action.Kind != ActionType.Click || action.Target is null) return Task.CompletedTask;
            var parts = action.Target.Split('#');
            var el = parts.Length == 2 && int.TryParse(parts[1], out var idx) ? observation.Elements.ElementAtOrDefault(idx) : observation.Elements.FirstOrDefault(e => e.Key == action.Target);
            if (el?.Key == "xhs.cancel_schedule_button")
            {
                var noteId = el.Attributes.GetValueOrDefault("data-note-id") ?? "unknown";
                CancelRowIdsClicked.Add(noteId == IdA ? "idA" : noteId == IdB ? "idB" : noteId);
                _dialogOpen = true;
            }
            else if (el?.Key == "xhs.confirm_dialog_button")
            {
                ConfirmClicks++;
                _dialogOpen = false;
                if (!dialogTitleMismatch) _bCancelled = true;
            }
            return Task.CompletedTask;
        }
    }
}
