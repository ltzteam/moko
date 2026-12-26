using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuNoteMetricsTests
{
    private const string NoteId = "66ab12cd34ef567890123456";

    [Fact]
    public void Parser_handles_commas_units_percent_and_dash_null()
    {
        Assert.Equal(1234, NoteMetricsParser.ParseNumber("1,234")!.Value);
        Assert.Equal(15000, NoteMetricsParser.ParseNumber("1.5万")!.Value);
        Assert.Equal(230000000, NoteMetricsParser.ParseNumber("2.3亿")!.Value);
        Assert.Null(NoteMetricsParser.ParseNumber("-"));
        Assert.Null(NoteMetricsParser.ParseNumber(""));
        Assert.Equal(45.2, NoteMetricsParser.ParsePercent("45.2%")!.Value, 0.001);
        Assert.Null(NoteMetricsParser.ParsePercent("-"));

        var obs = new Observation
        {
            Elements =
            [
                new ElementSnapshot
                {
                    Key = "xhs.analytics_row", Text = "观看: 1.2万\n点赞: 340\n收藏: 45\n评论: 12\n分享: -\n完播率: 38.5%", Safe = true,
                    Attributes = { ["data-note-id"] = NoteId },
                },
            ],
        };
        var rows = NoteMetricsParser.ParseElements(obs);
        Assert.Single(rows);
        var r = rows[0];
        Assert.Equal(NoteId, r.NoteId);
        Assert.Equal(12000, r.Views);
        Assert.Equal(340, r.Likes);
        Assert.Equal(45, r.Collects);
        Assert.Equal(12, r.Comments);
        Assert.Null(r.Shares);
        Assert.Equal(38.5, r.CompletionRate!.Value, 0.001);
    }

    [Fact]
    public void Sensing_analytics_page_and_empty_rows_are_not_broken_selectors()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        var url = "https://creator.xiaohongshu.com/statistics/data-analysis";
        var emptyObs = new Observation { Url = url };
        var state = PageStateEvaluator.Evaluate(profile, url, emptyObs, null);
        Assert.Equal("data_analytics", state.Id);
        var feature = profile.Features.Single(f => f.Id == "analytics.note");
        var probe = FeatureTruthEvaluator.Evaluate(feature, profile, state, emptyObs, null, null);
        Assert.Equal("not_triggered", probe.ReasonCode);

        var withRow = new Observation { Url = url, Elements = [new ElementSnapshot { Key = "xhs.analytics_row", Text = "观看: 100", Safe = true }] };
        Assert.Equal("ready", FeatureTruthEvaluator.Evaluate(feature, profile, state, withRow, null, null).Availability);
    }

    [Fact]
    public void Store_saves_snapshots_linked_to_draft_without_revision_pollution_or_overwrite()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("数据回流");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], []), PlatformIds.Xiaohongshu);
        var batch = fixture.Store.PrepareBatch(draft.CreationId, [draft.Id]);
        var conf = batch.Confirmations.Single();
        var task = fixture.Store.ConfirmBatchPublish(batch.Batch.Id, [conf.Id]).Single();
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Submitted, "{}", "ok", true, [], $"https://www.xiaohongshu.com/explore/{NoteId}", NoteId));
        var publishedDraft = fixture.Store.GetDraft(draft.Id)!;
        var latestRevBefore = fixture.Store.GetLatestTrackedRevision(draft.Id);

        var t1 = DateTimeOffset.UtcNow.AddHours(-2);
        var t2 = DateTimeOffset.UtcNow;
        fixture.Store.SaveNoteMetricsSnapshots([
            new NoteMetricsSnapshot(Guid.NewGuid(), "xiaohongshu", NoteId, "user-1", null, null, t1, 100, 50, 5, 2, 1, 0, 0, 30.0),
            new NoteMetricsSnapshot(Guid.NewGuid(), "xiaohongshu", NoteId, "user-1", null, null, t2, 200, 90, 12, 4, 2, 1, 1, 35.0),
        ]);

        var list = fixture.Store.ListNoteMetricsSnapshots("xiaohongshu", draftId: draft.Id, since: t1.AddMinutes(-1));
        Assert.Equal(2, list.Count);
        Assert.All(list, s =>
        {
            Assert.Equal(draft.Id, s.DraftId);
            Assert.Equal(draft.CreationId, s.CreationId);
        });
        Assert.Equal(100, list.OrderBy(s => s.CapturedAt).First().Views is null ? 0 : list.OrderBy(s => s.CapturedAt).First().Impressions);

        // 草稿 Revision 与最近版本记录完全未变
        Assert.Equal(publishedDraft.Revision, fixture.Store.GetDraft(draft.Id)!.Revision);
        Assert.Equal(latestRevBefore?.ResultRevision, fixture.Store.GetLatestTrackedRevision(draft.Id)?.ResultRevision);

        // 其他账号查询隔离（指定其他 accountId 不返回本账号数据）
        Assert.Empty(fixture.Store.ListNoteMetricsSnapshots("xiaohongshu", accountId: "another-account"));
    }

    [Fact]
    public async Task Model_tool_captures_via_readonly_and_queries_from_sqlite_with_guard_stop()
    {
        using var fixture = new TestStore();
        var registry = new PlatformRegistry([new XiaohongshuAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var analyticsUrl = "https://creator.xiaohongshu.com/statistics/data-analysis";
        var page = new Observation
        {
            Url = analyticsUrl,
            Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" },
            Elements = [new ElementSnapshot
            {
                Key = "xhs.analytics_row",
                Text = "观看: 500\n点赞: 20\n完播率: 40%",
                Safe = true,
                Attributes = { ["data-note-id"] = NoteId },
            }],
        };
        transport.NextObservation = page;
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1));
        var session = fixture.Store.CreateSession("AI复盘");
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), registry, service);

        Assert.Contains(tools.ToolDefinitions, d => d.Name == "read_note_metrics");
        var capJson = await tools.ExecuteAsync(new ModelToolCall("c1", "read_note_metrics", new JsonObject { ["capture"] = true }), CancellationToken.None);
        Assert.True(JsonDocument.Parse(capJson).RootElement.GetProperty("ok").GetBoolean());
        Assert.All(transport.CommandLog, c => Assert.Equal("observe", c));

        // 强制浏览器报错：非 capture 查询仍从 SQLite 读到数据
        transport.OnObserveError = new Exception("browser offline");
        var queryJson = await tools.ExecuteAsync(new ModelToolCall("q1", "read_note_metrics", new JsonObject { ["capture"] = false }), CancellationToken.None);
        var root = JsonDocument.Parse(queryJson).RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        var items = root.GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(items);
        Assert.Equal(500, items[0].GetProperty("views").GetDouble());
        Assert.True(items[0].TryGetProperty("captured_at", out _));

        // 登录守卫页：capture 返回明确 login_required 错误，不写脏快照
        var beforeCount = fixture.Store.ListNoteMetricsSnapshots("xiaohongshu").Count;
        transport.OnObserveError = null;
        transport.NextObservation = page with { Url = "https://creator.xiaohongshu.com/login" };
        var guardJson = await tools.ExecuteAsync(new ModelToolCall("g1", "read_note_metrics", new JsonObject { ["capture"] = true }), CancellationToken.None);
        var guardRoot = JsonDocument.Parse(guardJson).RootElement;
        Assert.False(guardRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("login_required", guardRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(beforeCount, fixture.Store.ListNoteMetricsSnapshots("xiaohongshu").Count);
    }
}
