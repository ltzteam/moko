using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Application.DevProbe;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class DevProbeTests
{
    private const string XhsEditorUrl = "https://creator.xiaohongshu.com/publish/publish?source=official&target=image";

    private static string TempSocketPath() =>
        Path.Combine(Path.GetTempPath(), $"dp-{Guid.NewGuid():N}.sock");

    private static (DevProbeService Service, PlatformSensingServiceTests.FakeTransportBridge Transport, SemaphoreSlim Gate, DiagnosticSessionState Cdp) CreateHarness()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var gate = new SemaphoreSlim(1, 1);
        var cdp = new DiagnosticSessionState();
        var sensing = new PlatformSensingService(registry, transport, gate, cdp);
        var service = new DevProbeService(registry, transport, gate, cdp, sensing);
        return (service, transport, gate, cdp);
    }

    private static async Task<JsonObject> CallAsync(DevProbeService service, string command, JsonObject? parameters = null)
    {
        var request = DevProbeProtocol.CreateRequest(command, parameters);
        return await service.HandleAsync(request, CancellationToken.None);
    }

    private static Observation BuildXhsObservationWithSecrets()
    {
        var obs = new Observation
        {
            Url = XhsEditorUrl + "&xsec_token=SECRET999#private-fragment",
            Title = "小红书创作服务平台",
            TabId = 1,
            Viewport = new Viewport(1440, 900),
            Elements =
            [
                new ElementSnapshot { Key = "xhs.title", Role = "textbox", Value = "测试标题", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(100, 100, 400, 36) },
                new ElementSnapshot { Key = "xhs.body", Role = "textbox", Value = new string('正', 3000), Text = "测试正文", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(100, 160, 400, 200) },
                new ElementSnapshot { Key = "xhs.file", Role = "file", Visible = false, Enabled = true, Safe = true, Attributes = new Dictionary<string, string> { ["type"] = "file" } },
                new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = false, Safe = true, Attributes = new Dictionary<string, string> { ["type"] = "button", ["class"] = "bg-red" }, Bounds = new Rect(600, 700, 120, 40) },
                new ElementSnapshot { Key = "xhs.pwd", Role = "textbox", Value = "my-password", Visible = true, Enabled = true, Safe = true, Attributes = new Dictionary<string, string> { ["type"] = "password" } },
            ],
            Storage = new Dictionary<string, string>
            {
                ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"u-123\",\"redId\":\"red-123\",\"session_token\":\"SUPER_SECRET_TOKEN\",\"nickname\":\"测试薯友\"}",
                ["cookie_cache"] = "should-not-leak",
            },
        };
        return obs;
    }

    [Fact]
    public async Task Native_frame_roundtrip_handles_probe_envelope_and_rejects_oversize()
    {
        var request = DevProbeProtocol.CreateRequest("tabs", new JsonObject { ["tab_id"] = 123 });
        using var ms = new MemoryStream();
        await NativeFrames.WriteAsync(ms, request, CancellationToken.None);
        ms.Position = 0;
        var read = await NativeFrames.ReadAsync(ms, CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(DevProbeProtocol.RequestType, read!["type"]?.GetValue<string>());
        Assert.Equal("tabs", read["command"]?.GetValue<string>());

        var oversize = new JsonObject { ["data"] = new string('x', NativeFrames.MaxFrameBytes + 10) };
        using var ms2 = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeFrames.WriteAsync(ms2, oversize, CancellationToken.None));
    }

    [Fact]
    public async Task Server_handles_client_roundtrip_sets_0600_and_removes_socket_on_dispose()
    {
        var socketPath = TempSocketPath();
        try
        {
            await using (var server = new DevProbeServer(socketPath, async (request, ct) =>
                DevProbeProtocol.BuildResponse(request["request_id"]?.GetValue<string>(), true, new JsonObject { ["echo"] = request["command"]?.GetValue<string>() })))
            {
                var started = await server.StartAsync();
                Assert.Equal(DevProbeStartStatus.Started, started.Status);
                Assert.True(File.Exists(socketPath));
                if (!OperatingSystem.IsWindows())
                {
                    var mode = File.GetUnixFileMode(socketPath);
                    Assert.True((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) == 0);
                    Assert.True((mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite)) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
                }

                var response = await DevProbeClient.SendAsync(socketPath, "probe", timeout: TimeSpan.FromSeconds(5));
                Assert.True(response["ok"]?.GetValue<bool>() == true);
                Assert.Equal("probe", response["result"]?["echo"]?.GetValue<string>());

                // 连续多连接互不串帧
                for (var i = 0; i < 5; i++)
                {
                    var again = await DevProbeClient.SendAsync(socketPath, "tabs", timeout: TimeSpan.FromSeconds(5));
                    Assert.True(again["ok"]?.GetValue<bool>() == true);
                }
            }

            Assert.False(File.Exists(socketPath));
            var missingError = await Assert.ThrowsAsync<DevProbeException>(() => DevProbeClient.SendAsync(socketPath, "tabs", timeout: TimeSpan.FromSeconds(2)));
            Assert.Equal("dev_probe_not_running", missingError.Code);
        }
        finally
        {
            if (File.Exists(socketPath)) File.Delete(socketPath);
        }
    }

    [Fact]
    public async Task Second_instance_does_not_steal_live_socket_but_recovers_stale_file()
    {
        var socketPath = TempSocketPath();
        try
        {
            var firstHandler = (JsonObject req, CancellationToken _) => Task.FromResult(DevProbeProtocol.BuildResponse(req["request_id"]?.GetValue<string>(), true, new JsonObject { ["owner"] = "first" }));
            await using var serverA = new DevProbeServer(socketPath, firstHandler);
            Assert.Equal(DevProbeStartStatus.Started, (await serverA.StartAsync()).Status);

            var secondHandler = (JsonObject req, CancellationToken _) => Task.FromResult(DevProbeProtocol.BuildResponse(req["request_id"]?.GetValue<string>(), true, new JsonObject { ["owner"] = "second" }));
            await using var serverB = new DevProbeServer(socketPath, secondHandler);
            var secondStart = await serverB.StartAsync();
            Assert.Equal(DevProbeStartStatus.AlreadyRunning, secondStart.Status);

            var live = await DevProbeClient.SendAsync(socketPath, "tabs");
            Assert.Equal("first", live["result"]?["owner"]?.GetValue<string>());

            await serverA.DisposeAsync();
            // A 正常退出已清理自己的 socket；模拟异常退出留下的陈旧普通文件
            File.WriteAllText(socketPath, "stale");
            await using var serverC = new DevProbeServer(socketPath, secondHandler);
            Assert.Equal(DevProbeStartStatus.Started, (await serverC.StartAsync()).Status);
            var afterStale = await DevProbeClient.SendAsync(socketPath, "tabs");
            Assert.Equal("second", afterStale["result"]?["owner"]?.GetValue<string>());
        }
        finally
        {
            if (File.Exists(socketPath)) File.Delete(socketPath);
        }
    }

    [Fact]
    public async Task Doctor_reports_disconnected_and_connected_states()
    {
        var (service, transport, _, _) = CreateHarness();
        transport.IsConnected = false;
        var offline = await CallAsync(service, "doctor");
        Assert.True(offline["ok"]?.GetValue<bool>() == true);
        Assert.False(offline["result"]?["overall_ok"]?.GetValue<bool>() ?? true);

        transport.IsConnected = true;
        transport.NextObservation = new Observation { Url = XhsEditorUrl, Title = "XHS", Elements = [new ElementSnapshot { Key = "__moko_doctor_body" }], Viewport = new Viewport(1000, 800) };
        var online = await CallAsync(service, "doctor");
        Assert.True(online["result"]?["overall_ok"]?.GetValue<bool>() == true, online.ToJsonString());
    }

    [Fact]
    public async Task Ax_is_blocked_when_cdp_disabled_and_flattens_nested_tree_when_enabled()
    {
        var (service, transport, _, cdp) = CreateHarness();
        transport.IsConnected = true;
        var beforeCount = transport.Invocations.Count;

        var blocked = await CallAsync(service, "ax");
        Assert.False(blocked["ok"]?.GetValue<bool>() ?? true);
        Assert.Equal("diagnostic_cdp_disabled", blocked["error"]?["code"]?.GetValue<string>());
        Assert.Equal(beforeCount, transport.Invocations.Count); // 零副作用：没有向浏览器发任何原语

        cdp.SetCdpEnabled(true);
        transport.OnPrimitive = command =>
            command.Primitive == BrowserPrimitiveNames.Snapshot
                ? new BrowserPrimitiveResult
                {
                    Ok = true,
                    Primitive = command.Primitive,
                    Result = new JsonObject
                    {
                        ["snapshot_id"] = "ax-test-1",
                        ["node_count"] = 3,
                        ["truncated"] = false,
                        ["nodes"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["role"] = "RootWebArea",
                                ["name"] = "创作中心",
                                ["children"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["role"] = "button",
                                        ["name"] = "发布笔记",
                                        ["ref"] = "@e2",
                                        ["children"] = new JsonArray { new JsonObject { ["role"] = "StaticText", ["name"] = "发布笔记" } },
                                    },
                                },
                            },
                        },
                    },
                }
                : null;

        var ok = await CallAsync(service, "ax", new JsonObject { ["filter"] = "发布" });
        Assert.True(ok["ok"]?.GetValue<bool>() == true, ok.ToJsonString());
        Assert.Equal(1, ok["result"]?["returned_count"]?.GetValue<int>()); // 默认只保留带 @e ref 的交互节点
        Assert.Equal("@e2", ok["result"]?["items"]?[0]?["ref"]?.GetValue<string>());

        var all = await CallAsync(service, "ax", new JsonObject { ["filter"] = "发布", ["all"] = true });
        Assert.Equal(2, all["result"]?["returned_count"]?.GetValue<int>()); // all=true 时包含 StaticText 子节点
    }

    [Fact]
    public async Task Probe_computes_counts_and_protected_overlap_via_standard_only()
    {
        var (service, transport, _, _) = CreateHarness();
        transport.IsConnected = true;
        transport.ObservationScript = query => new Observation
        {
            Url = XhsEditorUrl,
            TabId = query.TabId,
            Elements =
            [
                new ElementSnapshot { Key = "title_css", Role = "textbox", Visible = true, Enabled = true, Safe = true, Value = "hi" },
                new ElementSnapshot { Key = "hidden_file", Role = "file", Visible = false, Enabled = true, Safe = true },
            ],
        };
        var protectedCss = new XiaohongshuSelectorLookup().ProtectedPublishCss;

        var response = await CallAsync(service, "probe", new JsonObject
        {
            ["selectors"] = new JsonArray
            {
                new JsonObject { ["key"] = "title_css", ["selector"] = "div.d-input input" },
                new JsonObject { ["key"] = "hidden_file", ["selector"] = "input[type='file']" },
                new JsonObject { ["key"] = "pub", ["selector"] = protectedCss },
            },
        });
        Assert.True(response["ok"]?.GetValue<bool>() == true, response.ToJsonString());
        var results = response["result"]?["results"] as JsonArray;
        Assert.Equal(3, results?.Count);
        Assert.Equal(1, results![0]!["match_count"]?.GetValue<int>());
        Assert.True(results[0]!["unique_visible"]?.GetValue<bool>() ?? false);
        Assert.Equal(0, results[1]!["visible_count"]?.GetValue<int>());
        Assert.False(results[1]!["unique_visible"]?.GetValue<bool>() ?? true);
        Assert.True(results[2]!["protected_overlap"]?.GetValue<bool>() ?? false);
        Assert.DoesNotContain(transport.Invocations, c => c.Mode == BrowserPrimitiveModes.DiagnosticCdp); // 试算绝不 attach CDP
    }

    [Fact]
    public async Task Capture_redacts_and_produces_replayable_sample_and_validates_scenario_name()
    {
        var (service, transport, _, _) = CreateHarness();
        transport.IsConnected = true;
        var raw = BuildXhsObservationWithSecrets();
        transport.NextObservation = raw;

        var badName = await CallAsync(service, "capture", new JsonObject { ["scenario"] = "../escape" });
        Assert.False(badName["ok"]?.GetValue<bool>() ?? true);
        Assert.Equal("invalid_scenario_name", badName["error"]?["code"]?.GetValue<string>());

        var response = await CallAsync(service, "capture", new JsonObject { ["scenario"] = "editor_with_token" });
        Assert.True(response["ok"]?.GetValue<bool>() == true, response.ToJsonString());
        var sampleNode = response["result"]?["sample"]!;
        var json = sampleNode.ToJsonString();

        Assert.DoesNotContain("SECRET999", json);
        Assert.DoesNotContain("private-fragment", json);
        Assert.DoesNotContain("SUPER_SECRET_TOKEN", json);
        Assert.DoesNotContain("should-not-leak", json);
        Assert.DoesNotContain("my-password", json);

        var sample = PlatformScenarioSample.Parse(json);
        Assert.Contains("%3Credacted%3E", sample.Observation.Url, StringComparison.Ordinal);
        Assert.Equal("u-123", ReadUserId(sample.Observation.Storage["USER_INFO_FOR_BIZ"]));
        Assert.Contains(sample.Observation.Elements, e => e.Key == "xhs.pwd" && e.Value == "<redacted>");
        Assert.True(sample.Observation.Elements.First(e => e.Key == "xhs.body").Value!.Length <= 2001);

        // 脱敏后的样本必须仍能完整回放通过（账号读取与功能判定不依赖被抹除的 token）
        var report = PlatformScenarioReplay.Run(PlatformCatalog.CreateRegistry(), sample);
        Assert.True(report.Ok, string.Join("; ", report.Checks.Where(c => !c.Ok).Select(c => $"{c.Name}: expected={c.Expected} actual={c.Actual}")));
        Assert.Contains(report.Checks, c => c.Name == "adapter_smoke" && c.Ok);
    }

    private static string? ReadUserId(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("userId", out var el) ? el.GetString() : null;
    }

    [Fact]
    public void Redact_redacts_xsec_token_in_element_href_attributes_while_preserving_path()
    {
        var obs = new Observation
        {
            Url = "https://www.xiaohongshu.com/search_result?keyword=%E8%A3%85%E4%BF%AE",
            Elements =
            [
                new ElementSnapshot
                {
                    Key = "xhs.pub_card_cover", Safe = true,
                    Attributes = new Dictionary<string, string>
                    {
                        ["href"] = "/search_result/6b0fd40b000000003201d55d?xsec_token=RAW_XSEC_SECRET_999&xsec_source=&type=51#section",
                    },
                },
                new ElementSnapshot
                {
                    Key = "xhs.pub_note_tag", Safe = true,
                    Attributes = new Dictionary<string, string>
                    {
                        ["href"] = "https://www.xiaohongshu.com/user/profile/6561add0000000000802c0cd?xsec_token=RAW_XSEC_SECRET_888&xsec_source=pc_feed",
                    },
                },
            ],
        };

        var redacted = Moko.Application.DevProbe.ObservationRedactor.Redact(obs);
        var h1 = redacted.Elements[0].Attributes["href"];
        var h2 = redacted.Elements[1].Attributes["href"];
        Assert.DoesNotContain("RAW_XSEC_SECRET", h1 + h2, StringComparison.Ordinal);
        Assert.Contains("xsec_token=%3Credacted%3E", h1, StringComparison.Ordinal);
        Assert.Contains("type=51", h1, StringComparison.Ordinal);
        Assert.Contains("/search_result/6b0fd40b000000003201d55d", h1, StringComparison.Ordinal);
        Assert.DoesNotContain("#section", h1, StringComparison.Ordinal);
        Assert.Contains("/user/profile/6561add0000000000802c0cd", h2, StringComparison.Ordinal);
        Assert.Contains("xsec_token=%3Credacted%3E", h2, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_storage_keeps_long_account_json_valid_so_account_readback_survives()
    {
        // 真实线上 USER_INFO_FOR_BIZ 带长头像 URL 和字段，长度远超 200：硬截断会把 JSON 切断丢失 redId。
        var biz = new JsonObject
        {
            ["userId"] = "59e2112400000000000000aa",
            ["redId"] = "live_red_001",
            ["userName"] = "capture-user",
            ["phone"] = "13800138000",
            ["mobileNumber"] = "13900139000",
            ["userAvatar"] = "https://sns-avatar-qc.xhscdn.com/avatar/" + new string('a', 180),
            ["token"] = "should-not-leak",
            ["extraField"] = new string('x', 300),
        }.ToJsonString();
        var obs = new Observation
        {
            Storage = new Dictionary<string, string>
            {
                ["USER_INFO_FOR_BIZ"] = biz,
                ["USER_INFO"] = "{\"user\":{\"value\":{\"userId\":\"59e2112400000000000000aa\"}}}",
                ["snsWebPublishCurrentUser"] = "59e2112400000000000000aa",
            },
        };
        var redacted = ObservationRedactor.Redact(obs);
        using var parsed = JsonDocument.Parse(redacted.Storage["USER_INFO_FOR_BIZ"]);
        Assert.Equal("59e2112400000000000000aa", parsed.RootElement.GetProperty("userId").GetString());
        Assert.Equal("live_red_001", parsed.RootElement.GetProperty("redId").GetString());
        Assert.Equal("<redacted>", parsed.RootElement.GetProperty("token").GetString());
        Assert.DoesNotContain("should-not-leak", redacted.Storage["USER_INFO_FOR_BIZ"], StringComparison.Ordinal);
        Assert.DoesNotContain("13800138000", redacted.Storage["USER_INFO_FOR_BIZ"], StringComparison.Ordinal);
        Assert.DoesNotContain("13900139000", redacted.Storage["USER_INFO_FOR_BIZ"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Browser_gate_busy_returns_browser_busy_without_observing()
    {
        var (service, transport, gate, _) = CreateHarness();
        transport.IsConnected = true;
        await gate.WaitAsync();
        try
        {
            var response = await CallAsync(service, "probe", new JsonObject
            {
                ["selectors"] = new JsonArray("div.d-input input"),
            });
            Assert.False(response["ok"]?.GetValue<bool>() ?? true);
            Assert.Equal("browser_busy", response["error"]?["code"]?.GetValue<string>());
            Assert.Empty(transport.Observations);
        }
        finally
        {
            gate.Release();
        }
    }

    [Fact]
    public void Committed_baseline_samples_replay_offline_successfully()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var root = Path.Combine(AppContext.BaseDirectory, "Captures");
        var files = Directory.GetFiles(root, "*.json", SearchOption.AllDirectories);
        Assert.True(files.Length >= 2, $"应至少内置小红书与 Twitter 基线样本，实际找到 {files.Length} 个于 {root}");
        foreach (var file in files)
        {
            var sample = PlatformScenarioSample.Parse(File.ReadAllText(file));
            var report = PlatformScenarioReplay.Run(registry, sample);
            Assert.True(report.Ok, $"{file} 回放失败：{string.Join("; ", report.Checks.Where(c => !c.Ok).Select(c => $"{c.Name}: expected={c.Expected} actual={c.Actual}"))}");
        }
    }

    [Fact]
    public void Replay_fails_clearly_when_expectation_violated()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var sample = PlatformScenarioSample.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Captures", "xiaohongshu", "editor_baseline.json")));
        var broken = sample with
        {
            Expected = sample.Expected with
            {
                PageState = "published",
                Features = new Dictionary<string, string> { ["compose.post"] = "blocked" },
            },
        };
        var report = PlatformScenarioReplay.Run(registry, broken);
        Assert.False(report.Ok);
        Assert.Contains(report.Checks, c => c.Name == "page_state" && !c.Ok && c.Actual == "compose_editor");
        Assert.Contains(report.Checks, c => c.Name == "feature:compose.post" && !c.Ok);
    }

    private sealed class XiaohongshuSelectorLookup
    {
        public string ProtectedPublishCss { get; } =
            new Moko.Publishing.Xiaohongshu.XiaohongshuAdapter().Selectors
                .First(s => s.Key == "xhs.publish").Selector;
    }
}
