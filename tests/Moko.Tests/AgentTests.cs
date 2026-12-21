using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Xunit;

namespace Moko.Tests;

public sealed class AgentTests
{
    [Fact]
    public async Task Plain_conversation_never_creates_creation_page()
    {
        using var fixture = new TestStore();
        var model = new FakeChatModel([new TextDelta("先聊聊你的选题。")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());
        var result = await agent.SendAsync(new AgentRequest(null, "帮我想想选题", [], []), _ => Task.CompletedTask, CancellationToken.None);
        Assert.Null(fixture.Store.GetDraftBySession(result.SessionId));
        Assert.Equal("对话", fixture.Store.ListSessions().Single().Kind);
        Assert.DoesNotContain(CreativeTools.Definitions, tool => tool.Name.Contains("confirm", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Model_tool_call_creates_draft_and_emits_workspace_event()
    {
        using var fixture = new TestStore();
        var call = new ModelToolCall("tool-1", "create_draft", new JsonObject
        {
            ["title"] = "雨后的散步",
            ["body"] = "沿河走了一段路。",
            ["topics"] = new JsonArray("生活"),
            ["asset_ids"] = new JsonArray(),
        });
        var model = new FakeChatModel([new ToolCallDelta(call)], [new TextDelta("已生成创作，可以继续修改。")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());
        var events = new List<AgentEvent>();
        var result = await agent.SendAsync(new AgentRequest(null, "帮我写一篇笔记", [], []), item => { events.Add(item); return Task.CompletedTask; }, CancellationToken.None);
        var draft = fixture.Store.GetDraftBySession(result.SessionId);
        Assert.NotNull(draft);
        Assert.Equal("雨后的散步", draft.Content.Title);
        Assert.Contains(events, item => item.Type == AgentEventType.DraftChanged);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal("user", model.Requests[1].Messages.Last().Role);
        Assert.Equal("tool-1", model.Requests[1].Messages.Last().ToolCallId);
    }

    [Fact]
    public async Task Stale_ai_tool_result_does_not_overwrite_manual_edit()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        fixture.Creations.UpdateManually(draft.Id, draft.Revision, TestData.Content("用户刚改的标题"));
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>());
        var result = await tools.ExecuteAsync(new ModelToolCall("1", "update_draft", new JsonObject
        {
            ["expected_revision"] = 1,
            ["title"] = "AI 旧版本",
            ["body"] = "覆盖",
            ["topics"] = new JsonArray(),
            ["asset_ids"] = new JsonArray(),
        }), CancellationToken.None);
        Assert.Contains("revision_conflict", result, StringComparison.Ordinal);
        Assert.Equal("用户刚改的标题", fixture.Store.GetDraft(draft.Id)!.Content.Title);
    }
}
