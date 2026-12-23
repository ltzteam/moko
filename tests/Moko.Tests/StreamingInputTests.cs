using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class StreamingInputTests
{
    [AvaloniaFact]
    public async Task Sending_while_generating_cancels_current_turn_waits_for_exit_and_runs_new_input()
    {
        using var fixture = new TestStore();
        var model = new SlowThenFastModel();
        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()), publish, new FakeInteractions());

        workspace.Composer = "先写一个长版本";
        var first = workspace.SendCommand.ExecuteAsync(null);
        await model.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Dispatcher.UIThread.RunJobs();

        Assert.True(workspace.Busy);
        Assert.True(workspace.SendCommand.CanExecute(null), "生成过程中发送入口必须可用");

        workspace.Composer = "补充：改成两句以内";
        var second = workspace.SendCommand.ExecuteAsync(null);
        Assert.Equal("", workspace.Composer);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.False(workspace.Busy);
        Assert.Equal(2, model.Calls);
        var sessionId = workspace.CurrentSessionId!.Value;
        var messages = fixture.Store.ListMessages(sessionId);
        Assert.Contains(messages, m => m.Role == ChatRole.User && m.Content == "先写一个长版本");
        Assert.Contains(messages, m => m.Role == ChatRole.User && m.Content == "补充：改成两句以内");

        var assistants = messages.Where(m => m.Role == ChatRole.Assistant).ToArray();
        Assert.Equal(2, assistants.Length);
        Assert.Equal(MessageStatus.Stopped, assistants[0].Status);
        Assert.Contains("第一段草稿内容", assistants[0].Content);
        Assert.Equal(MessageStatus.Complete, assistants[1].Status);
        Assert.Equal("针对补充后的回复", assistants[1].Content);

        // 生成结束后发送按钮的界面启用状态恢复为可用
        Assert.True(workspace.SendCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Send_button_and_enter_key_stay_enabled_during_generation()
    {
        using var fixture = new TestStore();
        var model = new SlowThenFastModel();
        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()), publish, new FakeInteractions());
        var view = new ConversationView { DataContext = workspace };
        var window = new Window { Content = view, Width = 900, Height = 700 };
        window.Show();

        workspace.Composer = "第一条";
        var turn = workspace.SendCommand.ExecuteAsync(null);
        await model.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var sendBtn = window.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, "发送"));
        Assert.True(sendBtn.IsEffectivelyEnabled, "生成中界面发送按钮应保持可点击");

        workspace.Composer = "第二条补充";
        var composer = window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "ComposerBox");
        Assert.True(composer.IsEffectivelyEnabled);
        await workspace.SendCommand.ExecuteAsync(null);
        await turn.WaitAsync(TimeSpan.FromSeconds(5));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Rapid_followup_sends_supersede_unstarted_queued_turns_without_phantom_messages()
    {
        using var fixture = new TestStore();
        var model = new SlowThenFastModel();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()),
            new PublishService(fixture.Store, new StubRunner()), new FakeInteractions());

        workspace.Composer = "第一轮长回复";
        var t1 = workspace.SendCommand.ExecuteAsync(null);
        await model.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Dispatcher.UIThread.RunJobs();

        // A 还没退出时连续发送 B 和 C：B 尚未开始执行，应被取消合并，不能跟在后面产生多余回复
        workspace.Composer = "中间被跳过的输入B";
        var tB = workspace.SendCommand.ExecuteAsync(null);
        workspace.Composer = "最终想要的输入C";
        var tC = workspace.SendCommand.ExecuteAsync(null);

        await Task.WhenAll(t1, tB, tC).WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.False(workspace.Busy);
        Assert.Equal(2, model.Calls); // 只跑了 A 和 C，B 不产生模型轮次
        var msgs = fixture.Store.ListMessages(workspace.CurrentSessionId!.Value);
        Assert.DoesNotContain(msgs, m => m.Role == Moko.Domain.ChatRole.User && m.Content.Contains("中间被跳过"));
        var completeAssistant = msgs.Last(m => m.Role == Moko.Domain.ChatRole.Assistant && m.Status == Moko.Domain.MessageStatus.Complete);
        Assert.Equal("针对补充后的回复", completeAssistant.Content);
        Assert.False(workspace.IsStatusError);
        Assert.Equal("", workspace.Composer);
    }

    [AvaloniaFact]
    public async Task Send_during_retry_serializes_on_gate_and_does_not_clear_busy_prematurely()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("重试并发测试");
        fixture.Store.AppendMessage(session.Id, Moko.Domain.ChatRole.User, "原始问题", "{}", Moko.Domain.MessageStatus.Complete);
        var failedMsg = fixture.Store.AppendMessage(session.Id, Moko.Domain.ChatRole.Assistant, "旧回复", "{}", Moko.Domain.MessageStatus.Failed);
        var model = new GateTrackingModel();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()),
            new PublishService(fixture.Store, new StubRunner()), new FakeInteractions());
        await workspace.SelectSessionCommand.ExecuteAsync(session.Id);
        Dispatcher.UIThread.RunJobs();

        var item = workspace.Messages.Last(m => m.Id == failedMsg.Id);
        Assert.True(item.CanRetry);
        var retryTask = item.RetryCommand.ExecuteAsync(null);
        await model.RetryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.Busy);

        workspace.Composer = "重试期间的新消息";
        var sendTask = workspace.SendCommand.ExecuteAsync(null);
        // 重试被取消并退出后，发送应接着执行；在 send 完成前 Busy 不应被 retry 的 finally 提前清掉
        await sendTask.WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();
        Assert.False(workspace.Busy);
        Assert.Equal(1, model.MaxConcurrent); // 从未并发执行模型流
        Assert.Equal(2, model.Calls); // 1 次 retry 模型流 + 1 次新 send 模型流
        await retryTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class GateTrackingModel : IChatModel
    {
        public readonly TaskCompletionSource RetryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls, _active;
        public int Calls => Volatile.Read(ref _calls);
        public int MaxConcurrent { get; private set; }

        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            var now = Interlocked.Increment(ref _active);
            MaxConcurrent = Math.Max(MaxConcurrent, now);
            try
            {
                yield return new TextDelta("流" + call);
                if (call == 1)
                {
                    RetryStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class SlowThenFastModel : IChatModel
    {
        public readonly TaskCompletionSource FirstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                yield return new TextDelta("第一段草稿内容");
                FirstStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                yield break;
            }
            yield return new TextDelta("针对补充后的回复");
            await Task.CompletedTask;
        }
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
