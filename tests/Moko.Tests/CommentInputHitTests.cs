using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class CommentInputHitTests
{
    private static Observation BottomDockedInput(double y = 696) => new()
    {
        Url = "https://www.xiaohongshu.com/explore/6b0fd40b000000003201d55d",
        TabId = 9,
        Elements =
        [
            new ElementSnapshot { Key = "xhs.pub_note_container", Role = "div", Bounds = new Rect(266, 32, 980, 720), Visible = true, Enabled = true, Safe = true },
            new ElementSnapshot { Key = "xhs.pub_comment_input", Role = "textbox", Bounds = new Rect(823, y, 150, 40), Visible = true, Enabled = true, Safe = true, Text = "", Value = "" },
        ],
        Window = new BrowserWindowMetrics(0, 0, 1512, 871, 1512, 784, 2),
        Query = new ObservationQuery { TabId = 9, Selectors = [new SelectorQuery { Key = "xhs.pub_comment_input", Selector = "#content-textarea" }] },
    };

    [Fact]
    public async Task Docked_comment_input_at_91_percent_height_is_not_scrolled_away_before_typing()
    {
        var input = new RecordingInput();
        var transport = new StubTransport(BottomDockedInput(), input);
        var executor = new BrowserExecutor(transport, input);

        await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.pub_comment_input#1", Text = "测试评论" }, BottomDockedInput(), CancellationToken.None);

        Assert.DoesNotContain(input.Calls, c => c.StartsWith("Scroll:", StringComparison.Ordinal));
        Assert.Contains("Paste:测试评论", input.Calls);
    }

    [Fact]
    public async Task Transient_hit_miss_retries_with_center_and_still_verifies_before_clicking()
    {
        var input = new RecordingInput();
        var transport = new StubTransport(BottomDockedInput(), input) { HitResults = new Queue<bool>([false, true, true]) };
        var executor = new BrowserExecutor(transport, input);

        await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.pub_comment_input#1", Text = "重试验证" }, BottomDockedInput(), CancellationToken.None);

        Assert.True(transport.VerifyCalls >= 2);
        Assert.Contains("Paste:重试验证", input.Calls);
        Assert.Contains("ClickCurrent", input.Calls);
    }

    [Fact]
    public async Task Persistent_hit_miss_never_clicks_or_pastes()
    {
        var input = new RecordingInput();
        var transport = new StubTransport(BottomDockedInput(), input) { AlwaysMiss = true };
        var executor = new BrowserExecutor(transport, input);

        await Assert.ThrowsAsync<ExecutorException>(() =>
            executor.ExecuteAsync(new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.pub_comment_input#1", Text = "不应输入" }, BottomDockedInput(), CancellationToken.None));

        Assert.DoesNotContain("ClickCurrent", input.Calls);
        Assert.DoesNotContain(input.Calls, c => c.StartsWith("Paste:", StringComparison.Ordinal));
    }

    private sealed class StubTransport(Observation obs, RecordingInput input) : IObservationTransport
    {
        public Queue<bool>? HitResults { get; init; }
        public bool AlwaysMiss { get; init; }
        public Exception? ThrowOnVerify { get; init; }
        public int VerifyCalls { get; private set; }
        public bool IsConnected => true;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var copy = obs with { Elements = obs.Elements.Select(e => e.Key == "xhs.pub_comment_input" ? new ElementSnapshot { Key = e.Key, Role = e.Role, Bounds = e.Bounds, Visible = e.Visible, Enabled = e.Enabled, Safe = e.Safe, Text = e.Text, Value = e.Value, Focused = input.Calls.Contains("ClickCurrent") } : e).ToList() };
            return Task.FromResult(copy);
        }
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken)
        {
            VerifyCalls++;
            if (ThrowOnVerify is not null) throw ThrowOnVerify;
            if (AlwaysMiss) return Task.FromResult(false);
            return Task.FromResult(HitResults is { Count: > 0 } ? HitResults.Dequeue() : true);
        }
    }

    private sealed class RecordingInput : IInputController
    {
        public List<string> Calls { get; } = [];
        public void ActivateChrome() { }
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) { }
        public void MoveTo(ScreenPoint point) => Calls.Add($"MoveTo:{point.X:0},{point.Y:0}");
        public void Click(ScreenPoint point) => Calls.Add("Click");
        public void ClickCurrent() => Calls.Add("ClickCurrent");
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() => Calls.Add("SelectAll");
        public void PasteText(string text) => Calls.Add("Paste:" + text);
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) => Calls.Add($"Scroll:{deltaY}");
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }

    [Fact]
    public async Task Bridge_exception_during_hit_check_is_propagated_not_masked_as_hit_miss()
    {
        var input = new RecordingInput();
        var transport = new StubTransport(BottomDockedInput(), input)
        {
            ThrowOnVerify = new ExecutorException("目标检查失败：hit_test 消息通道超时", true),
        };
        var executor = new BrowserExecutor(transport, input);

        var ex = await Assert.ThrowsAsync<ExecutorException>(() =>
            executor.ExecuteAsync(new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.pub_comment_input#1", Text = "不应输入" }, BottomDockedInput(), CancellationToken.None));

        Assert.Contains("hit_test 消息通道超时", ex.Message);
        Assert.DoesNotContain("ClickCurrent", input.Calls);
        Assert.DoesNotContain(input.Calls, c => c.StartsWith("Paste:", StringComparison.Ordinal));
    }
}
