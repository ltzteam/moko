using System.Diagnostics;
using System.Runtime.InteropServices;
using Moko.Publishing;

namespace Moko.MacOS;

public sealed class MacInputController : IInputController
{
    private readonly object _clipboardLock = new();
    private ClipboardSnapshot? _clipboardSnapshot;

    public void ActivateChrome() => Run("open", "-a", "Google Chrome");

    public void EnsureChromeFrontmost()
    {
        var result = Capture("osascript", "-e", "tell application \"System Events\" to get name of first application process whose frontmost is true");
        if (!string.Equals(result.Trim(), "Google Chrome", StringComparison.Ordinal))
        {
            throw new ExecutorException("Chrome 已失去前台焦点，请人工接管", true);
        }
    }

    public void EnsureChromeTabActive(ulong tabId)
    {
        EnsureChromeFrontmost();
        var active = Capture("osascript", "-e", "tell application \"Google Chrome\" to return id of active tab of front window").Trim();
        if (active != tabId.ToString())
        {
            throw new ExecutorException("绑定的发布标签未处于活动状态，请人工接管", true);
        }
    }

    public void ActivateChromeTab(ulong tabId)
    {
        ActivateChrome();
        var script = $$"""
            tell application "Google Chrome"
              activate
              repeat with w in windows
                set tabIndex to 0
                repeat with t in tabs of w
                  set tabIndex to tabIndex + 1
                  if (id of t as text) is "{{tabId}}" then
                    set active tab index of w to tabIndex
                    set index of w to 1
                    return "ok"
                  end if
                end repeat
              end repeat
              return "missing"
            end tell
            """;
        var result = Capture("osascript", "-e", script).Trim();
        if (result != "ok") throw new ExecutorException("原生文件选择后找不到原上传标签", true);
        EnsureChromeTabActive(tabId);
    }

    public void OpenUrl(string url)
    {
        if (!url.StartsWith("https://", StringComparison.Ordinal) && !url.StartsWith("http://", StringComparison.Ordinal))
        {
            throw new ExecutorException("只允许打开 HTTP(S) 地址");
        }
        Run("open", "-a", "Google Chrome", url);
    }

    public void NavigateInPlace(string url, ulong? tabId = null)
    {
        if (!url.StartsWith("https://", StringComparison.Ordinal) && !url.StartsWith("http://", StringComparison.Ordinal))
        {
            throw new ExecutorException("只允许打开 HTTP(S) 地址");
        }
        ActivateChrome();
        if (tabId is { } tid) ActivateChromeTab(tid);
        else EnsureChromeFrontmost();
        // Cmd+L 聚焦并全选地址栏，粘贴目标 URL 后回车，在当前标签页原地导航，避免 open -a 反复新开标签页
        KeyChord(37, Command);
        Thread.Sleep(100);
        PasteText(url);
        Thread.Sleep(60);
        KeyPress("Enter");
    }

    public void MoveTo(ScreenPoint point)
    {
        EnsureChromeFrontmost();
        var start = CurrentPoint();
        for (var step = 1; step <= 12; step++)
        {
            var ratio = step / 12d;
            PostMouse(5, new CGPoint(start.X + (point.X - start.X) * ratio, start.Y + (point.Y - start.Y) * ratio));
            Thread.Sleep(4);
        }
    }

    public void Click(ScreenPoint point)
    {
        MoveTo(point);
        ClickCurrent();
    }

    public void ClickCurrent()
    {
        EnsureChromeFrontmost();
        var point = CurrentPoint();
        PostMouse(1, point);
        PostMouse(2, point);
    }

