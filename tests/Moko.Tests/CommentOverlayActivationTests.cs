using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class CommentOverlayActivationTests
{
    private const string NoteId = "6aec3f130000000015006297";
    private const string AccountId = "6561add0000000000802c0cd";

    [Fact]
    public async Task Unfocused_comment_input_covered_by_placeholder_overlay_activates_surface_before_paste_and_submits_once()
    {
        var sim = new OverlayPageSim();
        var gate = new SemaphoreSlim(1, 1);
        var transport = new SimTransport(sim);
        var browserExecutor = new BrowserExecutor(transport, new NullInput(), new Random(3));
        var executor = new SimEffectExecutor(browserExecutor, sim);
        var store = new TestStore().Store;
        var service = new PublicNoteCommentService(PlatformCatalog.CreateRegistry(), executor, store, gate,
            clock: () => DateTimeOffset.UtcNow, rateLimiter: new PublicInteractionRateLimiter(store), delayAsync: (_, _) => Task.CompletedTask);

        var result = await service.ExecuteAsync(new PublicNoteCommentRequest
        {
            Mode = "top",
            NoteId = NoteId,
            Text = "古宅咖啡店今天开业大吉",
            AccountId = AccountId,
            TabId = 77,
            TicketId = "pc_test_overlay",
        }, CancellationToken.None);

        Assert.True(result.Ok, $"{result.Code}: {result.Message}");
        Assert.Equal("verified_sent", result.Code);
        Assert.False(sim.PlaceholderActive);
        Assert.Contains(sim.Comments, c => c.Body == "古宅咖啡店今天开业大吉");
        // 关键断言：必须先点了输入框承载层激活占位层，之后才向输入框 PasteText
        var surfaceClickIdx = sim.ClickLog.LastIndexOf("xhs.pub_comment_input_surface");
        Assert.True(surfaceClickIdx >= 0, "应当先点击输入框承载容器以移除未激活占位层");
        Assert.True(sim.ActionLog.IndexOf("xhs.pub_comment_input_surface") < sim.ActionLog.IndexOf("PASTE:" + "古宅咖啡店今天开业大吉"));
    }

    private sealed class OverlayPageSim
    {
        public bool PlaceholderActive = true;
        public bool InputFocused;
        public string InputValue = "";
        public List<(string Id, string Body)> Comments = new() { ("c1", "已经有的评论") };
        public List<string> ClickLog = new();
        public List<string> PasteLog = new();
        public List<string> ActionLog = new();

        public List<ElementSnapshot> ForKey(string key)
        {
            ElementSnapshot Make(Rect b, string? text = null, bool en = true, bool focused = false, Dictionary<string, string>? attrs = null) => new()
            {
                Key = key,
                Role = key.Contains("input") ? "textbox" : "div",
                Text = text,
                Value = text,
                Visible = true,
                Enabled = en,
                Safe = true,
                Focused = focused,
                Bounds = b,
                Attributes = attrs ?? new Dictionary<string, string>(),
            };
            var inputRect = new Rect(823, 696, 179.5, 40);
            return key switch
            {
                "xhs.pub_note_container" => new List<ElementSnapshot> { Make(new Rect(266, 32, 980, 720)) },
                "xhs.pub_profile_self_link" => new List<ElementSnapshot> { Make(new Rect(16, 500, 80, 40), "/user/profile/" + AccountId, attrs: new() { ["href"] = "/user/profile/" + AccountId }) },
                "xhs.pub_comment_input" => new List<ElementSnapshot> { Make(inputRect, InputValue, true, InputFocused, new() { ["contenteditable"] = "true", ["class"] = "content-input" }) },
                "xhs.pub_comment_input_surface" => new List<ElementSnapshot> { Make(inputRect, "说点什么...", true, false, new() { ["class"] = "content-edit" }) },
                "xhs.pub_comment_submit" => new List<ElementSnapshot> { Make(new Rect(1094, 696, 64, 40), "发送", InputValue.Length > 0, false, new() { ["class"] = InputValue.Length > 0 ? "btn submit" : "btn submit gray" }) },
                "xhs.pub_comment_body" => Comments.Select((c, i) => Make(new Rect(850, 100 + i * 60, 300, 30), c.Body)).ToList(),
                _ => new List<ElementSnapshot>(),
            };
        }

        public Observation BuildObs(ObservationQuery q, string url) => new()
        {
            Url = url,
            TabId = q.TabId ?? 77,
            Window = new BrowserWindowMetrics(0, 0, 1512, 871, 1512, 784, 2),
            Query = q,
            Elements = q.Selectors.SelectMany(s => ForKey(s.Key)).ToList(),
        };
    }

    private sealed class SimTransport(OverlayPageSim sim) : IObservationTransport
    {
        public bool IsConnected => true;
        public string CurrentUrl { get; set; } = $"https://www.xiaohongshu.com/explore/{NoteId}?xsec_token=t";

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(sim.BuildObs(query, CurrentUrl));

        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken)
        {
            var parts = target.Split('#');
            var els = query.Selectors.Where(s => s.Key == parts[0]).SelectMany(s => sim.ForKey(s.Key)).ToList();
            // 与 BrowserExecutor 一致：observation.Elements 全局扁平下标
            var all = sim.BuildObs(query, CurrentUrl).Elements;
            ElementSnapshot? el = parts.Length == 2 && int.TryParse(parts[1], out var idx) ? all.ElementAtOrDefault(idx) : els.FirstOrDefault();
            if (el is null) return Task.FromResult(false);
            if (el.Key != parts[0]) return Task.FromResult(false);
            if (x < el.Bounds.X || x > el.Bounds.X + el.Bounds.Width || y < el.Bounds.Y || y > el.Bounds.Y + el.Bounds.Height)
                return Task.FromResult(false);

            // 模拟真实 elementFromPoint：占位层激活时盖住输入框；点击命中占位层本身或父容器（祖先）算包含通过
            var inBox = el.Key is "xhs.pub_comment_input" or "xhs.pub_comment_input_surface";
            if (!inBox)
            {
                // 提交按钮等其他元素正常命中
                return Task.FromResult(true);
            }
            if (sim.PlaceholderActive)
                return Task.FromResult(el.Key == "xhs.pub_comment_input_surface");
            return Task.FromResult(true);
        }
    }

    private sealed class SimEffectExecutor(BrowserExecutor inner, OverlayPageSim sim) : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken ct) => inner.ObserveAsync(query, ct);
        public Task BeforeTaskAsync(string? entryUrl, CancellationToken ct) => Task.CompletedTask;
        public Task PrepareInteractiveTabAsync(ulong? tabId, CancellationToken ct) => Task.CompletedTask;
        public Task AfterActionAsync(CancellationToken ct) => inner.AfterActionAsync(ct);

        public async Task ExecuteAsync(BrowserAction action, Observation obs, CancellationToken ct)
        {
            string? clickedKey = null;
            if (action.Kind == ActionType.Click && action.Target is { } t)
            {
                var parts = t.Split('#');
                if (parts.Length == 2 && int.TryParse(parts[1], out var idx)) clickedKey = obs.Elements.ElementAtOrDefault(idx)?.Key;
            }
            await inner.ExecuteAsync(action, obs, ct);

            if (action.Kind == ActionType.Click && clickedKey is not null)
            {
                sim.ClickLog.Add(clickedKey);
                sim.ActionLog.Add(clickedKey);
                if (clickedKey is "xhs.pub_comment_input_surface")
                {
                    // 小红书 JS 监听在占位层/容器上：点击后隐藏占位层并聚焦真正的 #content-textarea
                    sim.PlaceholderActive = false;
                    sim.InputFocused = true;
                }
                else if (clickedKey == "xhs.pub_comment_input")
                {
                    sim.PlaceholderActive = false;
                    sim.InputFocused = true;
                }
                else if (clickedKey == "xhs.pub_comment_submit")
                {
                    sim.Comments.Add(("c" + (sim.Comments.Count + 1), sim.InputValue));
                    sim.InputValue = "";
                    sim.InputFocused = false;
                }
            }
            else if (action.Kind == ActionType.PasteText)
            {
                sim.InputValue = action.Text ?? "";
                sim.PasteLog.Add(sim.InputValue);
                sim.ActionLog.Add("PASTE:" + sim.InputValue);
            }
        }
    }

    private sealed class NullInput : IInputController
    {
        public void ActivateChrome() { }
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) { }
        public void MoveTo(ScreenPoint point) { }
        public void Click(ScreenPoint point) { }
        public void ClickCurrent() { }
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() { }
        public void PasteText(string text) { }
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }
}
