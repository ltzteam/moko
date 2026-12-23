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
