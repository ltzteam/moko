using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class TopicInspirationInsightsTests
{
    [Fact]
    public void Heat_parser_handles_units_new_topic_plain_and_numeric_topic_names()
    {
        var c1 = TopicHeatParser.ParseCandidate("#MacApp\n12.5万浏览");
        Assert.Equal("MacApp", c1.Name);
        Assert.Equal(125000, c1.HeatValue);
        Assert.False(c1.IsNewTopic);

        var c2 = TopicHeatParser.ParseCandidate("咖啡日常\n1.2亿浏览");
        Assert.Equal("咖啡日常", c2.Name);
        Assert.Equal(120000000, c2.HeatValue);

        var c3 = TopicHeatParser.ParseCandidate("咖啡探店\n新建话题");
        Assert.Equal("咖啡探店", c3.Name);
        Assert.True(c3.IsNewTopic);
        Assert.Null(c3.HeatValue);

        var c4 = TopicHeatParser.ParseCandidate("2026考研\n3,500 次浏览");
        Assert.Equal("2026考研", c4.Name);
        Assert.Equal(3500, c4.HeatValue);

        var c5 = TopicHeatParser.ParseCandidate("露营装备 2.3亿浏览");
        Assert.Equal("露营装备", c5.Name);
        Assert.Equal(230000000, c5.HeatValue);

        var c6 = TopicHeatParser.ParseCandidate("小众爱好");
        Assert.Equal("小众爱好", c6.Name);
        Assert.Null(c6.HeatValue);
        Assert.False(c6.IsNewTopic);
    }

    [Fact]
    public void Topics_insight_reports_not_triggered_when_popup_closed_and_ready_when_open()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        var url = XiaohongshuAdapter.EditorUrl;
        var feature = profile.Features.Single(f => f.Id == "topics.insight");

        var idleObs = new Observation { Url = url, Elements = [El("xhs.title"), El("xhs.body")] };
        var idleState = PageStateEvaluator.Evaluate(profile, url, idleObs, null);
        var idleProbe = FeatureTruthEvaluator.Evaluate(feature, profile, idleState, idleObs, null, null);
        Assert.Equal("unknown", idleProbe.Availability);
        Assert.Equal("not_triggered", idleProbe.ReasonCode);

        var openObs = new Observation { Url = url, Elements = [El("xhs.title"), El("xhs.body"), El("xhs.topic_candidate", "#咖啡\n12万浏览")] };
        var openState = PageStateEvaluator.Evaluate(profile, url, openObs, null);
        var openProbe = FeatureTruthEvaluator.Evaluate(feature, profile, openState, openObs, null, null);
        Assert.Equal("ready", openProbe.Availability);
    }

    [Fact]
    public void Inspiration_page_state_and_items_are_parsed_with_heat()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        var url = "https://creator.xiaohongshu.com/creator/inspiration";
        var obs = new Observation
        {
            Url = url,
            Elements =
            [
                El("xhs.inspiration_item", "夏日穿搭合集\n89.6万浏览"),
                El("xhs.inspiration_item", "露营装备清单\n2.3亿阅读"),
            ],
        };
        var state = PageStateEvaluator.Evaluate(profile, url, obs, null);
        Assert.Equal("topic_inspiration", state.Id);

        var items = TopicHeatParser.ParseElements(obs, "xhs.inspiration_item");
        Assert.Equal(2, items.Count);
        Assert.Equal("夏日穿搭合集", items[0].Name);
        Assert.Equal(896000, items[0].HeatValue);
        Assert.Equal("露营装备清单", items[1].Name);
        Assert.Equal(230000000, items[1].HeatValue);
    }

    [Fact]
    public async Task Model_tool_reads_topic_candidates_strictly_read_only()
    {
        using var fixture = new TestStore();
        var registry = new PlatformRegistry([new XiaohongshuAdapter(), new Moko.Publishing.Twitter.TwitterAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        transport.NextObservation = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            TabId = 5,
            Elements = [El("xhs.body"), El("xhs.topic_candidate", "#MacApp\n12.5万浏览"), El("xhs.topic_candidate", "咖啡探店\n新建话题")],
        };
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1));
        var session = fixture.Store.CreateSession("只读话题");
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), registry, service);

        Assert.Contains(tools.ToolDefinitions, d => d.Name == "read_topic_insights");
        var json = await tools.ExecuteAsync(new ModelToolCall("m1", "read_topic_insights", new JsonObject { ["platform"] = "xiaohongshu", ["tab_id"] = 5 }), CancellationToken.None);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        var items = root.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal("MacApp", items[0].GetProperty("name").GetString());
        Assert.Equal(125000, items[0].GetProperty("heat_value").GetDouble());
        Assert.True(items[1].GetProperty("is_new_topic").GetBoolean());
        Assert.All(transport.CommandLog, entry => Assert.Equal("observe", entry));
        Assert.Empty(transport.Invocations);

        // 未连接感知服务时返回结构化错误而不是抛异常
        var noSensing = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), registry);
        var err = await noSensing.ExecuteAsync(new ModelToolCall("m2", "read_topic_insights", new JsonObject()), CancellationToken.None);
        Assert.False(JsonDocument.Parse(err).RootElement.GetProperty("ok").GetBoolean());
    }

    private static ElementSnapshot El(string key, string text = "") => new()
    {
        Key = key,
        Text = text,
        Visible = true,
        Enabled = true,
        Safe = true,
    };
}
