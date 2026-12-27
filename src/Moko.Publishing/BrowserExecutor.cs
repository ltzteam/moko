namespace Moko.Publishing;

public sealed record ScreenPoint(double X, double Y);

public enum InputOperation
{
    Move,
    Click,
}

public interface IInputController
{
    void ActivateChrome();
    void EnsureChromeFrontmost();
    void EnsureChromeTabActive(ulong tabId);
    void ActivateChromeTab(ulong tabId);
    void OpenUrl(string url);
    void NavigateInPlace(string url, ulong? tabId = null) => OpenUrl(url);
    void MoveTo(ScreenPoint point);
    void Click(ScreenPoint point);
    void ClickCurrent();
    void TypeText(string text);
    void KeyPress(string key);
    void SelectAll();
    void PasteText(string text);
    void RestoreClipboardAfterPaste();
    void Scroll(int deltaY);
    void SelectFiles(IReadOnlyList<string> paths);
}

public static class BrowserGeometry
{
    public static ScreenPoint ElementCenterOnScreen(ElementSnapshot element, BrowserWindowMetrics window)
    {
        Validate(element, window);
        return ViewportToScreen(new ScreenPoint(
            element.Bounds.X + element.Bounds.Width / 2,
            element.Bounds.Y + element.Bounds.Height / 2), window);
    }

    public static ScreenPoint VisibleElementCenterOnScreen(ElementSnapshot element, BrowserWindowMetrics window)
    {
        var visible = VisibleBounds(element, window);
        return ViewportToScreen(new ScreenPoint(visible.X + visible.Width / 2, visible.Y + visible.Height / 2), window);
    }

    public static ScreenPoint RandomElementPointOnScreen(ElementSnapshot element, BrowserWindowMetrics window, Random random)
    {
        var visible = VisibleBounds(element, window);
        var insetX = Math.Min(4, visible.Width * 0.1);
        var insetY = Math.Min(4, visible.Height * 0.1);
        var x = visible.X + insetX + random.NextDouble() * Math.Max(0, visible.Width - 2 * insetX);
        var y = visible.Y + insetY + random.NextDouble() * Math.Max(0, visible.Height - 2 * insetY);
        return ViewportToScreen(new ScreenPoint(x, y), window);
    }

    /// <summary>全屏浮层背景板的左侧纯空白边带（避开中央弹窗与下拉菜单，确保点外部关闭不会误触控件）。</summary>
    public static Rect DropdownBackdropBlankBounds(Rect backdrop)
    {
        if (!new[] { backdrop.X, backdrop.Y, backdrop.Width, backdrop.Height }.All(double.IsFinite) || backdrop.Width < 120 || backdrop.Height < 120)
        {
            throw new ExecutorException("浮层背景板几何信息无效", true);
        }
        var x = backdrop.X + Math.Min(16, backdrop.Width * 0.02);
        var width = Math.Clamp(backdrop.Width * 0.12, 40, 170);
        return new Rect(x, backdrop.Y + backdrop.Height * 0.2, width, backdrop.Height * 0.25);
    }

    public static Rect ClosedShadowPublishButtonBounds(Rect host)
    {
        const double buttonWidth = 120;
        const double buttonHeight = 40;
        const double gap = 24;
        if (!new[] { host.X, host.Y, host.Width, host.Height }.All(double.IsFinite) || host.Width < 2 * buttonWidth + gap || host.Height < buttonHeight)
        {
            throw new ExecutorException("封闭发布宿主的布局尺寸无效", true);
        }
        // 两个按钮水平居中，发布是第二个；其左缘在宿主中心右侧 gap/2。
        return new Rect(host.X + host.Width / 2 + gap / 2, host.Y + (host.Height - buttonHeight) / 2, buttonWidth, buttonHeight);
    }

