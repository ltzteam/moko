using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class BrowserExecutorTests
{
    [Fact]
    public async Task Paste_text_uses_clipboard_instead_of_unicode_typing()
    {
        // 激活的中文输入法（如微信输入法）会吞掉 CGEvent Unicode 文本事件，
        // 因此 PasteText 必须走 Cmd+V 剪贴板粘贴，而不是 TypeText。
        var input = new FakeInput();
        var executor = new BrowserExecutor(new FakeTransport(), input);
        var observation = ObservationWithTitle();

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.title", Text = "测试标题" },
            observation,
            CancellationToken.None);

        Assert.Equal(["PasteText:测试标题"], input.TextCalls);
        Assert.Contains("SelectAll", input.Calls);
        Assert.DoesNotContain("TypeText:测试标题", input.TextCalls);
    }

    [Fact]
    public async Task Insert_text_pastes_at_caret_without_selecting_all()
    {
        // 话题输入同样会经过输入法拦截，必须粘贴；且 InsertText 不做全选。
        var input = new FakeInput();
        var executor = new BrowserExecutor(new FakeTransport(), input);

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.InsertText, Text = "#共创" },
            ObservationWithTitle(),
            CancellationToken.None);

        Assert.Equal(["PasteText:#共创"], input.TextCalls);
        Assert.DoesNotContain("SelectAll", input.Calls);
    }

    [Fact]
    public async Task Scrolls_low_target_into_view_before_clicking()
    {
        // 发布按钮贴在视口底部时，先向下滚动把它带到舒适区，再点击。
        var input = new FakeInput();
        var low = ObservationWithTitle(y: 650);
        var centered = ObservationWithTitle(y: 300);
        var executor = new BrowserExecutor(new FakeTransport(centered), input);

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.Click, Target = "xhs.title" },
            low,
            CancellationToken.None);

        var scroll = Assert.Single(input.Calls, call => call.StartsWith("Scroll:", StringComparison.Ordinal));
        Assert.True(int.Parse(scroll["Scroll:".Length..]) > 0);
        Assert.Contains("ClickCurrent", input.Calls);
        Assert.True(input.Calls.IndexOf("MoveTo") < input.Calls.IndexOf(scroll));
    }

    [Fact]
    public async Task Comfortable_target_is_not_scrolled()
    {
        var input = new FakeInput();
        var comfortable = ObservationWithTitle(y: 300);
        var executor = new BrowserExecutor(new FakeTransport(comfortable), input);

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.Click, Target = "xhs.title" },
            comfortable,
            CancellationToken.None);

        Assert.DoesNotContain(input.Calls, call => call.StartsWith("Scroll:", StringComparison.Ordinal));
        Assert.Contains("ClickCurrent", input.Calls);
    }

    [Fact]
    public async Task Scroll_boundary_keeps_current_position_instead_of_looping()
    {
        // 页面已在滚动边界、目标无法移动时，按当前位置继续，不反复滚动。
        var input = new FakeInput();
        var stuck = ObservationWithTitle(y: 650);
        var executor = new BrowserExecutor(new FakeTransport(stuck), input);

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.Click, Target = "xhs.title" },
            stuck,
            CancellationToken.None);

        var scrolls = input.Calls.Count(call => call.StartsWith("Scroll:", StringComparison.Ordinal));
        Assert.Equal(1, scrolls);
        Assert.Contains("ClickCurrent", input.Calls);
    }

    private static Observation ObservationWithTitle(double y = 100) => new()
    {
        Url = "http://localhost:8765/fixtures/xiaohongshu-creator/",
        Elements =
        [
            new ElementSnapshot
            {
                Key = "xhs.title",
                Role = "textbox",
                Text = "",
                Value = "",
                Bounds = new Rect(100, y, 400, 42),
                Visible = true,
                Enabled = true,
            },
        ],
        Window = new BrowserWindowMetrics(0, 0, 1280, 800, 1280, 720, 1),
    };

    private sealed class FakeTransport : IObservationTransport
    {
        private readonly Observation _observation;
        public FakeTransport() => _observation = ObservationWithTitle();
        public FakeTransport(Observation observation) => _observation = observation;
        public bool IsConnected => true;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(_observation);
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class FakeInput : IInputController
    {
        public List<string> Calls { get; } = [];
        public List<string> TextCalls { get; } = [];

        public void ActivateChrome() => Calls.Add("ActivateChrome");
        public void EnsureChromeFrontmost() => Calls.Add("EnsureChromeFrontmost");
        public void EnsureChromeTabActive(ulong tabId) => Calls.Add($"EnsureChromeTabActive:{tabId}");
        public void ActivateChromeTab(ulong tabId) => Calls.Add($"ActivateChromeTab:{tabId}");
        public void OpenUrl(string url) => Calls.Add($"OpenUrl:{url}");
        public void MoveTo(ScreenPoint point) => Calls.Add("MoveTo");
        public void Click(ScreenPoint point) => Calls.Add("Click");
        public void ClickCurrent() => Calls.Add("ClickCurrent");
        public void TypeText(string text) => TextCalls.Add($"TypeText:{text}");
        public void KeyPress(string key) => Calls.Add($"KeyPress:{key}");
        public void SelectAll() => Calls.Add("SelectAll");
        public void PasteText(string text) => TextCalls.Add($"PasteText:{text}");
        public void RestoreClipboardAfterPaste() => Calls.Add("RestoreClipboardAfterPaste");
        public void Scroll(int deltaY) => Calls.Add($"Scroll:{deltaY}");
        public void SelectFiles(IReadOnlyList<string> paths) => Calls.Add($"SelectFiles:{paths.Count}");
    }
}
