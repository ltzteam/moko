using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Xunit;

namespace Moko.Tests;

public sealed class MultiPlatformAgentTests
{
    [Fact]
    public async Task Agent_creates_two_platform_variants_in_one_creation_with_history_preserved()
    {
        using var fixture = new TestStore();
        var model = new FakeChatModel(
            [new ToolCallDelta(new ModelToolCall("t1", "create_draft", new JsonObject
            {
                ["platforms"] = new JsonArray("xiaohongshu", "twitter"),
                ["title"] = "周末手冲咖啡",
                ["body"] = "水温 92 度，粉水比 1:15。",
                ["topics"] = new JsonArray("咖啡", "周末"),
            }))],
            [new TextDelta("已为你整理好小红书和 Twitter 两个版本。")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load(), PlatformCatalog.CreateRegistry());
        var events = new List<AgentEvent>();

        var result = await agent.SendAsync(new AgentRequest(null, "帮我写小红书和 Twitter 各一版", [], []), e => { events.Add(e); return Task.CompletedTask; }, CancellationToken.None);

        var variants = fixture.Store.ListDraftsBySession(result.SessionId);
        Assert.Equal(2, variants.Count);
        Assert.Single(variants.Select(v => v.CreationId).Distinct());
        Assert.Equal(["xiaohongshu", "twitter"], variants.Select(v => v.PlatformId).OrderBy(p => p == "xiaohongshu" ? 0 : 1).ToArray());
        Assert.Contains(events, e => e.Type == AgentEventType.DraftChanged && e.Draft is not null && e.Draft.SessionId == result.SessionId);
        Assert.Equal(2, fixture.Store.ListMessages(result.SessionId).Count); // user + assistant
        var sessionTitle = fixture.Store.GetSession(result.SessionId)!.Title;
        Assert.False(string.IsNullOrWhiteSpace(sessionTitle));
    }

    [Fact]
    public async Task Update_draft_ambiguity_and_targeted_updates_are_safe()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("多平台改稿");
        var xhs = fixture.Store.CreateDraft(session.Id, new DraftContent("小红书标题", "小红书正文", ["咖啡"], []), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "原推文", ["咖啡"], []), PlatformIds.Twitter);
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), PlatformCatalog.CreateRegistry());

        // 1. 多版本未指定目标 → 结构化歧义错误
        var ambiguousJson = await tools.ExecuteAsync(new ModelToolCall("u0", "update_draft", UpdateArgs("试图无目标修改")), CancellationToken.None);
        using (var doc = JsonDocument.Parse(ambiguousJson))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ambiguous_draft_target", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("candidates").GetArrayLength());
        }
        Assert.Equal("小红书正文", fixture.Store.GetDraft(xhs.Id)!.Content.Body);
        Assert.Equal("原推文", fixture.Store.GetDraft(tw.Id)!.Content.Body);

        // 2. 按 platform 只改 Twitter
        var twArgs = UpdateArgs("改后的推文");
        twArgs["platform"] = "twitter";
        twArgs["expected_revision"] = tw.Revision;
        var twResult = await tools.ExecuteAsync(new ModelToolCall("u1", "update_draft", twArgs), CancellationToken.None);
        Assert.True(JsonDocument.Parse(twResult).RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("小红书正文", fixture.Store.GetDraft(xhs.Id)!.Content.Body);
        Assert.Equal("改后的推文", fixture.Store.GetDraft(tw.Id)!.Content.Body);
        var afterTw = fixture.Store.GetDraft(tw.Id)!;
        Assert.Equal("小红书正文", xhs.Content.Body);

        // 撤销只作用于 Twitter
        fixture.Creations.UndoLatestAi(tw.Id);
        Assert.Equal("原推文", fixture.Store.GetDraft(tw.Id)!.Content.Body);
        Assert.Equal("小红书正文", fixture.Store.GetDraft(xhs.Id)!.Content.Body);

        // 3. 按 draft_id 只改小红书
        var xhsArgs = UpdateArgs("小红书新正文");
        xhsArgs["draft_id"] = xhs.Id.ToString();
        xhsArgs["title"] = "新小红书标题";
        xhsArgs["expected_revision"] = fixture.Store.GetDraft(xhs.Id)!.Revision;
        await tools.ExecuteAsync(new ModelToolCall("u2", "update_draft", xhsArgs), CancellationToken.None);
        Assert.Equal("新小红书标题", fixture.Store.GetDraft(xhs.Id)!.Content.Title);
        Assert.Equal("原推文", fixture.Store.GetDraft(tw.Id)!.Content.Body);
        Assert.Equal(afterTw.Id, tw.Id);
    }

    [Fact]
    public async Task Create_draft_tops_up_missing_platform_without_overwriting_existing_and_supports_new_creation()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("补齐平台");
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), PlatformCatalog.CreateRegistry());

        var firstJson = await tools.ExecuteAsync(new ModelToolCall("c1", "create_draft", new JsonObject
        {
            ["platform"] = "xiaohongshu",
            ["title"] = "原始小红书标题",
            ["body"] = "小红书正文",
            ["topics"] = new JsonArray("咖啡"),
        }), CancellationToken.None);
        Assert.True(JsonDocument.Parse(firstJson).RootElement.GetProperty("ok").GetBoolean());
        var xhsId = Guid.Parse(JsonDocument.Parse(firstJson).RootElement.GetProperty("draft_id").GetString()!);

        // 补齐 Twitter 但不覆盖已有小红书
        var topUpJson = await tools.ExecuteAsync(new ModelToolCall("c2", "create_draft", new JsonObject
        {
            ["platforms"] = new JsonArray("xiaohongshu", "twitter"),
            ["title"] = "AI 第二次给的标题",
            ["body"] = "新写的正文",
            ["topics"] = new JsonArray("日常"),
        }), CancellationToken.None);
        using (var doc = JsonDocument.Parse(topUpJson))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var drafts = doc.RootElement.GetProperty("drafts").EnumerateArray().ToList();
            Assert.Equal(2, drafts.Count);
            Assert.Single(drafts, d => d.GetProperty("created").GetBoolean());
            Assert.Single(drafts, d => !d.GetProperty("created").GetBoolean());
        }
        Assert.Equal("原始小红书标题", fixture.Store.GetDraft(xhsId)!.Content.Title);
        Assert.Equal(2, fixture.Store.ListDraftsByCreation(fixture.Store.GetDraft(xhsId)!.CreationId).Count);

        // new_creation=true 新建独立作品
        var secondJson = await tools.ExecuteAsync(new ModelToolCall("c3", "create_draft", new JsonObject
        {
            ["new_creation"] = true,
            ["platform"] = "twitter",
            ["title"] = "",
            ["body"] = "另一篇选题的推文",
            ["topics"] = new JsonArray(),
        }), CancellationToken.None);
        using (var doc = JsonDocument.Parse(secondJson))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }
        var all = fixture.Store.ListDraftsBySession(session.Id);
        Assert.Equal(3, all.Count);
        Assert.Equal(2, all.Select(d => d.CreationId).Distinct().Count());
    }

    [Fact]
    public void Skill_no_longer_forbids_second_platform_drafts()
    {
        var skill = CreativeSkill.Load();
        Assert.DoesNotContain("不要用 `create_draft` 新建", skill);
        Assert.Contains("platforms", skill);
        Assert.Contains("AI 也可以", skill);
    }

    private static JsonObject UpdateArgs(string body) => new()
    {
        ["expected_revision"] = 1,
        ["title"] = "标题",
        ["body"] = body,
        ["topics"] = new JsonArray("咖啡"),
        ["asset_ids"] = new JsonArray(),
        ["change_summary"] = "测试修改",
    };
}
