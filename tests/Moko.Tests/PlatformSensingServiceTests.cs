using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class PlatformSensingServiceTests
{
    private const string XhsEditorUrl = "https://creator.xiaohongshu.com/publish/publish?source=official&target=image";

    private static (PlatformSensingService Service, FakeTransportBridge Transport, PlatformRegistry Registry, SemaphoreSlim Gate, DiagnosticSessionState Cdp) CreateHarness()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var transport = new FakeTransportBridge();
        var gate = new SemaphoreSlim(1, 1);
        var cdp = new DiagnosticSessionState();
        return (new PlatformSensingService(registry, transport, gate, cdp), transport, registry, gate, cdp);
    }

    private static ElementSnapshot El(string key, bool visible = true, bool enabled = true, string? text = null, string? value = null, double x = 10, double y = 50, double w = 100, double h = 30, string role = "textbox") => new()
    {
        Key = key,
        Role = role,
        Text = text,
        Value = value,
        Visible = visible,
        Enabled = enabled,
        Safe = true,
        Bounds = new Rect(x, y, w, h),
    };

    private static Observation Obs(string url, IEnumerable<ElementSnapshot>? elements = null, Dictionary<string, JsonNode?>? pageState = null, Dictionary<string, string>? storage = null) => new()
    {
        Url = url,
        Title = "测试页面标题",
        CapturedAt = DateTimeOffset.UtcNow,
        TabId = 1,
        Elements = (elements ?? []).ToList(),
        PageState = pageState ?? [],
        Storage = storage ?? [],
        Viewport = new Viewport(1280, 800),
        Window = new BrowserWindowMetrics(0, 30, 1280, 850, 1280, 800, 2),
    };

    private static List<ElementSnapshot> EditorElements(string prefix = "xhs") => prefix switch
    {
        "xhs" =>
        [
            El("xhs.title", text: "标题", value: "标题"),
            El("xhs.body", text: "正文", value: "正文"),
            El("xhs.file", visible: false, enabled: true, role: "file", w: 0, h: 0),
            El("xhs.publish", enabled: false, text: "发布"),
        ],
        _ => [El("twitter.body", text: "正文", value: "正文"), El("twitter.post", enabled: false, text: "Post")],
    };

    [Fact]
    public async Task Host_matching_handles_case_subdomains_and_rejects_evil_suffixes()
    {
        var (service, transport, _, _, _) = CreateHarness();
        foreach (var (url, expected) in new[]
        {
            ("https://x.com/home", "twitter"),
            ("https://WWW.X.COM/home", "twitter"),
            ("https://notx.com/home", null),
            ("https://x.com.evil.example/home", null),
            ("https://creator.xiaohongshu.com/publish/publish", "xiaohongshu"),
        })
        {
            transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = url, Origin = new Uri(url).GetLeftPart(UriPartial.Authority), Active = true, Status = "complete" }];
            transport.NextObservation = Obs(url, url.Contains("xiaohongshu") ? EditorElements("xhs") : EditorElements("tw"));
            var result = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
            Assert.Equal(expected, result.Platform.PlatformId);
            Assert.Equal(expected is null ? "none" : "high", result.Platform.MatchConfidence);
        }
    }

    [Fact]
    public async Task Local_fixture_routes_map_by_prefix_and_exact_path_with_environment()
    {
        var (service, transport, _, _, _) = CreateHarness();
        var cases = new (string Url, string? Platform, string Env)[]
        {
            ("http://localhost:8765/fixtures/xiaohongshu-creator/?scenario=normal", "xiaohongshu", "local_fixture"),
            ("http://127.0.0.1:9123/fixtures/twitter/?scenario=normal", "twitter", "local_fixture"),
            ("http://localhost:8765/fixtures/local-editor.html", "local-fixture", "local_fixture"),
            ("http://localhost:9123/fixtures/local-editor.html?scenario=1", "local-fixture", "local_fixture"),
            ("http://localhost:9123/fixtures/local-editor.html-extra", null, "local"),
            ("http://localhost:8765/fixtures/other.html", null, "local"),
        };
        foreach (var (url, platformId, env) in cases)
        {
            transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = url, Origin = "http://localhost", Active = true, Status = "complete" }];
            var els = platformId == "local-fixture" ? new List<ElementSnapshot> { El("fixture.title", value: "t"), El("fixture.body", value: "b") } : EditorElements(platformId == "twitter" ? "tw" : "xhs");
            transport.NextObservation = Obs(url, els);
            var result = await service.GetContextAsync(new BrowserContextRequest { TabId = 1 });
            Assert.True(result.Ok, result.Error?.Message);
            Assert.Equal(platformId, result.Platform.PlatformId);
            Assert.Equal(env, result.Tab!.Environment);
        }
    }

    [Fact]
    public async Task Block_rules_precede_editor_and_hidden_dialog_does_not_block()
    {
        var (service, transport, _, _, _) = CreateHarness();
        // 可见验证码 dialog 优先于编辑器就绪
        transport.NextObservation = Obs(XhsEditorUrl, EditorElements("xhs"), new Dictionary<string, JsonNode?> { ["challenge"] = true, ["dialog_text"] = "安全验证" });
        var challenge = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        Assert.Equal("challenge", challenge.PageState.Id);
        Assert.Contains("editor_visible", challenge.PageState.Flags);
        Assert.False(challenge.PageState.IsEditorReady);
        Assert.Equal("blocked", challenge.Features.Single(f => f.FeatureId == "compose.post").Availability);
        Assert.Equal("captcha_or_challenge", challenge.Features.Single(f => f.FeatureId == "compose.post").ReasonCode);

        // 登录页
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = "https://creator.xiaohongshu.com/login", Active = true, Status = "complete" }];
        transport.NextObservation = Obs("https://creator.xiaohongshu.com/login", [El("xhs.guard", text: "登录")]);
        var login = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        Assert.Contains(login.PageState.Blockers, b => b.Code == "login_required");
        Assert.Equal("login_required", login.Features.Single(f => f.FeatureId == "compose.post").ReasonCode);

        // 风控 404 跳转
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = "https://creator.xiaohongshu.com/404?source=risk", Active = true, Status = "complete" }];
        transport.NextObservation = Obs("https://creator.xiaohongshu.com/404?source=risk", []);
        var risk = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        Assert.Contains(risk.PageState.Blockers, b => b.Code == "risk_redirect");
        Assert.Equal("risk_redirect", risk.Features.Single(f => f.FeatureId == "compose.post").ReasonCode);

        // 隐藏弹窗不触发阻塞（content script 返回 challenge=false、dialog_text 空）
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = XhsEditorUrl, Active = true, Status = "complete" }];
        transport.NextObservation = Obs(XhsEditorUrl, [.. EditorElements("xhs"), El("xhs.guard", visible: false, w: 0, h: 0, text: "安全验证")],
            new Dictionary<string, JsonNode?> { ["challenge"] = false, ["dialog_text"] = "" });
        var hidden = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        Assert.Empty(hidden.PageState.Blockers);
        Assert.Equal("ready", hidden.Features.Single(f => f.FeatureId == "compose.post").Availability);
    }

    [Fact]
    public async Task Feature_truth_rules_cover_submit_disabled_missing_controls_route_and_undeclared()
    {
        var (service, transport, _, _, _) = CreateHarness();
        transport.NextObservation = Obs(XhsEditorUrl, EditorElements("xhs"));
        var ready = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        var compose = ready.Features.Single(f => f.FeatureId == "compose.post");
        Assert.Equal("ready", compose.Availability);
        Assert.False(compose.SubmitControls.First(s => s.Key == "xhs.publish").Enabled ?? true);

        // 必填控件均未命中且无阻塞 -> selector_missing / absent / unknown
        transport.NextObservation = Obs(XhsEditorUrl, [El("xhs.creator_tab", text: "上传视频")]);
        var missing = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        var missingCompose = missing.Features.Single(f => f.FeatureId == "compose.post");
        Assert.Equal("absent", missingCompose.Presence);
        Assert.Equal("unknown", missingCompose.Availability);
        Assert.Equal("selector_missing", missingCompose.ReasonCode);

        // 非编辑器路由 -> not_on_current_route + entry_url
        var homeUrl = "https://www.xiaohongshu.com/explore";
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = homeUrl, Active = true, Status = "complete" }];
        transport.NextObservation = Obs(homeUrl, []);
        var route = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        var routeCompose = route.Features.Single(f => f.FeatureId == "compose.post");
        Assert.Equal("not_on_current_route", routeCompose.Applicability);
        Assert.Equal("unavailable", routeCompose.Availability);
        Assert.Equal("route_not_supported", routeCompose.ReasonCode);
        Assert.False(string.IsNullOrWhiteSpace(routeCompose.EntryUrl));

        // 未声明功能
        var undeclared = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, FeatureIds = ["compose.video", "compose.post"] });
        var unknownProbe = undeclared.Features.Single(f => f.FeatureId == "compose.video");
        Assert.False(unknownProbe.Declared);
        Assert.Equal("unavailable", unknownProbe.Availability);
        Assert.Equal("feature_not_declared", unknownProbe.ReasonCode);
    }

    [Fact]
    public async Task Ambiguous_profiles_are_not_guessed_and_mismatch_is_flagged()
    {
        var a = new ExtraProfileAdapter("dup-a", "https://same.example.com");
        var b = new ExtraProfileAdapter("dup-b", "https://same.example.com");
        var registry = new PlatformRegistry([a, b]);
        var transport = new FakeTransportBridge();
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1));
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = "https://same.example.com/edit", Active = true, Status = "complete" }];
        transport.NextObservation = Obs("https://same.example.com/edit", [El("xhs.title", value: "t")]);

        var ambiguous = await service.GetContextAsync(new BrowserContextRequest { TabId = 1 });
        Assert.Null(ambiguous.Platform.PlatformId);
        Assert.Equal("ambiguous", ambiguous.Platform.MatchConfidence);
        Assert.Equal(2, ambiguous.Platform.CandidatePlatformIds!.Count);

        var (service2, transport2, _, _, _) = CreateHarness();
        transport2.NextObservation = Obs(XhsEditorUrl, EditorElements("xhs"));
        var mismatch = await service2.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, ExpectedPlatformId = "twitter" });
        Assert.True(mismatch.Platform.PlatformMismatch);
        Assert.Equal("xiaohongshu", mismatch.Platform.PlatformId);
    }

    [Fact]
    public async Task Account_read_uses_current_observation_and_never_leaks_storage_or_password()
    {
        var (service, transport, _, _, _) = CreateHarness();
        const string secretStorage = "{\"userId\":\"acc-900\",\"redId\":\"red900\",\"private_token\":\"STORAGE_SECRET_TOKEN\"}";
        var storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = secretStorage };
        var elements = new List<ElementSnapshot>(EditorElements("xhs"))
        {
            El("password_input", text: "", value: "MY_PASSWORD_SECRET", role: "textbox"),
        };
        var obs = Obs(XhsEditorUrl, elements, storage: storage);
        transport.NextObservation = obs;
        transport.ObservationScript = _ => obs;

        var result = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        Assert.NotNull(result.Account);
        Assert.Equal("acc-900", result.Account!.AccountId);
        Assert.Equal("ok", result.AccountReadStatus);

        var json = MokoJson.Serialize(result);
        Assert.DoesNotContain("STORAGE_SECRET_TOKEN", json);
        Assert.DoesNotContain("MY_PASSWORD_SECRET", json);
        Assert.DoesNotContain("password_input", json);
        Assert.DoesNotContain(transport.CommandLog, c => c.Contains("navigate") || c.Contains("click") || c.Contains("fill"));
    }

    [Fact]
    public async Task Selector_health_uses_single_batched_observation_and_classifies_states()
    {
        var (service, transport, _, _, _) = CreateHarness();
        transport.NextObservation = Obs(XhsEditorUrl,
        [
            El("xhs.title", text: "t1"), El("xhs.title", text: "t2", x: 10, y: 120),
            El("xhs.body", visible: false, text: "隐藏正文", value: "隐藏正文", w: 0, h: 0),
            El("xhs.creator_tab", visible: false, text: "标签", y: 900),
        ]);
        var report = await service.VerifySelectorsAsync(new VerifySelectorsRequest { TabId = 1, PlatformId = "xiaohongshu", Fresh = true });
        Assert.Single(transport.Observations);
        Assert.True(transport.Observations[0].Selectors.Count >= 10);
        Assert.Equal("failed", report.Status);
        Assert.Equal("ambiguous", report.Selectors.Single(s => s.Key == "xhs.title").Status);
        Assert.Equal("hidden_only", report.Selectors.Single(s => s.Key == "xhs.body").Status);
        Assert.Equal("missing", report.Selectors.Single(s => s.Key == "xhs.file").Status);
        var scrollItem = report.Selectors.Single(s => s.Key == "xhs.creator_tab");
        Assert.True(scrollItem.RequiresScroll);
        Assert.NotEqual("missing", scrollItem.Status);

        // 非适用路由（未声明 PageState 的站内页面） -> wrong_page 与 not_applicable
        // 注：/explore 自公域感知扩展后已是正式声明的 explore_home 路由，不再属于 wrong_page。
        var otherUrl = "https://www.xiaohongshu.com/notification";
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = otherUrl, Active = true, Status = "complete" }];
        transport.NextObservation = Obs(otherUrl, []);
        var wrong = await service.VerifySelectorsAsync(new VerifySelectorsRequest { TabId = 1, PlatformId = "xiaohongshu", Fresh = true });
        Assert.Equal("wrong_page", wrong.Status);
        Assert.Equal("not_applicable", wrong.Selectors.Single(s => s.Key == "xhs.title").Applicability);
    }

    [Fact]
    public async Task Transport_failures_and_busy_gate_return_structured_reasons_without_throwing()
    {
        var (service, transport, _, gate, _) = CreateHarness();
        transport.IsConnected = false;
        var disconnected = await service.GetContextAsync(new BrowserContextRequest());
        Assert.False(disconnected.Ok);
        Assert.Equal("extension_disconnected", disconnected.Error!.Code);

        transport.IsConnected = true;
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = "chrome://extensions", Restricted = true, Active = true }];
        var restricted = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, ExpectedPlatformId = "xiaohongshu", Fresh = true });
        Assert.Equal("restricted_tab", restricted.Features.Single(f => f.FeatureId == "compose.post").ReasonCode);
        Assert.Equal("unknown", restricted.Features.Single(f => f.FeatureId == "compose.post").Availability);
        Assert.DoesNotContain("observe", transport.CommandLog);

        // 内容脚本未注入
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = XhsEditorUrl, Active = true }];
        transport.NextObservation = null;
        transport.OnObserveError = new ExecutorException("Could not establish connection. Receiving end does not exist.");
        var noScript = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        Assert.Equal("content_script_unavailable", noScript.Features.Single(f => f.FeatureId == "compose.post").ReasonCode);

        // 观察超时
        service.ObserveTimeoutOverride = TimeSpan.FromMilliseconds(120);
        transport.OnObserveError = null;
        transport.ObserveThrowsTimeout = true;
        var timeout = await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        Assert.Equal("observation_timeout", timeout.Features.Single(f => f.FeatureId == "compose.post").ReasonCode);

        // 门忙快速返回 browser_busy
        transport.ObserveThrowsTimeout = false;
        await gate.WaitAsync();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var busy = await service.GetContextAsync(new BrowserContextRequest());
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5));
            Assert.Contains("browser_busy", busy.TransportNotes);
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task All_four_read_only_operations_never_send_mutating_or_cdp_commands()
    {
        var (service, transport, _, _, cdp) = CreateHarness();
        cdp.SetCdpEnabled(true); // 即使会话开关打开，未要求抓包也不得启动抓包或导航
        transport.Tabs = [new BrowserTabInfo { TabId = 1, Url = XhsEditorUrl, Active = true }];
        transport.NextObservation = Obs(XhsEditorUrl, EditorElements("xhs"), storage: new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"u1\",\"redId\":\"r1\"}" });

        await service.GetContextAsync(new BrowserContextRequest { TabId = 1 });
        await service.ListPlatformFeaturesAsync(new PlatformFeaturesRequest());
        await service.InspectPlatformAsync(new InspectPlatformRequest { TabId = 1, Fresh = true });
        await service.VerifySelectorsAsync(new VerifySelectorsRequest { TabId = 1, PlatformId = "xiaohongshu", Fresh = true });

        Assert.All(transport.CommandLog, cmd => Assert.Contains(cmd, new[] { "list_tabs", "observe" }));
        Assert.DoesNotContain(transport.CommandLog, c => c is "navigate" or "click" or "fill" or "upload" or "key_press" or "evaluate" or "network" or "scroll");
    }

    private sealed class ExtraProfileAdapter(string id, string url) : IPlatformAdapter, IPlatformSensingProvider, IPlatformSelectorSource
    {
        public PlatformDescriptor Descriptor { get; } = new(id, id, "1", 1, []);
        public IReadOnlyList<SelectorQuery> Selectors { get; } = [new SelectorQuery { Key = "xhs.title", Selector = "#title" }];
        public PlatformSensingProfile SensingProfile { get; } = new()
        {
            PlatformId = id,
            DisplayName = id,
            IsAuthoring = false,
            Hostnames = [new Uri(url).Host],
            Features = [new PlatformFeatureDefinition { Id = "custom.feature", DisplayName = "自定义", Category = "custom" }],
        };
        public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft) => [];
        public AdapterState InitialState(PublishDraft draft) => AdapterState.Create("a");
        public AdapterDecision Next(AdapterState state, Observation observation) => AdapterDecision.NeedsHuman(state, "noop");
    }

    internal sealed class FakeTransportBridge : IBrowserPrimitiveTransport, IDiagnosticSessionTransport
    {
        public bool IsConnected { get; set; } = true;
        public List<string> CommandLog { get; } = [];
        public List<BrowserPrimitiveCommand> Invocations { get; } = [];
        public int ClosedSessionCalls { get; private set; }
        public List<ObservationQuery> Observations { get; } = [];
        public IReadOnlyList<BrowserTabInfo> Tabs { get; set; } = [new BrowserTabInfo { TabId = 1, WindowId = 1, Url = XhsEditorUrl, Origin = "https://creator.xiaohongshu.com", Active = true, Status = "complete", ObservableByContentScript = true }];
        public Observation? NextObservation { get; set; }
        public Func<ObservationQuery, Observation>? ObservationScript { get; set; }
        public Exception? OnObserveError { get; set; }
        public bool ObserveThrowsTimeout { get; set; }
        public Func<BrowserPrimitiveCommand, BrowserPrimitiveResult?>? OnPrimitive { get; set; }

        public Func<ObservationQuery, CancellationToken, Task<Observation>>? AsyncObserve { get; set; }

        public async Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            CommandLog.Add("observe");
            Observations.Add(query);
            if (AsyncObserve is not null) return await AsyncObserve(query, cancellationToken);
            if (OnObserveError is not null) throw OnObserveError;
            if (ObserveThrowsTimeout)
            {
                if (!cancellationToken.CanBeCanceled) throw new TimeoutException("观察超时");
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                throw new OperationCanceledException(cancellationToken);
            }
            var obs = ObservationScript?.Invoke(query) ?? NextObservation ?? throw new ExecutorException("无脚本化观察");
            var copy = obs.DeepCopy() with { Query = query, TabId = query.TabId ?? obs.TabId };
            return copy;
        }

        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken)
        {
            CommandLog.Add("hit_test");
            return Task.FromResult(true);
        }

        public Task<bool> CloseDiagnosticSessionAsync(CancellationToken cancellationToken)
        {
            ClosedSessionCalls++;
            return Task.FromResult(true);
        }

        public Task<BrowserPrimitiveResult> InvokePrimitiveAsync(BrowserPrimitiveCommand command, CancellationToken cancellationToken = default)
        {
            CommandLog.Add(command.Primitive);
            Invocations.Add(command);
            if (OnPrimitive is not null && OnPrimitive(command) is { } custom) return Task.FromResult(custom);
            if (command.Primitive == BrowserPrimitiveNames.ListTabs)
            {
                return Task.FromResult(new BrowserPrimitiveResult
                {
                    Ok = true,
                    Primitive = command.Primitive,
                    Result = JsonSerializer.SerializeToNode(new { tabs = Tabs }, MokoJson.Options),
                });
            }
            if (command.Primitive == BrowserPrimitiveNames.ExtensionInfo)
            {
                return Task.FromResult(new BrowserPrimitiveResult
                {
                    Ok = true,
                    Primitive = command.Primitive,
                    Result = new JsonObject { ["extension_version"] = "0.1.0", ["protocol_version"] = 1, ["supported_primitives"] = new JsonArray("list_tabs"), ["cdp_available"] = false },
                });
            }
            return Task.FromResult(BrowserPrimitiveResult.Failure(command.Primitive, "unsupported_primitive", "fake 未脚本化", command.TabId));
        }

        public Task<ExtensionInfo?> GetExtensionInfoAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ExtensionInfo?>(new ExtensionInfo { ExtensionVersion = "0.1.0", ProtocolVersion = 1, SupportedPrimitives = ["list_tabs"], CdpAvailable = false });
    }
}