    public unsafe void TypeText(string text)
    {
        EnsureChromeFrontmost();
        var down = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, true);
        var up = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, false);
        try
        {
            fixed (char* unicode = text)
            {
                CGEventKeyboardSetUnicodeString(down, (nuint)text.Length, unicode);
                CGEventKeyboardSetUnicodeString(up, (nuint)text.Length, unicode);
            }
            CGEventPost(0, down);
            CGEventPost(0, up);
        }
        finally
        {
            CFRelease(down);
            CFRelease(up);
        }
    }

    public void KeyPress(string key)
    {
        EnsureChromeFrontmost();
        if (key == "MoveToEnd")
        {
            KeyChord(125, Command);
            return;
        }
        ushort code = key switch
        {
            "ArrowDown" => (ushort)125,
            "Enter" => 36,
            "Backspace" => 51,
            "Escape" => 53,
            _ => throw new ExecutorException($"不支持的按键：{key}"),
        };
        KeyChord(code, 0);
    }

    public void SelectAll() => KeyChord(0, Command);

    public void PasteText(string text)
    {
        EnsureChromeFrontmost();
        string? previous;
        try { previous = Capture("pbpaste"); } catch { previous = null; }
        WriteClipboard(text);
        lock (_clipboardLock) _clipboardSnapshot = new ClipboardSnapshot(previous, text);
        KeyChord(9, Command);
    }

    public void RestoreClipboardAfterPaste()
    {
        ClipboardSnapshot? snapshot;
        lock (_clipboardLock)
        {
            snapshot = _clipboardSnapshot;
            _clipboardSnapshot = null;
        }
        if (snapshot is null) return;
        // 给 Chrome renderer 留出处理粘贴事件的时间，再恢复用户原剪贴板。
        Thread.Sleep(250);
        string current;
        try { current = Capture("pbpaste"); } catch { return; }
        if (current == snapshot.PastedText && snapshot.PreviousText is not null) WriteClipboard(snapshot.PreviousText);
    }

    public void Scroll(int deltaY)
    {
        EnsureChromeFrontmost();
        foreach (var step in SplitScrollDelta(deltaY))
        {
            var scroll = CGEventCreateScrollWheelEvent(IntPtr.Zero, 0, 1, ToNativeWheelDelta(step));
            try { CGEventPost(0, scroll); } finally { CFRelease(scroll); }
            Thread.Sleep(16);
        }
    }

    internal static IReadOnlyList<int> SplitScrollDelta(int deltaY)
    {
        if (deltaY == 0) return [];
        const int count = 24;
        var result = new List<int>(count);
        var previous = 0;
        for (var index = 1; index <= count; index++)
        {
            var next = (int)Math.Round((double)deltaY * index / count);
            var step = next - previous;
            previous = next;
            if (step != 0) result.Add(step);
        }
        return result;
    }

    // CGEvent 的 wheel1 与页面 scrollY 的增长方向相反。
    internal static int ToNativeWheelDelta(int deltaY) => checked(-deltaY);

    public void SelectFiles(IReadOnlyList<string> paths)
    {
        EnsureChromeFrontmost();
        if (paths.Count != 1) throw new ExecutorException("原生上传每次只接受一个文件");
        var path = paths[0];
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new ExecutorException("上传文件不存在或不是绝对路径");
        WaitForOpenPanel();
        KeyChord(5, Command | Shift);
        Thread.Sleep(150);
        PasteText(path);
        KeyChord(36, 0);
        Thread.Sleep(800);
        KeyChord(36, 0);
        WaitForOpenPanelClosed();
    }

    private static CGPoint CurrentPoint()
    {
        var cursor = CGEventCreate(IntPtr.Zero);
        try { return CGEventGetLocation(cursor); } finally { CFRelease(cursor); }
    }

    private static void PostMouse(uint type, CGPoint point)
    {
        var mouse = CGEventCreateMouseEvent(IntPtr.Zero, type, point, 0);
        try { CGEventPost(0, mouse); } finally { CFRelease(mouse); }
    }

    private static void KeyChord(ushort keyCode, ulong flags)
    {
        var down = CGEventCreateKeyboardEvent(IntPtr.Zero, keyCode, true);
        var up = CGEventCreateKeyboardEvent(IntPtr.Zero, keyCode, false);
        try
        {
            CGEventSetFlags(down, flags);
            CGEventSetFlags(up, flags);
            CGEventPost(0, down);
            CGEventPost(0, up);
        }
        finally
        {
            CFRelease(down);
            CFRelease(up);
        }
    }

    private static void WaitForOpenPanel()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (IsOpenPanelPresent()) return;
            Thread.Sleep(100);
        }
        throw new ExecutorException("原生文件选择框未出现，请人工检查上传控件", true);
    }

    private static void WaitForOpenPanelClosed()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (!IsOpenPanelPresent()) return;
            if (attempt == 10) KeyChord(36, 0);
            Thread.Sleep(100);
        }
        throw new ExecutorException("原生文件选择框未关闭，请人工确认文件选择", true);
    }

    private static bool IsOpenPanelPresent()
    {
        var status = Capture("osascript", "-e", "tell application \"System Events\" to tell process \"Google Chrome\" to {get name of every window, get exists sheet 1 of front window}");
        return status.Contains("true", StringComparison.OrdinalIgnoreCase) || status.Contains("Open", StringComparison.OrdinalIgnoreCase) || status.Contains("Choose Files", StringComparison.OrdinalIgnoreCase) || status.Contains("选择图片", StringComparison.Ordinal) || status.Contains("打开", StringComparison.Ordinal);
    }

    private static void WriteClipboard(string text)
    {
        var start = new ProcessStartInfo("pbcopy") { RedirectStandardInput = true, UseShellExecute = false };
        using var process = Process.Start(start) ?? throw new ExecutorException("无法写入剪贴板");
        process.StandardInput.Write(text);
        process.StandardInput.Close();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new ExecutorException("无法写入剪贴板");
    }

    private static void Run(string file, params string[] arguments)
    {
        var result = Capture(file, arguments);
        _ = result;
    }

    private static string Capture(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new ExecutorException($"无法启动 {file}");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new ExecutorException($"{file} 执行失败：{error.Trim()}");
        return output;
    }

    private sealed record ClipboardSnapshot(string? PreviousText, string PastedText);

    private const ulong Command = 0x100000;
    private const ulong Shift = 0x20000;

    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint
    {
        public double X;
        public double Y;
        public CGPoint(double x, double y) { X = x; Y = y; }
    }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGEventCreate(IntPtr source);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern CGPoint CGEventGetLocation(IntPtr eventRef);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, CGPoint position, uint mouseButton);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, bool keyDown);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGEventCreateScrollWheelEvent(IntPtr source, uint units, uint wheelCount, int wheel1);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGEventSetFlags(IntPtr eventRef, ulong flags);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern unsafe void CGEventKeyboardSetUnicodeString(IntPtr eventRef, nuint stringLength, char* unicodeString);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGEventPost(uint tap, IntPtr eventRef);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr value);
}
