using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class DiagnosticsSensingViewModelTests : IDisposable
{
    private readonly string _evidenceDir = Path.Combine(Path.GetTempPath(), $"moko-evidence-{Guid.NewGuid():N}");
    private const string EditorUrl = "https://creator.xiaohongshu.com/publish/publish";

    public void Dispose()
    {
        try { Directory.Delete(_evidenceDir, true); } catch { }
    }

    private sealed class ScriptedInteractions : IUserInteractions
    {
        public Queue<bool> ConfirmResults { get; } = new();
        public List<(string Title, string Message, string Label)> ConfirmCalls { get; } = [];
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel)
        {
            ConfirmCalls.Add((title, message, confirmLabel));
            return Task.FromResult(ConfirmResults.Count > 0 ? ConfirmResults.Dequeue() : false);
        }
        public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private (DiagnosticsViewModel Vm, PlatformSensingServiceTests.FakeTransportBridge Transport, ScriptedInteractions Interactions, DiagnosticEvidenceStore Evidence, List<string> Revealed) CreateVm()
    {
        var transport = new PlatformSensingServiceTests.FakeTransportBridge
        {
            Tabs = [new BrowserTabInfo { TabId = 5, WindowId = 1, Title = "小红书创作", Url = EditorUrl + "?token=secret-query-99", Origin = "https://creator.xiaohongshu.com", Active = true, Status = "complete" }],
        };
        transport.NextObservation = MakeEditorObs(EditorUrl);
        var registry = new PlatformRegistry([new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter(), new Moko.Publishing.Twitter.TwitterAdapter(), new LocalFixtureAdapter()]);
        var gate = new SemaphoreSlim(1, 1);
        var cdp = new DiagnosticSessionState();
        var service = new PlatformSensingService(registry, transport, gate, cdp);
        var evidence = new DiagnosticEvidenceStore(_evidenceDir);
        var interactions = new ScriptedInteractions();
        var revealed = new List<string>();
        var executor = new BrowserExecutor(transport, new NoopInput());
        var vm = new DiagnosticsViewModel(new SerialRunner(gate: gate), executor, interactions, service, transport, evidence, gate, registry, revealed.Add)
        {
            SelectedExpectedPlatform = new SensingPlatformOption("xiaohongshu", "小红书图文"),
        };
        return (vm, transport, interactions, evidence, revealed);
    }

    private static Observation MakeEditorObs(string url) => new()
    {
        Url = url,
        Title = "秘密页面标题",
        TabId = 5,
        CapturedAt = DateTimeOffset.UtcNow,
        Elements =
        [
            new ElementSnapshot { Key = "xhs.title", Role = "textbox", Text = "秘密标题", Value = "秘密正文标题XYZ", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(10, 10, 100, 30) },
            new ElementSnapshot { Key = "xhs.body", Role = "textbox", Text = "秘密正文内容", Value = "秘密正文内容BODY", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(10, 60, 300, 80) },
            new ElementSnapshot { Key = "xhs.file", Role = "file", Text = "", Value = "", Visible = false, Enabled = true, Safe = true, Bounds = new Rect(0, 0, 0, 0) },
        ],
        Viewport = new Viewport(1280, 800),
        Window = new BrowserWindowMetrics(0, 30, 1280, 850, 1280, 800, 2),
    };

    [Fact]
    public async Task Read_only_inspection_and_selector_verification_update_rows_and_filters()
    {
        var (vm, _, _, _, _) = CreateVm();
        await vm.RefreshExtensionPanelAsync();
        Assert.NotEmpty(vm.TabOptions);
        Assert.Equal(5UL, vm.SelectedTab!.TabId);
        Assert.Equal("扩展已连接", vm.ExtensionStatusText);

        await vm.InspectSensingAsync();
        Assert.False(vm.Busy);
        Assert.NotEmpty(vm.FeatureRows);
        Assert.Contains("小红书", vm.PlatformBadgeText);
        Assert.Contains("真实平台", vm.EnvironmentBadgeText);
        Assert.NotNull(vm.LastInspection);

        await vm.VerifySelectorsSenseAsync();
        Assert.False(vm.Busy);
        Assert.NotEmpty(vm.SelectorRows);
        Assert.Equal("applicable", vm.SelectorRows.First(s => s.Key == "xhs.title").Applicability);
    }

    [Fact]
    public async Task Selector_filter_changes_visible_rows()
    {
        var (vm, transport, _, _, _) = CreateVm();
        // 制造混合 selector 结果：missing 与 ok
        vm.SelectedExpectedPlatform = new SensingPlatformOption("xiaohongshu", "小红书图文");
        transport.NextObservation = new Observation
        {
            Url = EditorUrl,
            Title = "t",
            TabId = 5,
            Elements = [new ElementSnapshot { Key = "xhs.title", Visible = true, Enabled = true, Safe = true, Text = "t", Bounds = new Rect(0, 0, 50, 20) }],
            Viewport = new Viewport(1280, 800),
            Window = new BrowserWindowMetrics(0, 30, 1280, 850, 1280, 800, 2),
        };
        await vm.VerifySelectorsSenseAsync();
        Assert.Equal(vm.SelectorRows.Count, vm.VisibleSelectorRows.Count);

        vm.SelectedSelectorFilter = "未命中";
        Assert.NotEmpty(vm.VisibleSelectorRows);
        Assert.All(vm.VisibleSelectorRows, s => Assert.Equal("missing", s.Status));

        vm.SelectedSelectorFilter = "全部";
        Assert.Equal(vm.SelectorRows.Count, vm.VisibleSelectorRows.Count);
    }

    [Fact]
    public async Task Busy_prevents_concurrent_reentry_and_cancel_cancels_token_and_resets()
    {
        var (vm, transport, _, _, _) = CreateVm();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observeCount = 0;
        transport.AsyncObserve = async (_, ct) =>
        {
            Interlocked.Increment(ref observeCount);
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            await blockRelease.Task;
            return MakeEditorObs(EditorUrl);
        };

        var first = vm.InspectSensingAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(vm.Busy);

        // Busy 期间重复点击不会重入
        await vm.InspectSensingAsync();
        Assert.Equal(1, Volatile.Read(ref observeCount));

        vm.CancelCommand.Execute(null);
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(vm.Busy);
        Assert.Equal("已取消", vm.ResultTitle);
    }

    [Fact]
    public async Task Screenshot_evidence_saved_with_0600_permissions_and_permission_error_mentions_cdp()
    {
        var (vm, transport, _, evidence, revealed) = CreateVm();
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        transport.OnPrimitive = cmd => cmd.Primitive == BrowserPrimitiveNames.Screenshot
            ? new BrowserPrimitiveResult { Ok = true, Primitive = "screenshot", TabId = cmd.TabId, Result = new JsonObject { ["data_base64"] = Convert.ToBase64String(pngBytes), ["mime_type"] = "image/png", ["width"] = 1, ["height"] = 1 } }
            : null;

        await vm.CaptureScreenshotEvidenceAsync();
        Assert.False(string.IsNullOrWhiteSpace(vm.LastScreenshotPath));
        Assert.True(File.Exists(vm.LastScreenshotPath));
        Assert.StartsWith(evidence.RootDirectory, vm.LastScreenshotPath, StringComparison.Ordinal);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(vm.LastScreenshotPath));
        }

        await vm.RevealScreenshotAsync();
        Assert.Single(revealed);
        Assert.Equal(vm.LastScreenshotPath, revealed[0]);

        transport.OnPrimitive = cmd => cmd.Primitive == BrowserPrimitiveNames.Screenshot
            ? BrowserPrimitiveResult.Failure("screenshot", "screenshot_permission_unavailable", "权限不足，需 all_urls", cmd.TabId)
            : null;
        await vm.CaptureScreenshotEvidenceAsync();
        Assert.Contains("CDP", vm.ResultMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Redacted_export_excludes_query_text_storage_and_absolute_screenshot_path()
    {
        var (vm, transport, _, _, _) = CreateVm();
        var tinyPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
        transport.OnPrimitive = cmd => cmd.Primitive == BrowserPrimitiveNames.Screenshot
            ? new BrowserPrimitiveResult { Ok = true, Primitive = "screenshot", Result = new JsonObject { ["data_base64"] = tinyPng, ["mime_type"] = "image/jpeg", ["width"] = 1, ["height"] = 1 } }
            : null;
        await vm.CaptureScreenshotEvidenceAsync();
        await vm.InspectSensingAsync();
        await vm.VerifySelectorsSenseAsync();
        await vm.ExportSensingSummaryAsync();

        Assert.NotNull(vm.LastExportedSummaryPath);
        var raw = await File.ReadAllTextAsync(vm.LastExportedSummaryPath!);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
        Assert.True(root.TryGetProperty("platform", out _));
        Assert.True(root.TryGetProperty("page_state", out _));
        Assert.True(root.TryGetProperty("features", out _));
        Assert.True(root.TryGetProperty("selectors", out _));
        Assert.True(root.TryGetProperty("duration_ms", out _));

        Assert.DoesNotContain("secret-query-99", raw);
        Assert.DoesNotContain("token", raw);
        Assert.DoesNotContain("秘密正文内容", raw);
        Assert.DoesNotContain("秘密页面标题", raw);
        Assert.DoesNotContain("sample_text", raw);
        Assert.DoesNotContain(_evidenceDir, raw);
        Assert.True(root.TryGetProperty("screenshot_file_name", out _));
        Assert.DoesNotContain(vm.LastScreenshotPath!, raw);
    }

    private sealed class NoopInput : IInputController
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
