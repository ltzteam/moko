using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ReviewHardeningTests
{
    private const string LiveXhsUrl = "https://creator.xiaohongshu.com/publish/publish";

    [Fact]
    public async Task At_ref_targets_cannot_bypass_protected_commit_hard_block_and_fail_closed_when_unverifiable()
    {
        var registry = new PlatformRegistry([new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter(), new LocalFixtureAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        transport.Tabs = [new BrowserTabInfo { TabId = 1, WindowId = 1, Url = LiveXhsUrl, Origin = "https://creator.xiaohongshu.com", Active = true, Status = "complete" }];
        var cdp = new DiagnosticSessionState();
        cdp.SetCdpEnabled(true);
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1), cdp);

        var mode = "protected";
        transport.OnPrimitive = cmd =>
        {
            if (cmd.Primitive == BrowserPrimitiveNames.Snapshot && cmd.Params["target_check"] is not null)
            {
                return mode switch
                {
                    "protected" => new BrowserPrimitiveResult { Ok = true, Primitive = "snapshot", Result = new JsonObject { ["matches"] = true } },
                    "safe" => new BrowserPrimitiveResult { Ok = true, Primitive = "snapshot", Result = new JsonObject { ["matches"] = false } },
                    "stale" => BrowserPrimitiveResult.Failure("snapshot", "stale_ref", "ref 过期", cmd.TabId),
                    _ => BrowserPrimitiveResult.Failure("snapshot", "unsupported_primitive", "旧扩展不支持", cmd.TabId),
                };
            }
            if (cmd.Primitive is BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill)
                return new BrowserPrimitiveResult { Ok = true, Primitive = cmd.Primitive, Result = new JsonObject { ["clicked"] = true } };
            return null;
        };

        // 1. @e ref 匹配保护目标 -> 硬拦截
        var blocked = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"@e1\"}",
        });
        Assert.Equal("protected_commit_target", blocked.Error!.Code);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "click");

        // 2. 非保护 @e ref -> 放行
        mode = "safe";
        var safe = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"@e2\"}",
        });
        Assert.True(safe.Ok, safe.Error?.Message);
        Assert.Single(transport.Invocations, c => c.Primitive == "click");

        // 3. @e ref stale -> stale_ref 且不执行
        transport.Invocations.Clear();
        mode = "stale";
        var stale = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"@e-old\"}",
        });
        Assert.Equal("stale_ref", stale.Error!.Code);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "click");

        // 4. @e ref 无法核验（target_check 不支持） -> fail closed 不执行
        mode = "unsupported";
        var unverifiable = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            ParamsJson = "{\"target\":\"@e3\"}",
        });
        Assert.Equal("protected_check_unavailable", unverifiable.Error!.Code);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "click");
    }

    [Fact]
    public async Task Diagnostic_actions_enter_shared_browser_gate_and_return_browser_busy_when_occupied()
    {
        var registry = new PlatformRegistry([new LocalFixtureAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge
        {
            Tabs = [new BrowserTabInfo { TabId = 1, WindowId = 1, Url = "http://localhost:8765/fixtures/local-editor.html", Origin = "http://localhost:8765", Active = true, Status = "complete" }],
        };
        transport.OnPrimitive = cmd => cmd.Primitive == "click"
            ? new BrowserPrimitiveResult { Ok = true, Primitive = "click", Result = new JsonObject { ["ok"] = 1 } }
            : null;
        var cdp = new DiagnosticSessionState();
        cdp.SetCdpEnabled(true);
        var gate = new SemaphoreSlim(1, 1);
        var service = new PlatformSensingService(registry, transport, gate, cdp);

        await gate.WaitAsync();
        try
        {
            var result = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
            {
                Primitive = "click",
                Mode = "diagnostic_cdp",
                TabId = 1,
                Confirmed = false,
                ParamsJson = "{\"target\":\"#b\"}",
            });
            Assert.False(result.Ok);
            Assert.Equal("browser_busy", result.Error!.Code);
            Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "click");
        }
        finally { gate.Release(); }

        var afterRelease = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = false,
            ParamsJson = "{\"target\":\"#b\"}",
        });
        Assert.True(afterRelease.Ok, afterRelease.Error?.Message);
    }

    [Fact]
    public async Task Coordinator_cdp_gate_is_fail_closed_when_session_object_missing()
    {
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var coordinatorWithoutSession = new BrowserPrimitiveCoordinator(transport, executor: null, cdpSession: null);
        var result = await coordinatorWithoutSession.InvokePrimitiveAsync(new BrowserPrimitiveCommand
        {
            Primitive = "click",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Params = new JsonObject { ["target"] = "#a" },
        });
        Assert.False(result.Ok);
        Assert.Equal("diagnostic_cdp_disabled", result.Error!.Code);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "click");
    }

    [Fact]
    public async Task SubmitControls_reports_disabled_submit_even_when_selector_exclude_marks_safe_false()
    {
        var registry = new PlatformRegistry([new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var cdp = new DiagnosticSessionState();
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1), cdp);
        transport.NextObservation = new Observation
        {
            Url = LiveXhsUrl,
            TabId = 1,
            Title = "editor",
            Elements =
            [
                new ElementSnapshot { Key = "xhs.title", Role = "textbox", Value = "t", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(10, 10, 100, 20) },
                new ElementSnapshot { Key = "xhs.body", Role = "textbox", Value = "b", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(10, 40, 100, 20) },
                new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = false, Safe = false, Bounds = new Rect(10, 80, 80, 30) },
            ],
            Viewport = new Viewport(1280, 800),
        };

        var result = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        var compose = result.Features.Single(f => f.FeatureId == "compose.post");
        Assert.Equal("ready", compose.Availability);
        var submit = compose.SubmitControls.Single(s => s.Key == "xhs.publish");
        Assert.Equal(1, submit.MatchCount);
        Assert.Equal(false, submit.Enabled);
    }

    [Fact]
    public async Task Settings_page_shows_cdp_badge_and_disconnects_all_debuggers()
    {
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var cdp = new DiagnosticSessionState();
        cdp.SetCdpEnabled(true);
        var vm = new SettingsViewModel(new DummyKeyStore(), transport, new DummyInteractions(), cdpSession: cdp);
        Assert.True(vm.IsCdpSessionEnabled);
        Assert.Contains("断开全部调试器", vm.CdpSessionBanner);

        await vm.DisconnectAllDebuggersCommand.ExecuteAsync(null);
        Assert.False(cdp.IsCdpEnabled);
        Assert.False(vm.IsCdpSessionEnabled);
        Assert.True(transport.ClosedSessionCalls >= 1);
    }

    private sealed class DummyKeyStore : IApiKeyStore
    {
        public bool IsConfigured() => false;
        public void SaveApiKey(string apiKey) { }
        public void Clear() { }
    }

    private sealed class DummyInteractions : IUserInteractions
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel) => Task.FromResult(true);
        public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
