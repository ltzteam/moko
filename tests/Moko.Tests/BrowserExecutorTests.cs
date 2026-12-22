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
        var observation = ObservationWithTitle();
        observation.Elements[0].Focused = true;
        var executor = new BrowserExecutor(new FakeTransport(observation), input);

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.title", Text = "测试标题" },
            observation,
            CancellationToken.None);

        Assert.Equal(["PasteText:测试标题"], input.TextCalls);
        Assert.Contains("SelectAll", input.Calls);
        Assert.DoesNotContain("TypeText:测试标题", input.TextCalls);
    }

    [Fact]
    public async Task Paste_aborts_when_click_does_not_focus_the_field()
    {
        var input = new FakeInput();
        var observation = ObservationWithTitle();
        var executor = new BrowserExecutor(new FakeTransport(observation), input);

        var error = await Assert.ThrowsAsync<ExecutorException>(() => executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.title", Text = "测试标题" },
            observation,
            CancellationToken.None));

        Assert.Contains("焦点", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("PasteText:测试标题", input.TextCalls);
    }

    [Fact]
    public async Task Paste_aborts_when_click_changes_the_original_value()
    {
        var input = new FakeInput();
        var original = ObservationWithTitle();
        var changed = ObservationWithTitle();
        changed.Elements[0].Focused = true;
        changed.Elements[0].Value = "点击后出现的其他内容";
        var executor = new BrowserExecutor(new FakeTransport(changed), input);

        var error = await Assert.ThrowsAsync<ExecutorException>(() => executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.title", Text = "测试标题" },
            original,
            CancellationToken.None));

        Assert.Contains("原内容已变化", error.Message, StringComparison.Ordinal);
        Assert.Empty(input.TextCalls);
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
    public async Task Key_press_repeats_the_requested_number_of_times()
    {
        var input = new FakeInput();
        var executor = new BrowserExecutor(new FakeTransport(), input);

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.KeyPress, Key = "Backspace", Repeat = 3 },
            ObservationWithTitle(),
            CancellationToken.None);

        Assert.Equal(3, input.Calls.Count(call => call == "KeyPress:Backspace"));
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

    [Fact]
    public async Task Clicks_use_varied_points_inside_the_visible_element()
    {
        var input = new FakeInput();
        var transport = new FakeTransport();
        var executor = new BrowserExecutor(transport, input, new Random(42));
        var observation = ObservationWithTitle();

        for (var index = 0; index < 6; index++)
        {
            await executor.ExecuteAsync(
                new BrowserAction { Kind = ActionType.Click, Target = "xhs.title" },
                observation,
                CancellationToken.None);
        }

        Assert.Equal(6, input.MovePoints.Count);
        Assert.All(input.MovePoints, point =>
        {
            Assert.InRange(point.X, 100, 500);
            Assert.InRange(point.Y, 180, 222);
        });
        Assert.True(input.MovePoints.Distinct().Count() > 1);
        Assert.Contains(input.MovePoints, point => point.X != 300 || point.Y != 201);
        Assert.All(transport.HitPoints, point =>
        {
            Assert.InRange(point.X, 100, 500);
            Assert.InRange(point.Y, 100, 142);
        });
    }

    [Fact]
    public async Task Scroll_moves_pointer_to_visible_part_of_a_tall_element()
    {
        var input = new FakeInput();
        var tall = ObservationWithTitle();
        tall.Elements[0].Bounds = new Rect(100, -800, 400, 1200);
        var executor = new BrowserExecutor(new FakeTransport(tall), input);

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.Scroll, Target = "xhs.title", DeltaY = 500 },
            tall,
            CancellationToken.None);

        var point = Assert.Single(input.MovePoints);
        Assert.Equal(300, point.X);
        Assert.Equal(280, point.Y);
    }

    [Fact]
    public async Task Indexed_target_executes_when_multiple_candidates_share_a_key()
    {
        var page = ObservationWithTitle();
        page.Elements.Clear();
        for (var index = 0; index < 2; index++)
        {
            page.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.topic_candidate",
                Role = "button",
                Text = index == 0 ? "#共创" : "#共创计划",
                Bounds = new Rect(100, 100 + index * 100, 300, 40),
                Visible = true,
                Enabled = true,
            });
        }
        var input = new FakeInput();
        var executor = new BrowserExecutor(new FakeTransport(page), input, new Random(7));

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.Click, Target = "xhs.topic_candidate#1" },
            page,
            CancellationToken.None);

        Assert.Contains("ClickCurrent", input.Calls);
        var point = Assert.Single(input.MovePoints);
        Assert.InRange(point.X, 100, 400);
        Assert.InRange(point.Y, 280, 320);
    }

    [Fact]
    public async Task Closed_shadow_host_clicks_only_the_derived_publish_button_rectangle()
    {
        var page = ObservationWithTitle();
        var host = page.Elements[0];
        host.Key = "xhs.publish_host";
        host.Role = null;
        host.Bounds = new Rect(100, 100, 400, 90);
        host.Attributes["submit-text"] = "发布";
        var input = new FakeInput();
        var executor = new BrowserExecutor(new FakeTransport(page), input, new Random(11));

        await executor.ExecuteAsync(
            new BrowserAction { Kind = ActionType.Click, Target = "xhs.publish_host", Committing = true },
            page,
            CancellationToken.None);

        var point = Assert.Single(input.MovePoints);
        Assert.InRange(point.X, 312, 432);
        Assert.InRange(point.Y, 205, 245);
    }

    [Fact]
    public async Task Before_task_reuses_current_editor_instead_of_reopening_it()
    {
        var current = ObservationWithTitle() with { Url = "https://creator.xiaohongshu.com/publish/publish?source=official&target=image" };
        var input = new FakeInput();
        var executor = new BrowserExecutor(new FakeTransport(current), input);

        await executor.BeforeTaskAsync("https://creator.xiaohongshu.com/publish/publish?source=official&target=image", CancellationToken.None);

        Assert.DoesNotContain(input.Calls, call => call.StartsWith("OpenUrl:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Before_task_opens_entry_only_when_current_page_is_different()
    {
        var current = ObservationWithTitle() with { Url = "https://creator.xiaohongshu.com/" };
        var input = new FakeInput();
        var executor = new BrowserExecutor(new FakeTransport(current), input);
        const string entry = "https://creator.xiaohongshu.com/publish/publish?source=official&target=image";

        await executor.BeforeTaskAsync(entry, CancellationToken.None);

        Assert.Equal(["OpenUrl:" + entry], input.Calls.Where(call => call.StartsWith("OpenUrl:", StringComparison.Ordinal)).ToArray());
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
        public List<ScreenPoint> HitPoints { get; } = [];
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(_observation);
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken)
        {
            HitPoints.Add(new ScreenPoint(x, y));
            return Task.FromResult(true);
        }
    }

    private sealed class FakeInput : IInputController
    {
        public List<string> Calls { get; } = [];
        public List<string> TextCalls { get; } = [];
        public List<ScreenPoint> MovePoints { get; } = [];

        public void ActivateChrome() => Calls.Add("ActivateChrome");
        public void EnsureChromeFrontmost() => Calls.Add("EnsureChromeFrontmost");
        public void EnsureChromeTabActive(ulong tabId) => Calls.Add($"EnsureChromeTabActive:{tabId}");
        public void ActivateChromeTab(ulong tabId) => Calls.Add($"ActivateChromeTab:{tabId}");
        public void OpenUrl(string url) => Calls.Add($"OpenUrl:{url}");
        public void MoveTo(ScreenPoint point)
        {
            Calls.Add("MoveTo");
            MovePoints.Add(point);
        }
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
