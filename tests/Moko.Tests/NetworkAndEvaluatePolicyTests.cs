using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class NetworkAndEvaluatePolicyTests
{
    private const string LiveUrl = "https://x.com/home";
    private const string LocalUrl = "http://localhost:8765/fixtures/local-editor.html";

    private static (PlatformSensingService Service, PlatformSensingServiceTests.FakeTransportBridge Transport, DiagnosticSessionState Cdp, SemaphoreSlim Gate) Build()
    {
        var registry = new PlatformRegistry([
            new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter(),
            new Moko.Publishing.Twitter.TwitterAdapter(),
            new LocalFixtureAdapter(),
        ]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var cdp = new DiagnosticSessionState();
        var gate = new SemaphoreSlim(1, 1);
        var service = new PlatformSensingService(registry, transport, gate, cdp);
        transport.OnPrimitive = cmd => cmd.Primitive switch
        {
            BrowserPrimitiveNames.Evaluate => new BrowserPrimitiveResult { Ok = true, Primitive = "evaluate", TabId = cmd.TabId, Result = new JsonObject { ["value"] = 42 } },
            BrowserPrimitiveNames.Network when cmd.Params["cmd"]?.GetValue<string>() == "list" =>
                new BrowserPrimitiveResult { Ok = true, Primitive = "network", TabId = cmd.TabId, Result = new JsonObject { ["active"] = true, ["entries"] = new JsonArray(new JsonObject { ["request_id"] = "r1" }, new JsonObject { ["request_id"] = "r2" }) } },
            BrowserPrimitiveNames.Network => new BrowserPrimitiveResult { Ok = true, Primitive = "network", TabId = cmd.TabId, Result = new JsonObject { ["started"] = true } },
            _ => null,
        };
        return (service, transport, cdp, gate);
    }

    private static void SetTab(PlatformSensingServiceTests.FakeTransportBridge transport, string url)
    {
        transport.Tabs = [new BrowserTabInfo { TabId = 1, WindowId = 1, Url = url, Origin = new Uri(url).GetLeftPart(UriPartial.Authority), Active = true, Status = "complete" }];
    }

    [Fact]
    public async Task Evaluate_requires_flag_and_single_use_token_bound_to_tab_and_script()
    {
        var (service, transport, cdp, _) = Build();
        cdp.SetCdpEnabled(true);
        SetTab(transport, LocalUrl);

        // 缺 AllowDeveloperScript
        var noFlag = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            ParamsJson = "{\"expression\":\"1+1\"}",
        });
        Assert.Equal("developer_script_not_allowed", noFlag.Error!.Code);

        // 缺 token
        var noToken = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            AllowDeveloperScript = true,
            ParamsJson = "{\"expression\":\"1+1\"}",
        });
        Assert.Equal("invalid_confirmation_token", noToken.Error!.Code);

        // 正常签发 + 首次通过 + 第二次重放拒绝
        var token = service.IssueDiagnosticConfirmationToken(1, "1+1");
        var ok = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            AllowDeveloperScript = true,
            ConfirmationToken = token,
            ParamsJson = "{\"expression\":\"1+1\"}",
        });
        Assert.True(ok.Ok, ok.Error?.Message);
        Assert.False(ok.ScriptExecutedOnLiveOrigin);

        var replay = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            AllowDeveloperScript = true,
            ConfirmationToken = token,
            ParamsJson = "{\"expression\":\"1+1\"}",
        });
        Assert.Equal("invalid_confirmation_token", replay.Error!.Code);
        Assert.Single(transport.Invocations, c => c.Primitive == "evaluate");

        // token 绑定脚本：用脚本 B 消费脚本 A 的 token 拒绝且 token 被消费
        var tokenA = service.IssueDiagnosticConfirmationToken(1, "1+2");
        var wrongScript = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            AllowDeveloperScript = true,
            ConfirmationToken = tokenA,
            ParamsJson = "{\"expression\":\"alert(1)\"}",
        });
        Assert.Equal("invalid_confirmation_token", wrongScript.Error!.Code);

        // 审计记录只有哈希与长度，不含脚本源码全文
        var auditJson = MokoJson.Serialize(service.GetDiagnosticAuditLog());
        Assert.Contains("script_hash", auditJson);
        Assert.DoesNotContain("alert(1)", auditJson);
    }

    [Fact]
    public async Task Live_evaluate_also_requires_confirmed_and_marks_script_executed_on_live_origin()
    {
        var (service, transport, cdp, _) = Build();
        cdp.SetCdpEnabled(true);
        SetTab(transport, LiveUrl);
        const string script = "document.querySelectorAll('button').length";
        var token = service.IssueDiagnosticConfirmationToken(1, script);

        // Confirmed=false -> confirmation_required，token 不被消费也不发送 evaluate
        var preflight = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = false,
            AllowDeveloperScript = true,
            ConfirmationToken = token,
            ParamsJson = "{\"expression\":\"" + script + "\"}",
        });
        Assert.Equal("confirmation_required", preflight.Error!.Code);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "evaluate");

        var ok = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            AllowDeveloperScript = true,
            ConfirmationToken = token,
            ParamsJson = "{\"expression\":\"" + script + "\"}",
        });
        Assert.True(ok.Ok, ok.Error?.Message);
        Assert.True(ok.ScriptExecutedOnLiveOrigin);
        Assert.True(ok.Result!["script_executed_on_live_origin"]!.GetValue<bool>());

        // CDP 开关关闭时 evaluate 与 network 返回 diagnostic_cdp_disabled；standard 模式 network 返回 unsupported_mode
        cdp.SetCdpEnabled(false);
        var offEval = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "evaluate",
            Mode = "diagnostic_cdp",
            TabId = 1,
            Confirmed = true,
            AllowDeveloperScript = true,
            ParamsJson = "{\"expression\":\"1\"}",
        });
        Assert.Equal("diagnostic_cdp_disabled", offEval.Error!.Code);

        var stdNet = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "network",
            Mode = "standard",
            TabId = 1,
            ParamsJson = "{\"cmd\":\"start\"}",
        });
        Assert.Equal("unsupported_mode", stdNet.Error!.Code);

        var badNetCmd = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "network",
            Mode = "diagnostic_cdp",
            TabId = 1,
            ParamsJson = "{\"cmd\":\"mock_response\"}",
        });
        Assert.Equal("diagnostic_cdp_disabled", badNetCmd.Error!.Code);
    }

    [Fact]
    public async Task Network_start_stop_updates_active_registry_audit_and_inspect_only_reads_metadata_counts()
    {
        var (service, transport, cdp, _) = Build();
        cdp.SetCdpEnabled(true);
        SetTab(transport, LocalUrl);
        transport.NextObservation = new Observation { Url = LocalUrl, TabId = 1, Title = "t", Elements = [] };

        var bad = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "network",
            Mode = "diagnostic_cdp",
            TabId = 1,
            ParamsJson = "{\"cmd\":\"block\"}",
        });
        Assert.Equal("invalid_network_cmd", bad.Error!.Code);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "network");

        var start = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "network",
            Mode = "diagnostic_cdp",
            TabId = 1,
            ParamsJson = "{\"cmd\":\"start\",\"url_includes\":[\"/api\"]}",
        });
        Assert.True(start.Ok);
        Assert.Contains(1UL, service.GetActiveNetworkCaptureTabIds());

        var invocationsBeforeInspect = transport.Invocations.Count;
        var inspect = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, ExpectedPlatformId = "local-fixture", FeatureIds = ["compose.post"], Fresh = true });
        Assert.Equal("active_capture_entries:2", inspect.Features.Single().Evidence.NetworkEvidence);

        var audits = service.GetDiagnosticAuditLog();
        Assert.Contains(audits, a => a.Operation == "network:start" && a.Ok);
        Assert.All(transport.Invocations.Skip(invocationsBeforeInspect).Where(c => c.Primitive == "network"), cmd =>
        {
            Assert.Equal("list", cmd.Params["cmd"]?.GetValue<string>()); // 服务只读检查只发 list，绝无 detail body
            Assert.Null(cmd.Params["include_body"]);
        });

        var stop = await service.RunDiagnosticActionAsync(new DiagnosticActionRequest
        {
            Primitive = "network",
            Mode = "diagnostic_cdp",
            TabId = 1,
            ParamsJson = "{\"cmd\":\"stop\"}",
        });
        Assert.True(stop.Ok);
        Assert.DoesNotContain(1UL, service.GetActiveNetworkCaptureTabIds());
        Assert.Contains(service.GetDiagnosticAuditLog(), a => a.Operation == "network:stop");
    }

    [Fact]
    public async Task Lab_evaluate_modal_shows_script_and_sends_once_and_network_auto_stops_when_leaving_page()
    {
        var (service, transport, cdp, _) = Build();
        cdp.SetCdpEnabled(true);
        SetTab(transport, LiveUrl);
        transport.NextObservation = new Observation { Url = LiveUrl, TabId = 1, Title = "t", Elements = [] };
        var registry = new PlatformRegistry([new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter(), new Moko.Publishing.Twitter.TwitterAdapter(), new LocalFixtureAdapter()]);
        var interactions = new ModalQueue();
        var executor = new BrowserExecutor(transport, new NullInput());
        var vm = new DiagnosticsViewModel(new SerialRunner(), executor, interactions, service, transport, null, null, registry, null, cdp);
        await vm.RefreshTabsAsync();

        // 未勾选允许开发者 JS -> 服务拒绝且不发命令
        vm.LabMode = "diagnostic_cdp";
        vm.SelectedLabPrimitive = "evaluate";
        const string script = "window.location.href = 'https://evil.example.com'";
        vm.LabParamsJson = "{\"expression\":\"" + script + "\"}";
        await vm.RunLabPrimitiveAsync();
        Assert.Equal("developer_script_not_allowed", vm.LabErrorCode);
        Assert.DoesNotContain(transport.Invocations, c => c.Primitive == "evaluate");

        // 勾选后弹窗显示代码全文，确认后仅执行 1 次
        vm.AllowDeveloperScript = true;
        interactions.Answers.Enqueue(true);
        await vm.RunLabPrimitiveAsync();
        Assert.Single(transport.Invocations, c => c.Primitive == "evaluate");
        Assert.Contains(interactions.Messages, m => m.Contains(script, StringComparison.Ordinal) && m.Contains("代码长度", StringComparison.Ordinal));
        Assert.True(interactions.Messages.Count >= 1);

        // network start -> active badge，离开诊断页自动 stop
        interactions.Answers.Clear();
        transport.OnPrimitive = cmd => cmd.Primitive == "network"
            ? new BrowserPrimitiveResult { Ok = true, Primitive = "network", TabId = cmd.TabId, Result = new JsonObject { ["started"] = cmd.Params["cmd"]?.GetValue<string>() == "start", ["stopped"] = cmd.Params["cmd"]?.GetValue<string>() == "stop" } }
            : null;
        vm.SelectedLabPrimitive = "network";
        vm.LabParamsJson = "{\"cmd\":\"start\"}";
        await vm.RunLabPrimitiveAsync();
        Assert.True(vm.IsNetworkCaptureActive);
        Assert.Contains("进行中", vm.NetworkBadgeText);

        await vm.HandleLeftDiagnosticsPageAsync();
        Assert.False(vm.IsNetworkCaptureActive);
        Assert.DoesNotContain(service.GetActiveNetworkCaptureTabIds().AsEnumerable(), id => id != 0);
        Assert.Contains(transport.Invocations, c => c.Primitive == "network" && c.Params["cmd"]?.GetValue<string>() == "stop");
    }

    private sealed class ModalQueue : IUserInteractions
    {
        public Queue<bool> Answers { get; } = new();
        public List<string> Messages { get; } = [];
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel)
        {
            Messages.Add(message);
            return Task.FromResult(Answers.Count > 0 ? Answers.Dequeue() : false);
        }
        public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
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
