using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class DiagnosticActionPolicyTests
{
    private static (PlatformSensingService Service, PlatformSensingServiceTests.FakeTransportBridge Transport, SemaphoreSlim Gate, DiagnosticSessionState Cdp) CreateService()
    {
        var registry = new PlatformRegistry([
            new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter(),
            new Moko.Publishing.Twitter.TwitterAdapter(),
            new LocalFixtureAdapter(),
        ]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var gate = new SemaphoreSlim(1, 1);
        var cdp = new DiagnosticSessionState();
        var service = new PlatformSensingService(registry, transport, gate, cdp);
        return (service, transport, gate, cdp);
    }

    private static void UseLiveTab(PlatformSensingServiceTests.FakeTransportBridge transport, string url)
    {
        transport.Tabs = [new BrowserTabInfo { TabId = 1, WindowId = 1, Url = url, Origin = new Uri(url).GetLeftPart(UriPartial.Authority), Active = true, Status = "complete", ObservableByContentScript = true }];
    }

    private static void AllowNonProtectedActions(PlatformSensingServiceTests.FakeTransportBridge transport)
    {
        transport.OnPrimitive = cmd => cmd.Primitive switch
        {
            BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill or BrowserPrimitiveNames.Upload or
            BrowserPrimitiveNames.KeyPress or BrowserPrimitiveNames.Scroll or BrowserPrimitiveNames.Navigate =>
                new BrowserPrimitiveResult { Ok = true, Primitive = cmd.Primitive, TabId = cmd.TabId, Result = new JsonObject { ["executed"] = true } },
            _ => null,
        };
    }

    [Fact]
    public async Task Non_local_state_changes_require_confirmation_and_spoofed_local_url_is_ignored()
    {
        var (service, transport, _, cdp) = CreateService();
        cdp.SetCdpEnabled(true);
        UseLiveTab(transport, "https://x.com/home");
        AllowNonProtectedActions(transport);

        foreach (var primitive in new[] { "click", "fill", "upload", "navigate", "key_press", "evaluate" })
        {
            var result = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
            {
                Primitive = primitive,
                Mode = "diagnostic_cdp",
                TabId = 1,
                Confirmed = false,
                ParamsJson = "{\"url\":\"http://localhost:8765/fake\",\"target\":\".btn\",\"text\":\"x\"}",
            });
            Assert.False(result.Ok, primitive);
            Assert.Equal("confirmation_required", result.Error!.Code);
            Assert.Equal("https://x.com", result.Error.Details!["origin"]!.GetValue<string>());
        }

        // evaluate 在任何情况下也未被放行到浏览器（本切片未开放）
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive != BrowserPrimitiveNames.ListTabs);
    }

    [Fact]
    public async Task Protected_targets_are_blocked_even_when_confirmed_and_focused_enter_is_blocked()
    {
        var (service, transport, _, cdp) = CreateService();
        cdp.SetCdpEnabled(true);
        UseLiveTab(transport, "https://creator.xiaohongshu.com/publish/publish");
        AllowNonProtectedActions(transport);
        transport.NextObservation = new Observation
        {
            Url = "https://creator.xiaohongshu.com/publish/publish",
            TabId = 1,
            Elements =
            [
                new ElementSnapshot { Key = "__diag_protection_target", Bounds = new Rect(10, 10, 80, 30), Safe = true },
                new ElementSnapshot { Key = "__diag_prot_0", Bounds = new Rect(10, 10, 80, 30), Safe = true },
            ],
        };

        var xhsBlocked = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"xhs.publish\"}",
        });
        Assert.Equal("protected_commit_target", xhsBlocked.Error!.Code);

        var segmentBlocked = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"button.ce-btn.bg-red[type=\\\"button\\\"]\"}",
        });
        Assert.Equal("protected_commit_target", segmentBlocked.Error!.Code);

        var geometricBlocked = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "fill",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\".same-button\",\"text\":\"hi\"}",
        });
        Assert.Equal("protected_commit_target", geometricBlocked.Error!.Code);
        Assert.DoesNotContain("click", transport.Invocations.Select(c => c.Primitive));
        Assert.DoesNotContain("fill", transport.Invocations.Select(c => c.Primitive));

        // Twitter ProtectedCommitSelectors 原始 CSS 拦截
        UseLiveTab(transport, "https://x.com/home");
        var tweetBtn = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"[data-testid=\\\"tweetButton\\\"]\"}",
        });
        Assert.Equal("protected_commit_target", tweetBtn.Error!.Code);
        var inlineBtn = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"[data-testid=\\\"tweetButton\\\"], .foo\"}",
        });
        Assert.Equal("protected_commit_target", inlineBtn.Error!.Code);

        // 聚焦保护按钮按 Enter 拦截
        transport.NextObservation = new Observation
        {
            Url = "https://x.com/home",
            TabId = 1,
            Elements = [new ElementSnapshot { Key = "__diag_prot_0", Focused = true, Safe = true }],
        };
        var enterBlocked = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "key_press",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"key\":\"Enter\"}",
        });
        Assert.Equal("protected_commit_target", enterBlocked.Error!.Code);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive is "click" or "fill" or "key_press");
    }

    [Fact]
    public async Task Non_protected_live_click_after_confirmation_and_localhost_without_confirmation_execute()
    {
        var (service, transport, _, cdp) = CreateService();
        cdp.SetCdpEnabled(true);
        UseLiveTab(transport, "https://x.com/home");
        AllowNonProtectedActions(transport);
        transport.NextObservation = new Observation
        {
            Url = "https://x.com/home",
            TabId = 1,
            Elements =
            [
                new ElementSnapshot { Key = "__diag_protection_target", Bounds = new Rect(10, 10, 50, 20), Safe = true },
                new ElementSnapshot { Key = "__diag_prot_0", Bounds = new Rect(600, 600, 50, 20), Safe = true },
            ],
        };

        var live = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\".normal-like\"}",
        });
        Assert.True(live.Ok, live.Error?.Message);
        Assert.Contains("click", transport.Invocations.Select(c => c.Primitive));

        // 本机 localhost fixture 在 CDP 开关开启后无需 Confirmed 直接执行 click/fill/upload
        UseLiveTab(transport, "http://localhost:8765/fixtures/local-editor.html");
        foreach (var p in new[] { "click", "fill", "upload" })
        {
            var res = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
            {
                Primitive = p,
                Mode = "diagnostic_cdp",
                TabId = 1,
                Confirmed = false,
                ParamsJson = "{\"target\":\"#body\",\"text\":\"hi\",\"files\":[\"/tmp/a.png\"]}",
            });
            Assert.True(res.Ok, res.Error?.Message);
        }

        // CDP 开关关闭 -> diagnostic_cdp_disabled 且不隐式开启
        cdp.SetCdpEnabled(false);
        var off = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"#body\"}",
        });
        Assert.Equal("diagnostic_cdp_disabled", off.Error!.Code);
        Assert.False(cdp.IsCdpEnabled);

        // tab_id 必填、目标 tab 关闭、审计记录
        var noTab = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest { Primitive = "click", Mode = "standard", ParamsJson = "{\"target\":\"#a\"}" });
        Assert.Equal("tab_id_required", noTab.Error!.Code);

        var closed = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest { Primitive = "click", Mode = "standard", TabId = 999, ParamsJson = "{\"target\":\"#a\"}" });
        Assert.Equal("target_tab_closed", closed.Error!.Code);

        Assert.NotEmpty(service.GetDiagnosticAuditLog());
    }

    [Fact]
    public async Task Coordinator_delegates_standard_interactions_to_browser_executor_not_cdp()
    {
        var transport = new PrimitiveRecordingTransport();
        var input = new RecordingInput(onPaste: text => transport.CurrentValue = text);
        var executor = new BrowserExecutor(transport, input);
        var cdpSession = new DiagnosticSessionState();
        var coordinator = new BrowserPrimitiveCoordinator(transport, executor, cdpSession);

        var click = await coordinator.InvokePrimitiveAsync(new BrowserPrimitiveCommand
        {
            Primitive = "click",
            Mode = "standard",
            TabId = 7,
            Params = new JsonObject { ["target"] = "#button" },
        });
        Assert.True(click.Ok, click.Error?.Message);
        Assert.Equal(1, input.Clicks);

        var fill = await coordinator.InvokePrimitiveAsync(new BrowserPrimitiveCommand
        {
            Primitive = "fill",
            Mode = "standard",
            TabId = 7,
            Params = new JsonObject { ["target"] = "#title", ["text"] = "可信输入标题" },
        });
        Assert.True(fill.Ok, fill.Error?.Message);
        Assert.Equal("可信输入标题", transport.CurrentValue);
        Assert.True(fill.Result!["readback_matched"]!.GetValue<bool>());

        // 关键：扩展只收到 observe/hit_test 观测请求，从未收到 browser_primitive 写命令
        Assert.Empty(transport.PrimitiveCalls);
        Assert.True(transport.ObserveCalls > 0 && transport.HitTestCalls > 0);
    }

    private sealed class PrimitiveRecordingTransport : IBrowserPrimitiveTransport
    {
        public bool IsConnected => true;
        public string CurrentValue { get; set; } = "旧值";
        public int ObserveCalls { get; private set; }
        public int HitTestCalls { get; private set; }
        public List<BrowserPrimitiveCommand> PrimitiveCalls { get; } = [];

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            ObserveCalls++;
            var key = query.Selectors.FirstOrDefault()?.Key ?? "__moko_primitive_target";
            return Task.FromResult(new Observation
            {
                Url = "http://localhost/page",
                TabId = query.TabId ?? 7,
                CapturedAt = DateTimeOffset.UtcNow,
                Query = query,
                Elements = [new ElementSnapshot { Key = key, Role = "textbox", Text = "", Value = CurrentValue, Bounds = new Rect(100, 100, 300, 40), Visible = true, Enabled = true, Safe = true, Focused = true }],
                Window = new BrowserWindowMetrics(0, 0, 1280, 800, 1280, 720, 1),
            });
        }

        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken)
        {
            HitTestCalls++;
            return Task.FromResult(true);
        }

        public Task<BrowserPrimitiveResult> InvokePrimitiveAsync(BrowserPrimitiveCommand command, CancellationToken cancellationToken = default)
        {
            PrimitiveCalls.Add(command);
            return Task.FromResult(BrowserPrimitiveResult.Failure(command.Primitive, "unexpected", "不应下发 CDP"));
        }

        public Task<ExtensionInfo?> GetExtensionInfoAsync(CancellationToken cancellationToken) => Task.FromResult<ExtensionInfo?>(null);
    }

    private sealed class RecordingInput(Action<string>? onPaste = null) : IInputController
    {
        public int Clicks { get; private set; }
        public void ActivateChrome() { }
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) { }
        public void MoveTo(ScreenPoint point) { }
        public void Click(ScreenPoint point) { Clicks++; }
        public void ClickCurrent() { Clicks++; }
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() { }
        public void PasteText(string text) => onPaste?.Invoke(text);
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }
}
