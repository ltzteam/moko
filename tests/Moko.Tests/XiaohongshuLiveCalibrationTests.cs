using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Moko.Application;
using Moko.Application.DevProbe;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuLiveCalibrationTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Makefile"))) return dir.FullName;
            dir = dir.Parent!;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }

    private static Task<PlatformScenarioSample> LoadLiveSampleAsync(string name) =>
        PlatformScenarioSample.LoadAsync(Path.Combine(RepoRoot(), "fixtures", "captures", "xiaohongshu", name + ".json"));

    private static ElementSnapshot El(string key, string? text = null, string? value = null, string cls = "", bool visible = true) => new()
    {
        Key = key,
        Text = text,
        Value = value,
        Role = cls.Contains("switch") ? "switch" : "textbox",
        Visible = visible,
        Enabled = true,
        Safe = true,
        Bounds = new Rect(100, 200, 200, 30),
        Attributes = { ["class"] = cls },
    };

    [Fact]
    public async Task Live_note_manager_sample_yields_note_ids_urls_titles_and_published_status()
    {
        var sample = await LoadLiveSampleAsync("live_note_manager");
        var rows = NoteManagementParser.ParseRows(sample.Observation);
        Assert.True(rows.Count >= 1);
        Assert.All(rows, r =>
        {
            Assert.NotNull(r.NoteId);
            Assert.Matches(@"^[0-9a-f]{24}$", r.NoteId!);
            Assert.Equal($"https://www.xiaohongshu.com/explore/{r.NoteId}", r.Url);
            Assert.False(string.IsNullOrWhiteSpace(r.Title));
            Assert.NotEqual("置顶", r.Title);
        });
        Assert.Contains(rows, r => r.StatusCode == "published");

        var match = XiaohongshuNoteLookup.FindUniqueNoteMatch(sample.Observation, null, rows[0].Title, "");
        Assert.NotNull(match);
        Assert.Equal(rows[0].NoteId, match!.NoteId);
    }

    [Fact]
    public async Task Live_comment_sample_parses_author_and_body_without_time_or_location_leak()
    {
        var sample = await LoadLiveSampleAsync("live_comment_manager");
        var items = NoteCommentParser.Parse(sample.Observation);
        Assert.NotEmpty(items);
        Assert.Equal(items.Count, items.Select(i => i.CommentId).Distinct().Count());
        Assert.All(items, i =>
        {
            Assert.False(string.IsNullOrWhiteSpace(i.CommentId));
            Assert.False(string.IsNullOrWhiteSpace(i.Author));
            Assert.False(string.IsNullOrWhiteSpace(i.Text));
            Assert.DoesNotMatch(@"\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}", i.Text);
        });
    }

    [Fact]
    public async Task Live_analytics_sample_maps_real_tab_separated_columns_to_correct_metrics()
    {
        var sample = await LoadLiveSampleAsync("live_data_analytics");
        var metrics = NoteMetricsParser.ParseElements(sample.Observation);
        Assert.NotEmpty(metrics);
        Assert.All(metrics, m =>
        {
            Assert.NotNull(m.Impressions);
            Assert.NotNull(m.Views);
            Assert.False(string.IsNullOrWhiteSpace(m.Title));
        });

        var firstNode = sample.Observation.Elements.First(e => e.Key == "xhs.analytics_row" && e.Safe);
        var raw = string.IsNullOrEmpty(firstNode.Value) ? firstNode.Text! : firstNode.Value;
        var cells = raw.Split('\t').Select(c => c.Trim()).ToArray();
        Assert.True(cells.Length >= 9);
        Assert.Equal(NoteMetricsParser.ParseNumber(cells[1]), metrics[0].Impressions);
        Assert.Equal(NoteMetricsParser.ParseNumber(cells[2]), metrics[0].Views);
        Assert.Equal(NoteMetricsParser.ParseNumber(cells[4]), metrics[0].Likes);
        Assert.Equal(NoteMetricsParser.ParseNumber(cells[6]), metrics[0].Collects);
        Assert.Equal(NoteMetricsParser.ParseNumber(cells[5]), metrics[0].Comments);
        Assert.Equal(NoteMetricsParser.ParseNumber(cells[8]), metrics[0].Shares);
        Assert.Equal(NoteMetricsParser.ParseNumber(cells[7]), metrics[0].Follows);
    }

    [Fact]
    public async Task Live_inspiration_sample_separates_topic_name_and_heat_value()
    {
        var sample = await LoadLiveSampleAsync("live_topic_inspiration");
        var entries = TopicHeatParser.ParseElements(sample.Observation, "xhs.inspiration_item");
        Assert.NotEmpty(entries);
        Assert.All(entries, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Name));
            Assert.DoesNotContain("人参与", e.Name, StringComparison.Ordinal);
            Assert.DoesNotContain("次浏览", e.Name, StringComparison.Ordinal);
            Assert.True(e.HeatValue is > 0);
        });
    }

    [Fact]
    public void Schedule_switch_simulator_unchecked_class_is_off_and_checked_class_is_on()
    {
        var adapter = new XiaohongshuAdapter();
        var draft = new PublishDraft("d1", "xiaohongshu", 1, 1, "标题", "正文", ["/tmp/a.jpg"], [], new JsonObject());
        var state = adapter.InitialState(draft) with { Step = "schedule" };
        state.Data["schedule_display"] = "2026-12-30 20:00";

        var offObs = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            Elements = [El("xhs.schedule_switch", cls: "d-switch-simulator hover unchecked --color-bg-fill")],
        };
        var offDecision = adapter.Next(state, offObs);
        Assert.Equal(DecisionType.Act, offDecision.Type);
        Assert.Equal(ActionType.Click, offDecision.Action!.Kind);
        Assert.Equal("xhs.schedule_switch", offDecision.Action.Target);

        var onObs = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            Elements =
            [
                El("xhs.schedule_switch", cls: "d-switch-simulator hover checked --color-bg-primary"),
                El("xhs.schedule_input", value: "2026-12-30 20:00"),
            ],
        };
        onObs.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.publish_host",
            Text = "",
            Visible = true,
            Enabled = true,
            Safe = true,
            Attributes = { ["submit-text"] = "定时发布" },
        });
        var onDecision = adapter.Next(state, onObs);
        Assert.Equal("review", onDecision.State.Step);
    }

    [Fact]
    public void Save_draft_closed_shadow_host_clicks_without_commit_and_accepts_saves_success_toast()
    {
        var adapter = new XiaohongshuAdapter();
        var draft = new PublishDraft("d1", "xiaohongshu", 1, 1, "草稿标题", "草稿正文", ["/tmp/a.jpg"], [],
            new JsonObject { ["platform_draft_mode"] = "save_only" });
        var state = adapter.InitialState(draft) with { Step = "review" };

        var host = new ElementSnapshot
        {
            Key = "xhs.save_draft",
            Role = null,
            Visible = true,
            Enabled = true,
            Safe = true,
            Bounds = new Rect(366, 694, 680, 90),
            Attributes = { ["is-save-draft"] = "true", ["save-text"] = "暂存离开", ["save-disabled"] = "false" },
        };
        var obs = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            Elements =
            [
                El("xhs.title", value: "草稿标题"),
                El("xhs.body", value: "草稿正文"),
                new ElementSnapshot { Key = "xhs.preview", Text = "", Visible = true, Enabled = true, Safe = true },
                host,
            ],
        };
        var decision = adapter.Next(state, obs);
        Assert.True(decision.Type == DecisionType.Act, decision.Message);
        Assert.Equal(ActionType.Click, decision.Action!.Kind);
        Assert.Equal("xhs.save_draft", decision.Action.Target);
        Assert.False(decision.Action.Committing);

        var afterObs = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            Elements = [new ElementSnapshot { Key = "xhs.draft_saved", Text = "保存成功", Visible = true, Enabled = true, Safe = true }],
        };
        var confirm = adapter.Next(decision.State, afterObs);
        Assert.True(confirm.Type == DecisionType.Succeeded, confirm.Message);

        var hostRect = new Rect(366, 694, 680, 90);
        var saveRect = BrowserGeometry.ClosedShadowSaveDraftButtonBounds(hostRect);
        var pubRect = BrowserGeometry.ClosedShadowPublishButtonBounds(hostRect);
        Assert.True(saveRect.X + saveRect.Width < pubRect.X);
        Assert.Equal(120, saveRect.Width, 0.001);
        Assert.Equal(40, saveRect.Height, 0.001);
    }

    [Fact]
    public void Empty_text_location_description_is_not_treated_as_already_attached_poi()
    {
        var adapter = new XiaohongshuAdapter();
        var draft = new PublishDraft("d1", "xiaohongshu", 1, 1, "标题", "正文", ["/tmp/a.jpg"], [], new JsonObject());
        var state = adapter.InitialState(draft) with { Step = "location" };
        state.Data["location_name"] = "上海市";

        var obs = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            Elements =
            [
                new ElementSnapshot { Key = "xhs.location_add_trigger", Text = "添加地点", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(390, 300, 308, 44) },
                El("xhs.location_chip", text: "", cls: "d-select-description", visible: false),
            ],
        };
        var decision = adapter.Next(state, obs);
        Assert.True(decision.Type == DecisionType.Act, decision.Message);
        Assert.Equal(ActionType.Click, decision.Action!.Kind);
        Assert.Equal("xhs.location_add_trigger", decision.Action.Target);
    }

    [Fact]
    public void Metrics_snapshot_with_title_roundtrips_and_empty_note_id_does_not_false_link()
    {
        using var fixture = new TestStore();
        fixture.Store.SaveNoteMetricsSnapshots(
        [
            new NoteMetricsSnapshot(Guid.NewGuid(), "xiaohongshu", "", "user-a", null, null, DateTimeOffset.UtcNow,
                100, 50, 3, 2, 1, 0, 0, null, "无ID表格行标题"),
        ]);
        var list = fixture.Store.ListNoteMetricsSnapshots("xiaohongshu");
        Assert.Single(list);
        Assert.Equal("无ID表格行标题", list[0].Title);
        Assert.Null(list[0].DraftId);
    }
}