    public static Rect ClosedShadowSaveDraftButtonBounds(Rect host)
    {
        const double buttonWidth = 120;
        const double buttonHeight = 40;
        const double gap = 24;
        if (!new[] { host.X, host.Y, host.Width, host.Height }.All(double.IsFinite) || host.Width < 2 * buttonWidth + gap || host.Height < buttonHeight)
        {
            throw new ExecutorException("封闭暂存草稿宿主的布局尺寸无效", true);
        }
        // 与发布按钮水平居中对称：左侧暂存按钮右缘在宿主中心左侧 gap/2。
        return new Rect(host.X + host.Width / 2 - gap / 2 - buttonWidth, host.Y + (host.Height - buttonHeight) / 2, buttonWidth, buttonHeight);
    }

    public static ScreenPoint ScreenToViewport(ScreenPoint point, BrowserWindowMetrics window)
    {
        var origin = ViewportOrigin(window);
        return new ScreenPoint(point.X - origin.X, point.Y - origin.Y);
    }

    private static Rect VisibleBounds(ElementSnapshot element, BrowserWindowMetrics window)
    {
        Validate(element, window);
        var left = Math.Max(0, element.Bounds.X);
        var top = Math.Max(0, element.Bounds.Y);
        var right = Math.Min(window.InnerWidth, element.Bounds.X + element.Bounds.Width);
        var bottom = Math.Min(window.InnerHeight, element.Bounds.Y + element.Bounds.Height);
        if (right <= left || bottom <= top) throw new ExecutorException("页面元素不在可视区域内", true);
        return new Rect(left, top, right - left, bottom - top);
    }

    private static ScreenPoint ViewportToScreen(ScreenPoint point, BrowserWindowMetrics window)
    {
        var origin = ViewportOrigin(window);
        return new ScreenPoint(point.X + origin.X, point.Y + origin.Y);
    }

    private static ScreenPoint ViewportOrigin(BrowserWindowMetrics window) => new(
        window.ScreenX + (window.OuterWidth - window.InnerWidth) / 2,
        window.ScreenY + window.OuterHeight - window.InnerHeight);

    private static void Validate(ElementSnapshot element, BrowserWindowMetrics window)
    {
        var values = new[]
        {
            element.Bounds.X, element.Bounds.Y, element.Bounds.Width, element.Bounds.Height,
            window.ScreenX, window.ScreenY, window.OuterWidth, window.OuterHeight,
            window.InnerWidth, window.InnerHeight, window.DevicePixelRatio,
        };
        if (values.Any(value => !double.IsFinite(value)) || element.Bounds.Width <= 0 || element.Bounds.Height <= 0 ||
            window.OuterWidth < window.InnerWidth || window.OuterHeight < window.InnerHeight ||
            window.InnerWidth <= 0 || window.InnerHeight <= 0 || window.DevicePixelRatio <= 0)
        {
            throw new ExecutorException("浏览器窗口或元素几何信息无效");
        }
        // Chrome CSS 像素与 macOS CGEvent 都使用 screen points，不能再次乘 Retina 比例。
    }
}

public interface IObservationTransport
{
    bool IsConnected { get; }
    Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken);
    Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken);
}

public sealed class BrowserExecutor(IObservationTransport transport, IInputController input, Random? random = null) : IEffectExecutor
{
    private readonly Random _random = random ?? Random.Shared;
    public async Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(input.ActivateChrome, CancellationToken.None).ConfigureAwait(false);
        if (entryUrl is null) return;

