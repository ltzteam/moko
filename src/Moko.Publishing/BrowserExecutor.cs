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
        var viewportX = window.ScreenX + (window.OuterWidth - window.InnerWidth) / 2;
        var viewportY = window.ScreenY + window.OuterHeight - window.InnerHeight;
        return new ScreenPoint(
            viewportX + element.Bounds.X + element.Bounds.Width / 2,
            viewportY + element.Bounds.Y + element.Bounds.Height / 2);
    }
}

public interface IObservationTransport
{
    bool IsConnected { get; }
    Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken);
    Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken);
}

public sealed class BrowserExecutor(IObservationTransport transport, IInputController input) : IEffectExecutor
{
    public async Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(() =>
        {
            input.ActivateChrome();
            if (entryUrl is not null)
            {
                input.OpenUrl(entryUrl);
                Thread.Sleep(750);
            }
        }, CancellationToken.None).ConfigureAwait(false);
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
            await VerifiedClickAsync(Require(action.Target), observation, cancellationToken).ConfigureAwait(false);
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

        cancellationToken.ThrowIfCancellationRequested();
        EnsureTargetTab(observation);
        await Task.Run(() => ExecuteSync(action, observation), CancellationToken.None).ConfigureAwait(false);
    }

    public Task AfterActionAsync(CancellationToken cancellationToken) =>
        Task.Run(input.RestoreClipboardAfterPaste, CancellationToken.None);

    private async Task VerifiedClickAsync(string target, Observation observation, CancellationToken cancellationToken)
    {
        EnsureTargetTab(observation);
        var current = await EnsureComfortablyVisibleAsync(observation, target, cancellationToken).ConfigureAwait(false);
        var (element, point) = TargetElement(current, target);
        await VerifyHitAsync(current, target, element, cancellationToken).ConfigureAwait(false);
        await Task.Run(() => input.MoveTo(point), CancellationToken.None).ConfigureAwait(false);

        var fresh = await transport.ObserveAsync(current.Query, cancellationToken).ConfigureAwait(false);
        var (freshElement, freshPoint) = TargetElement(fresh, target);
        if (element.Text != freshElement.Text || element.Role != freshElement.Role ||
            Math.Abs(point.X - freshPoint.X) > 1 || Math.Abs(point.Y - freshPoint.Y) > 1)
        {
            throw new ExecutorException("鼠标移动后发布目标已变化", true);
        }
        await VerifyHitAsync(fresh, target, freshElement, cancellationToken).ConfigureAwait(false);
        await Task.Run(input.ClickCurrent, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>点击或输入前，把目标滚动到视口舒适区（15%–70% 高度），最多滚动 3 次。</summary>
    private async Task<Observation> EnsureComfortablyVisibleAsync(Observation observation, string target, CancellationToken cancellationToken)
    {
        var current = observation;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (element, point) = TargetElement(current, target);
            var window = current.Window ?? throw new ExecutorException("页面观察缺少窗口信息");
            var center = element.Bounds.Y + element.Bounds.Height / 2;
            if (center >= window.InnerHeight * 0.15 && center <= window.InnerHeight * 0.7) return current;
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

    private async Task VerifyHitAsync(Observation observation, string target, ElementSnapshot element, CancellationToken cancellationToken)
    {
        var hit = await transport.VerifyTargetAsync(
            observation.Query,
            target,
            element.Bounds.X + element.Bounds.Width / 2,
            element.Bounds.Y + element.Bounds.Height / 2,
            cancellationToken).ConfigureAwait(false);
        if (!hit) throw new ExecutorException("目标命中检查失败", true);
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
                input.KeyPress(Require(action.Key));
                break;
            case ActionType.Hover:
                input.MoveTo(TargetPoint(observation, Require(action.Target)));
                Thread.Sleep(TimeSpan.FromMilliseconds(action.DurationMs ?? 0));
                break;
            case ActionType.Scroll:
                if (action.Target is not null) input.MoveTo(TargetPoint(observation, action.Target));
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
