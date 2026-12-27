using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class AgentStreamUxTests
{
    [AvaloniaFact]
    public async Task User_message_appears_immediately_before_model_completes_and_reply_streams_in_order()
    {
        using var fixture = new TestStore();
        var model = new PacedModel();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

        workspace.Composer = "先告诉我第一步怎么做";
        var sendTask = workspace.SendCommand.ExecuteAsync(null);

        // 在模型尚未产出任何 token 前：输入框立即清空、用户气泡立即上屏
        Assert.Equal("", workspace.Composer);
        Assert.Contains(workspace.Messages, m => m.IsUser && m.Content == "先告诉我第一步怎么做");

        await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await PumpUiAsync();

        var userIdx = workspace.Messages.ToList().FindIndex(m => m.IsUser && m.Content == "先告诉我第一步怎么做");
        Assert.True(userIdx >= 0);
        Assert.True(workspace.Messages.Count == userIdx + 1, "模型还没输出时不应有其他回答气泡抢位置");

        model.Emit("第一步：");
        await PumpUiAsync(60);
        Assert.Contains(workspace.Messages, m => !m.IsUser && m.Content.Contains("第一步："));
        Assert.Equal(1, workspace.Messages.Count(m => m.IsUser));
        Assert.True(userIdx < workspace.Messages.ToList().FindIndex(m => !m.IsUser && m.Content.Contains("第一步：")));

        model.Emit("先定主题，再列大纲。");
        model.Complete();
        await sendTask.WaitAsync(TimeSpan.FromSeconds(5));
        await PumpUiAsync();

        Assert.Equal(2, workspace.Messages.Count);
        Assert.True(workspace.Messages[0].IsUser);
        Assert.False(workspace.Messages[1].IsUser);
        Assert.Equal("第一步：先定主题，再列大纲。", workspace.Messages[1].Content);
        Assert.False(workspace.Messages[1].IsStreaming);
        Assert.Equal(1, fixture.Store.ListMessages(workspace.CurrentSessionId!.Value).Count(m => m.Role == ChatRole.User));
    }

    [AvaloniaFact]
    public async Task Sending_new_message_during_generation_keeps_new_bubble_above_and_preserves_partial_reply()
    {
        using var fixture = new TestStore();
        var model = new InterruptibleModel();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

        workspace.Composer = "第一条问题";
        var first = workspace.SendCommand.ExecuteAsync(null);
        await model.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await PumpUiAsync();

        Assert.Contains(workspace.Messages, m => m.IsUser && m.Content == "第一条问题");
        Assert.Contains(workspace.Messages, m => !m.IsUser && m.Content.Contains("第一条的部分回答"));

        workspace.Composer = "打断补充的第二条问题";
        var second = workspace.SendCommand.ExecuteAsync(null);

        // 打断瞬间：新用户消息立即上屏，且排在旧用户消息之后
        var firstUserIdx = workspace.Messages.ToList().FindIndex(m => m.IsUser && m.Content == "第一条问题");
        var secondUserIdx = workspace.Messages.ToList().FindIndex(m => m.IsUser && m.Content == "打断补充的第二条问题");
        Assert.True(firstUserIdx >= 0 && secondUserIdx > firstUserIdx, $"打断时新用户消息未立即上屏或顺序错误：{string.Join("|", workspace.Messages.Select(m => (m.IsUser ? "U:" : "A:") + m.Content))}");

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        await PumpUiAsync();

        var items = workspace.Messages.ToList();
        Assert.Equal(4, items.Count);
        Assert.True(items[0].IsUser && items[0].Content == "第一条问题");
        Assert.False(items[1].IsUser);
        Assert.Contains("第一条的部分回答", items[1].Content);
        Assert.True(items[2].IsUser && items[2].Content == "打断补充的第二条问题");
        Assert.False(items[3].IsUser);
        Assert.Equal("第二条完整回答", items[3].Content);
        Assert.Equal(1, items.Count(m => m.IsUser && m.Content == "打断补充的第二条问题"));
    }

    [AvaloniaFact]
    public async Task Multi_round_tool_text_is_preserved_in_single_streaming_bubble()
    {
        using var fixture = new TestStore();
        var model = new FakeChatModel(
            [new TextDelta("先读取当前草稿"), new ToolCallDelta(new ModelToolCall("tc1", "get_current_draft", new()))],
            [new TextDelta("已经看到草稿了，接下来帮你改。")]);
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

        workspace.Composer = "看看草稿";
        await workspace.SendCommand.ExecuteAsync(null);
        await PumpUiAsync();

        var assistantItems = workspace.Messages.Where(m => !m.IsUser).ToList();
        Assert.Single(assistantItems);
        Assert.Contains("先读取当前草稿", assistantItems[0].Content);
        Assert.Contains("已经看到草稿了", assistantItems[0].Content);
        Assert.Equal(2, workspace.Messages.Count);
    }

    private static async Task PumpUiAsync(int rounds = 20)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }

    private sealed class PacedModel : IChatModel
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Threading.Channels.Channel<ChatModelEvent> _channel = System.Threading.Channels.Channel.CreateUnbounded<ChatModelEvent>();

        public void Emit(string text) => _channel.Writer.TryWrite(new TextDelta(text));
        public void Complete() => _channel.Writer.TryComplete();

        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken).WithCancellation(cancellationToken))
                yield return item;
        }
    }

    private sealed class InterruptibleModel : IChatModel
    {
        public readonly TaskCompletionSource FirstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                yield return new TextDelta("第一条的部分回答");
                FirstStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                yield break;
            }
            yield return new TextDelta("第二条完整回答");
        }
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }

    [AvaloniaFact]
    public async Task Rapid_A_then_cancelled_B_then_C_leaves_no_phantom_B_bubble()
    {
        using var fixture = new TestStore();
        var model = new SlowACallModel();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

        workspace.Composer = "输入A";
        var tA = workspace.SendCommand.ExecuteAsync(null);
        await model.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Dispatcher.UIThread.RunJobs();

        workspace.Composer = "中间被跳过的B";
        var tB = workspace.SendCommand.ExecuteAsync(null);
        workspace.Composer = "最终输入C";
        var tC = workspace.SendCommand.ExecuteAsync(null);

        await Task.WhenAll(tA, tB, tC).WaitAsync(TimeSpan.FromSeconds(5));
        await PumpUiAsync();

        Assert.False(workspace.Busy);
        Assert.DoesNotContain(workspace.Messages, m => m.Content.Contains("中间被跳过的B"));
        var items = workspace.Messages.ToList();
        Assert.Equal(4, items.Count);
        Assert.True(items[0].IsUser && items[0].Content == "输入A");
        Assert.False(items[1].IsUser);
        Assert.True(items[2].IsUser && items[2].Content == "最终输入C");
        Assert.False(items[3].IsUser);
        Assert.Equal("C的回复", items[3].Content);
    }

    [Fact]
    public async Task Agent_emits_user_message_appended_before_assistant_updates_with_matching_ids()
    {
        using var fixture = new TestStore();
        var model = new FakeChatModel([new TextDelta("你"), new TextDelta("好")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());
        var events = new List<AgentEvent>();
        await agent.SendAsync(new AgentRequest(null, "测试回显", [], []), e => { events.Add(e); return Task.CompletedTask; }, CancellationToken.None);

        var userEventIdx = events.FindIndex(e => e.Type == AgentEventType.UserMessageAppended);
        var firstAssistantIdx = events.FindIndex(e => e.Type == AgentEventType.AssistantUpdated);
        Assert.True(userEventIdx >= 0 && firstAssistantIdx > userEventIdx);
        var userMsg = fixture.Store.ListMessages(events[0].SessionId).First(m => m.Role == ChatRole.User);
        Assert.Equal(userMsg.Id, events[userEventIdx].MessageId);
        Assert.All(events.Where(e => e.Type is AgentEventType.AssistantUpdated or AgentEventType.Completed), e => Assert.NotNull(e.MessageId));
    }

    private sealed class SlowACallModel : IChatModel
    {
        public readonly TaskCompletionSource FirstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                yield return new TextDelta("A的部分回复");
                FirstStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                yield break;
            }
            yield return new TextDelta("C的回复");
        }
    }

    [AvaloniaFact]
    public async Task Turn_launch_failure_restores_composer_and_pending_attachments_without_phantom_bubble()
    {
        using var fixture = new TestStore();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

        var mp4 = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(mp4, XiaohongshuVideoPublishTests.BuildMp4(5, 1000));
        try
        {
            await workspace.AttachDroppedPathsAsync([mp4]);
            Assert.Single(workspace.PendingAttachments);
            workspace.Composer = "附带视频的说明";
            // 设置一个 store 中不存在的会话 ID，使 agent 在写入 user 消息前抛「对话不存在」
            workspace.CurrentSessionId = Guid.NewGuid();

            await workspace.SendCommand.ExecuteAsync(null);
            await PumpUiAsync();

            Assert.True(workspace.IsStatusError, workspace.StatusMessage);
            Assert.Equal("附带视频的说明", workspace.Composer);
            Assert.Single(workspace.PendingAttachments);
            Assert.DoesNotContain(workspace.Messages, m => m.IsUser && m.Content == "附带视频的说明");
        }
        finally { File.Delete(mp4); }
    }

    [AvaloniaFact]
    public async Task User_bubble_shows_attached_file_summary_after_send()
    {
        using var fixture = new TestStore();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel([new TextDelta("收到")]), CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

        var mp4 = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "-clip.mp4");
        File.WriteAllBytes(mp4, XiaohongshuVideoPublishTests.BuildMp4(5, 1000));
        try
        {
            await workspace.AttachDroppedPathsAsync([mp4]);
            workspace.Composer = "帮我把这个视频发出去";
            await workspace.SendCommand.ExecuteAsync(null);
            await PumpUiAsync();

            var userBubble = workspace.Messages.FirstOrDefault(m => m.IsUser);
            Assert.NotNull(userBubble);
            Assert.True(userBubble!.HasAttachmentText);
            Assert.Contains("clip.mp4", userBubble.AttachmentText);
        }
        finally { File.Delete(mp4); }
    }
}