        var shouldOpen = true;
        try
        {
            var current = await transport.ObserveAsync(new ObservationQuery
            {
                Selectors = [new SelectorQuery { Key = "moko_page_probe", Selector = "body" }],
            }, cancellationToken).ConfigureAwait(false);
            shouldOpen = !SameDocument(current.Url, entryUrl);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // 当前标签无法观察时保留原有打开入口的行为，后续正式观察会报告连接问题。
        }
        if (!shouldOpen) return;
        await Task.Run(() =>
        {
            input.OpenUrl(entryUrl);
            Thread.Sleep(750);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private static bool SameDocument(string currentUrl, string entryUrl)
    {
        if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var current) || !Uri.TryCreate(entryUrl, UriKind.Absolute, out var entry)) return false;
        return string.Equals(current.Scheme, entry.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.Host, entry.Host, StringComparison.OrdinalIgnoreCase) &&
            current.Port == entry.Port && string.Equals(current.AbsolutePath.TrimEnd('/'), entry.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
    }

    public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
        transport.ObserveAsync(query, cancellationToken);

    public async Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
    {
        if (action.Kind == ActionType.Wait)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(action.DurationMs ?? 0), cancellationToken).ConfigureAwait(false);
            return;
        }
        if (action.Kind == ActionType.Click)
        {
            await VerifiedClickAsync(Require(action.Target), observation, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (action.Kind is ActionType.PasteText or ActionType.TypeText)
        {
            var target = Require(action.Target);
            await VerifiedClickAsync(target, observation, cancellationToken).ConfigureAwait(false);
            await VerifyTextTargetAsync(target, observation, cancellationToken).ConfigureAwait(false);
            await Task.Run(() =>
            {
                input.SelectAll();
                // PasteText 必须走剪贴板：激活的中文输入法（如微信输入法）会吞掉
                // CGEvent Unicode 文本事件，而 Cmd+V 是快捷键，不经过输入法。
                if (action.Kind == ActionType.PasteText) input.PasteText(action.Text ?? "");
                else input.TypeText(action.Text ?? "");
            }, CancellationToken.None).ConfigureAwait(false);
            return;
        }
        if (action.Kind == ActionType.UploadFiles)
        {
            await VerifiedClickAsync(Require(action.Target), observation, cancellationToken).ConfigureAwait(false);
            await Task.Run(() =>
            {
                Thread.Sleep(300);
                input.SelectFiles(action.Paths ?? []);
            }, CancellationToken.None).ConfigureAwait(false);
            if (observation.TabId is { } uploadedTabId)
            {
                await Task.Run(() => input.ActivateChromeTab(uploadedTabId), CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }

        if (action.Kind == ActionType.Navigate && action.InPlace)
        {
            await Task.Run(() => input.NavigateInPlace(Require(action.Url), observation.TabId), cancellationToken).ConfigureAwait(false);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        EnsureTargetTab(observation);
        await Task.Run(() => ExecuteSync(action, observation), CancellationToken.None).ConfigureAwait(false);
    }

    public async Task PrepareInteractiveTabAsync(ulong? tabId, CancellationToken cancellationToken)
    {
        await Task.Run(() =>
        {
            input.ActivateChrome();
            if (tabId is { } tid) input.ActivateChromeTab(tid);
            // open -a / 标签切换为异步生效，给刚提到前台的标签留出首帧绘制时间，避免拿旧布局去验 elementFromPoint
            Thread.Sleep(250);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task AfterActionAsync(CancellationToken cancellationToken) =>
        Task.Run(input.RestoreClipboardAfterPaste, CancellationToken.None);

    private async Task VerifiedClickAsync(string target, Observation observation, CancellationToken cancellationToken)
    {
        EnsureTargetTab(observation);
        var current = await EnsureComfortablyVisibleAsync(observation, target, cancellationToken).ConfigureAwait(false);
        var isCommentInput = target.Split('#')[0] == "xhs.pub_comment_input";
        var (element, point) = PickClickTarget(current, target, preferCenter: isCommentInput);
        var center = BrowserGeometry.ElementCenterOnScreen(element, current.Window ?? throw new ExecutorException("页面观察缺少窗口信息"));

        // 命中检查绝不绕过：hit=false 时短暂等待后以可视中心点重验；桥接异常原样透出，绝不伪装成命中未通过。
        if (!await VerifyHitResultAsync(current, target, point, cancellationToken).ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(220), cancellationToken).ConfigureAwait(false);
            current = await transport.ObserveAsync(current.Query, cancellationToken).ConfigureAwait(false);
            (element, point) = PickClickTarget(current, target, preferCenter: true);
            if (!await VerifyHitResultAsync(current, target, point, cancellationToken).ConfigureAwait(false))
                throw new ExecutorException(BuildHitMissMessage(target, current, point), true);
        }
        await Task.Run(() => input.MoveTo(point), CancellationToken.None).ConfigureAwait(false);

        var fresh = await transport.ObserveAsync(current.Query, cancellationToken).ConfigureAwait(false);
        var (freshElement, _) = TargetElement(fresh, target);
        var freshCenter = BrowserGeometry.ElementCenterOnScreen(freshElement, fresh.Window ?? throw new ExecutorException("页面观察缺少窗口信息"));
        var origHref = element.Attributes.GetValueOrDefault("href");
        var freshHref = freshElement.Attributes.GetValueOrDefault("href");
        var hrefChanged = !string.IsNullOrEmpty(origHref) && !string.Equals(origHref, freshHref, StringComparison.Ordinal);
        if (hrefChanged || element.Text != freshElement.Text || element.Role != freshElement.Role ||
            Math.Abs(center.X - freshCenter.X) > 1 || Math.Abs(center.Y - freshCenter.Y) > 1)
        {
            throw new ExecutorException("鼠标移动后发布目标已变化", true);
        }
        if (!await VerifyHitResultAsync(fresh, target, point, cancellationToken).ConfigureAwait(false))
        {
            // 移鼠标后触发 hover 浮层导致命中点变化：重新以目标可视中心点核验，通过后才点击
            await Task.Delay(TimeSpan.FromMilliseconds(160), cancellationToken).ConfigureAwait(false);
            fresh = await transport.ObserveAsync(current.Query, cancellationToken).ConfigureAwait(false);
            (freshElement, point) = PickClickTarget(fresh, target, preferCenter: true);
            if (!await VerifyHitResultAsync(fresh, target, point, cancellationToken).ConfigureAwait(false))
                throw new ExecutorException(BuildHitMissMessage(target, fresh, point), true);
        }
        await Task.Run(input.ClickCurrent, CancellationToken.None).ConfigureAwait(false);
    }

    private static string BuildHitMissMessage(string target, Observation obs, ScreenPoint point)
    {
        var baseKey = target.Split('#')[0];
        var el = obs.Elements.FirstOrDefault(e => e.Key == baseKey);
        var boundsText = el is null ? "not_found" : $"{el.Bounds.X:0.#},{el.Bounds.Y:0.#} {el.Bounds.Width:0.#}x{el.Bounds.Height:0.#}";
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"目标命中检查失败（target={target}，point=({point.X:0.#},{point.Y:0.#})，elementBounds={boundsText}，innerHeight={obs.Window?.InnerHeight ?? 0:0.#}）");
    }

    private (ElementSnapshot Element, ScreenPoint Point) PickClickTarget(Observation obs, string target, bool preferCenter)
    {
        if (!preferCenter) return RandomTargetElement(obs, target);
        var element = TargetElement(obs, target).Element;
        return (element, BrowserGeometry.VisibleElementCenterOnScreen(element, obs.Window ?? throw new ExecutorException("页面观察缺少窗口信息")));
    }

    private async Task<bool> VerifyHitResultAsync(Observation obs, string target, ScreenPoint point, CancellationToken ct)
    {
        var window = obs.Window ?? throw new ExecutorException("页面观察缺少窗口信息");
        var viewportPoint = BrowserGeometry.ScreenToViewport(point, window);
        return await transport.VerifyTargetAsync(obs.Query, target, viewportPoint.X, viewportPoint.Y, ct).ConfigureAwait(false);
    }

    private async Task VerifyTextTargetAsync(string target, Observation observation, CancellationToken cancellationToken)
    {
        var expected = TargetElement(observation, target).Element;
        var fresh = await transport.ObserveAsync(observation.Query, cancellationToken).ConfigureAwait(false);
        var actual = TargetElement(fresh, target).Element;
        if (!actual.Focused) throw new ExecutorException("点击后文本目标未获得焦点", true);
        if (actual.Value != expected.Value) throw new ExecutorException("点击后文本目标的原内容已变化", true);
    }

    /// <summary>点击或输入前，把目标滚动到视口舒适区（15%–70% 高度），最多滚动 3 次。</summary>
    private async Task<Observation> EnsureComfortablyVisibleAsync(Observation observation, string target, CancellationToken cancellationToken)
    {
        var current = observation;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (element, point) = TargetElement(current, target);
            var window = current.Window ?? throw new ExecutorException("页面观察缺少窗口信息");
            // 小红书详情页评论输入框吸底（中心常在视口 90% 高度处），已完整可见时绝不滚背景 feed 去追舒适区
            if (target.Split('#')[0] == "xhs.pub_comment_input" &&
                element.Bounds.Y >= 0 && element.Bounds.Y + element.Bounds.Height <= window.InnerHeight) return current;
            var center = element.Bounds.Y + element.Bounds.Height / 2;
            var visibleTop = Math.Max(0, element.Bounds.Y);
            var visibleBottom = Math.Min(window.InnerHeight, element.Bounds.Y + element.Bounds.Height);
            var tallElementHasComfortableVisibleArea = element.Bounds.Height > window.InnerHeight * 0.5 &&
                visibleBottom - visibleTop >= 24 && visibleTop <= window.InnerHeight * 0.7 && visibleBottom >= window.InnerHeight * 0.15;
            if (tallElementHasComfortableVisibleArea || (center >= window.InnerHeight * 0.15 && center <= window.InnerHeight * 0.7)) return current;
            var delta = (int)Math.Round(center - window.InnerHeight / 2);
            if (delta == 0) return current;
            await Task.Run(() =>
            {
                input.MoveTo(point);
                input.Scroll(delta);
                Thread.Sleep(350);
            }, cancellationToken).ConfigureAwait(false);
            var fresh = await transport.ObserveAsync(current.Query, cancellationToken).ConfigureAwait(false);
            var (freshElement, _) = TargetElement(fresh, target);
            // 已到页面滚动边界，目标无法再移动，保持当前位置交给命中检查把关。
            if (Math.Abs(freshElement.Bounds.Y - element.Bounds.Y) < 1) return fresh;
            current = fresh;
        }
        return current;
    }

    private void EnsureTargetTab(Observation observation)
    {
        if (observation.TabId is { } tabId) input.EnsureChromeTabActive(tabId);
    }

    private void ExecuteSync(BrowserAction action, Observation observation)
    {
        switch (action.Kind)
        {
            case ActionType.Navigate:
                input.OpenUrl(Require(action.Url));
                break;
            case ActionType.Click:
                input.Click(TargetPoint(observation, Require(action.Target)));
                break;
            case ActionType.TypeText:
                input.Click(TargetPoint(observation, Require(action.Target)));
                input.SelectAll();
                input.TypeText(action.Text ?? "");
                break;
            case ActionType.PasteText:
                input.Click(TargetPoint(observation, Require(action.Target)));
                input.SelectAll();
                input.PasteText(action.Text ?? "");
                break;
            case ActionType.InsertText:
                // 与 PasteText 同理：Unicode 键入会被激活的输入法拦截，粘贴可直达光标处。
                input.PasteText(action.Text ?? "");
                break;
            case ActionType.KeyPress:
                var repeat = action.Repeat ?? 1;
                if (repeat < 1 || repeat > 1000) throw new ExecutorException("按键重复次数无效");
                for (var index = 0; index < repeat; index++) input.KeyPress(Require(action.Key));
                break;
            case ActionType.Hover:
                input.MoveTo(TargetPoint(observation, Require(action.Target)));
                Thread.Sleep(TimeSpan.FromMilliseconds(action.DurationMs ?? 0));
                break;
            case ActionType.Scroll:
                if (action.Target is not null) input.MoveTo(VisibleTargetPoint(observation, action.Target));
                var delta = action.DeltaY ?? throw new ExecutorException("滚动距离缺失");
                if (!double.IsFinite(delta) || delta < int.MinValue || delta > int.MaxValue) throw new ExecutorException("滚动距离无效");
                input.Scroll((int)Math.Round(delta));
                break;
            case ActionType.UploadFiles:
                input.Click(TargetPoint(observation, Require(action.Target)));
                Thread.Sleep(300);
                input.SelectFiles(action.Paths ?? []);
                break;
            default:
                throw new ExecutorException($"不支持的动作：{action.Kind}");
        }
    }

    private static ScreenPoint TargetPoint(Observation observation, string key) => TargetElement(observation, key).Point;

    private static ScreenPoint VisibleTargetPoint(Observation observation, string key)
    {
        var (element, _) = TargetElement(observation, key);
        return BrowserGeometry.VisibleElementCenterOnScreen(element, observation.Window ?? throw new ExecutorException("页面观察缺少窗口信息"));
    }

    private (ElementSnapshot Element, ScreenPoint Point) RandomTargetElement(Observation observation, string key)
    {
        var (element, _) = TargetElement(observation, key);
        var window = observation.Window ?? throw new ExecutorException("页面观察缺少窗口信息");
        if (key.Split('#')[0] == "twitter.dropdown_backdrop")
        {
            var projected = element.DeepCopy();
            projected.Bounds = BrowserGeometry.DropdownBackdropBlankBounds(element.Bounds);
            return (element, BrowserGeometry.RandomElementPointOnScreen(projected, window, _random));
        }
        if (key.Split('#')[0] == "xhs.publish_host")
        {
            var projected = element.DeepCopy();
            projected.Bounds = BrowserGeometry.ClosedShadowPublishButtonBounds(element.Bounds);
            return (element, BrowserGeometry.RandomElementPointOnScreen(projected, window, _random));
        }
        if (key.Split('#')[0] == "xhs.save_draft" && element.Attributes.ContainsKey("save-text") && element.Role != "button")
        {
            var projected = element.DeepCopy();
            projected.Bounds = BrowserGeometry.ClosedShadowSaveDraftButtonBounds(element.Bounds);
            return (element, BrowserGeometry.RandomElementPointOnScreen(projected, window, _random));
        }
        return (element, BrowserGeometry.RandomElementPointOnScreen(element, window, _random));
    }

    private static (ElementSnapshot Element, ScreenPoint Point) TargetElement(Observation observation, string key)
    {
        ElementSnapshot? element;
        if (key.Split('#') is [var baseKey, var rawIndex] && int.TryParse(rawIndex, out var index))
        {
            element = observation.Elements.ElementAtOrDefault(index);
            if (element?.Key != baseKey) throw new ExecutorException($"找不到页面元素：{key}");
        }
        else
        {
            var matches = observation.Elements.Where(candidate => candidate.Key == key).ToArray();
            if (matches.Length != 1) throw new ExecutorException(matches.Length == 0 ? $"找不到页面元素：{key}" : $"页面元素不唯一：{key}", matches.Length > 1);
            element = matches[0];
        }
        if (!element.Visible || !element.Enabled || !element.Safe) throw new ExecutorException($"页面元素当前不可操作：{key}");
        var window = observation.Window ?? throw new ExecutorException("页面观察缺少窗口信息");
        return (element, BrowserGeometry.ElementCenterOnScreen(element, window));
    }

    private static string Require(string? value) => value ?? throw new ExecutorException("动作缺少必要参数");
}
