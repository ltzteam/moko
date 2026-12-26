using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class DiagnosticsLabViewModelTests
{
    private sealed class QueueInteractions : IUserInteractions
    {
        public Queue<bool> Answers { get; } = new();
        public List<string> Messages { get; } = [];
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel)
        {
            Messages.Add(title + "\n" + message);
            return Task.FromResult(Answers.Count > 0 ? Answers.Dequeue() : false);
        }
        public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private static (DiagnosticsViewModel Vm, PlatformSensingServiceTests.FakeTransportBridge Transport, DiagnosticSessionState Cdp, QueueInteractions Interactions) Build()
    {
        var transport = new PlatformSensingServiceTests.FakeTransportBridge
        {
            Tabs = [new BrowserTabInfo { TabId = 1, WindowId = 1, Url = "https://x.com/home", Origin = "https://x.com", Active = true, Status = "complete" }],
        };
        transport.OnPrimitive = cmd => cmd.Primitive switch
        {
            BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill or BrowserPrimitiveNames.Upload or BrowserPrimitiveNames.KeyPress =>
                new BrowserPrimitiveResult { Ok = true, Primitive = cmd.Primitive, TabId = cmd.TabId, Result = new JsonObject { ["clicked"] = true } },
            _ => null,
        };
        var registry = new PlatformRegistry([
            new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter(),
            new Moko.Publishing.Twitter.TwitterAdapter(),
            new LocalFixtureAdapter(),
        ]);
        var gate = new SemaphoreSlim(1, 1);
        var cdp = new DiagnosticSessionState();
        var sensing = new PlatformSensingService(registry, transport, gate, cdp);
        var interactions = new QueueInteractions();
        var executor = new BrowserExecutor(transport, new DummyInput());
        var vm = new DiagnosticsViewModel(new SerialRunner(gate: gate), executor, interactions, sensing, transport, null, gate, registry, null, cdp);
        return (vm, transport, cdp, interactions);
    }

    [Fact]
    public async Task Cdp_toggle_defaults_off_requires_confirmation_and_disconnect_sends_session_cleanup()
    {
        var (vm, transport, cdp, interactions) = Build();
        Assert.False(vm.CdpEnabled);
        Assert.False(cdp.IsCdpEnabled);
        Assert.False(new DiagnosticSessionState().IsCdpEnabled, "CDP 状态只存在内存会话对象中");

        interactions.Answers.Enqueue(false);
        await vm.EnableCdpDiagnosticsAsync();
        Assert.False(vm.CdpEnabled);
        Assert.False(cdp.IsCdpEnabled);

        interactions.Answers.Enqueue(true);
        await vm.EnableCdpDiagnosticsAsync();
        Assert.True(vm.CdpEnabled);
        Assert.True(cdp.IsCdpEnabled);
        Assert.Contains("断开全部调试器", vm.CdpBannerText);
        Assert.Contains(interactions.Messages, m => m.Contains("正在调试此浏览器") && m.Contains("取消"));

        await vm.DisconnectAllDebuggersAsync();
        Assert.False(vm.CdpEnabled);
        Assert.False(cdp.IsCdpEnabled);
        Assert.Equal(1, transport.ClosedSessionCalls);
    }

    [Fact]
    public async Task Lab_live_click_confirms_via_modal_cancel_sends_nothing_confirm_runs()
    {
        var (vm, transport, cdp, interactions) = Build();
        cdp.SetCdpEnabled(true);
        vm.CdpEnabled = true;
        await vm.RefreshTabsAsync();
        vm.LabMode = "diagnostic_cdp";
        vm.SelectedLabPrimitive = "click";
        vm.LabParamsJson = "{\"target\":\".normal-like\"}";
        transport.NextObservation = new Observation
        {
            Url = "https://x.com/home",
            TabId = 1,
            Elements =
            [
                new ElementSnapshot { Key = "__diag_protection_target", Bounds = new Rect(10, 10, 50, 20), Safe = true },
                new ElementSnapshot { Key = "__diag_prot_0", Bounds = new Rect(700, 700, 50, 20), Safe = true },
            ],
        };

        interactions.Answers.Enqueue(false);
        await vm.RunLabPrimitiveAsync();
        Assert.Single(interactions.Messages);
        Assert.Contains("https://x.com", interactions.Messages[0], StringComparison.Ordinal);
        Assert.Equal("confirmation_required", vm.LabErrorCode);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "click");

        interactions.Answers.Enqueue(true);
        await vm.RunLabPrimitiveAsync();
        Assert.Equal(2, interactions.Messages.Count);
        Assert.Single(transport.Invocations, c => c.Primitive == "click");
        Assert.Contains("\"ok\": true", vm.LabResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lab_protected_commit_target_shows_hard_block_warning_even_after_confirm()
    {
        var (vm, transport, cdp, interactions) = Build();
        cdp.SetCdpEnabled(true);
        await vm.RefreshTabsAsync();
        vm.LabMode = "diagnostic_cdp";
        vm.SelectedLabPrimitive = "click";
        vm.LabParamsJson = "{\"target\":\"[data-testid=\\\"tweetButton\\\"]\"}";
        interactions.Answers.Enqueue(true);

        await vm.RunLabPrimitiveAsync();
        Assert.Equal("protected_commit_target", vm.LabErrorCode);
        Assert.Contains("拦截", vm.ResultTitle);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "click");
    }

    private sealed class DummyInput : IInputController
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
