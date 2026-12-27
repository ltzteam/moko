using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Moko.Publishing;

namespace Moko.Application.DevProbe;

/// <summary>
/// 开发期探针在线命令分发。只读观察优先；交互原语不在这里开放，CDP AX 快照仍受会话级 CDP 开关门禁约束，
/// 浏览器读取统一经过共享互斥门避免与正式发布抢资源。
/// </summary>
public sealed class DevProbeService(
    PlatformRegistry registry,
    IBrowserPrimitiveTransport transport,
    SemaphoreSlim browserGate,
    DiagnosticSessionState cdpSession,
    IPlatformSensingService sensing,
    TimeProvider? timeProvider = null)
{
    private static readonly Regex SafeScenarioNameRegex = new(
        "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(50));

    private readonly PlatformRegistry _registry = registry;
    private readonly IBrowserPrimitiveTransport _transport = transport;
    private readonly SemaphoreSlim _browserGate = browserGate;
    private readonly DiagnosticSessionState _cdpSession = cdpSession;
    private readonly IPlatformSensingService _sensing = sensing;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<JsonObject> HandleAsync(JsonObject request, CancellationToken cancellationToken)
    {
        var requestId = request["request_id"]?.GetValue<string>();
        var command = request["command"]?.GetValue<string>() ?? "";
        var parameters = request["params"] as JsonObject ?? new JsonObject();

        try
        {
            JsonNode result = command switch
            {
                "doctor" => await DoctorAsync(cancellationToken).ConfigureAwait(false),
                "tabs" => await TabsAsync(cancellationToken).ConfigureAwait(false),
                "ax" => await AxAsync(parameters, cancellationToken).ConfigureAwait(false),
                "probe" => await ProbeAsync(parameters, cancellationToken).ConfigureAwait(false),
                "hit" => await HitAsync(parameters, cancellationToken).ConfigureAwait(false),
                "health" => await HealthAsync(parameters, cancellationToken).ConfigureAwait(false),
                "capture" => await CaptureAsync(parameters, cancellationToken).ConfigureAwait(false),
                _ => throw new DevProbeException("unknown_command", $"未知的开发探针命令：{command}", "支持：doctor、tabs、ax、probe、hit、health、capture。"),
            };
            return DevProbeProtocol.BuildResponse(requestId, true, result);
        }
        catch (DevProbeCommandException commandError)
        {
            return DevProbeProtocol.BuildResponse(requestId, false, result: commandError.Result, error: DevProbeProtocol.Error(commandError.Code, commandError.Message, commandError.Retryable, commandError.Hint));
        }
        catch (DevProbeException probeError)
        {
            return DevProbeProtocol.BuildResponse(requestId, false, error: DevProbeProtocol.Error(probeError.Code, probeError.Message, false, probeError.Hint));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return DevProbeProtocol.BuildResponse(requestId, false, error: DevProbeProtocol.Error("cancelled", "请求已被取消", retryable: true));
        }
        catch (TimeoutException error)
        {
            return DevProbeProtocol.BuildResponse(requestId, false, error: DevProbeProtocol.Error("observation_timeout", error.Message, true, "页面可能仍在加载或未注入 content script，请先刷新目标标签页再试。"));
        }
        catch (BrowserPrimitiveException error)
        {
            return DevProbeProtocol.BuildResponse(requestId, false, error: DevProbeProtocol.Error(error.Code, error.Message, error.Error.Retryable, "可运行 doctor 命令检查扩展连接状态。"));
        }
        catch (ExecutorException error)
        {
            var code = error.Message.Contains("未连接", StringComparison.Ordinal) || error.Message.Contains("disconnected", StringComparison.OrdinalIgnoreCase)
                ? "extension_disconnected"
                : "observe_failed";
            var hint = code == "extension_disconnected"
                ? "请确认桌面端正在运行且在 chrome://extensions 中已加载 Moko Observer；必要时重载扩展。"
                : "若刚重载扩展，请先手动刷新目标网页标签页以注入 content script。";
            return DevProbeProtocol.BuildResponse(requestId, false, error: DevProbeProtocol.Error(code, error.Message, true, hint));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException or FormatException)
        {
            return DevProbeProtocol.BuildResponse(requestId, false, error: DevProbeProtocol.Error("invalid_params", Truncate(error.Message, 400) ?? "参数错误"));
        }
    }

    private async Task<JsonObject> DoctorAsync(CancellationToken ct)
    {
        var checks = new JsonArray();
        void AddCheck(string name, string status, string detail, string? hint = null) =>
            checks.Add(new JsonObject { ["name"] = name, ["status"] = status, ["detail"] = detail, ["hint"] = hint });

        var connected = _transport.IsConnected;
        AddCheck(
            "extension_native_connected",
            connected ? "ok" : "fail",
            connected ? "扩展已通过 Native Messaging 连接到当前桌面进程" : "扩展未连接到当前桌面进程",
            connected ? null : "确认桌面端正在运行、Chrome 已加载 Moko Observer；若刚重启桌面端，请到 chrome://extensions 重载一次扩展以建立新 socket 连接。");

        AddCheck(
            "browser_gate",
            _browserGate.CurrentCount > 0 ? "ok" : "warn",
            _browserGate.CurrentCount > 0 ? "共享浏览器互斥门空闲" : "共享浏览器互斥门正被发布或诊断占用",
            _browserGate.CurrentCount > 0 ? null : "等待当前发布或诊断完成后再执行探针命令。");

        AddCheck(
            "diagnostic_cdp_session",
            "ok",
            _cdpSession.IsCdpEnabled ? "会话级 CDP 开关已开启（可使用 ax 命令）" : "会话级 CDP 开关未开启（probe/capture/health 不受影响；ax 需要开启）",
            _cdpSession.IsCdpEnabled ? null : "如需 AX 树快照，在桌面端「发布 → 诊断工具」开启会话级 CDP 诊断。");

        if (connected)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                var info = await _transport.GetExtensionInfoAsync(cts.Token).ConfigureAwait(false);
                if (info is not null)
                {
                    AddCheck("extension_info", "ok", $"version={info.ExtensionVersion}, build={info.BuildId ?? "unknown"}, protocol={info.ProtocolVersion}, cdp_available={info.CdpAvailable}, primitives={string.Join(",", info.SupportedPrimitives)}");
                }
                else
                {
                    AddCheck("extension_info", "warn", "未获取到扩展信息", "重载 Moko Observer 扩展以确认 background 模块已加载。");
                }
            }
            catch (Exception error)
            {
                AddCheck("extension_info", "warn", $"查询扩展信息失败：{Truncate(error.Message, 160)}", "扩展版本可能过旧，请到 chrome://extensions 重载 Moko Observer。");
            }

            try
            {
                var tabs = await ListTabsAsync(ct).ConfigureAwait(false);
                var active = ResolveActiveTab(tabs);
                if (active is null)
                {
                    AddCheck("active_tab", "warn", "没有找到普通网页标签页", "打开一个小红书/Twitter/fixture 标签页再试。");
                }
                else
                {
                    var match = PlatformRecognizer.Recognize(active.Url, null, _registry.SensingProfiles);
                    AddCheck("active_tab", active.Restricted ? "warn" : "ok",
                        $"tab_id={active.TabId}, platform={match.PlatformId ?? "未识别"}, restricted={active.Restricted}, observable_by_content_script={active.ObservableByContentScript}, url={ObservationRedactor.SanitizeUrl(active.Url)}");

                    if (!active.Restricted)
                    {
                        var contentScriptOk = await TryProbeBodyAsync(active.TabId, ct).ConfigureAwait(false);
                        AddCheck(
                            "content_script_injected",
                            contentScriptOk ? "ok" : "fail",
                            contentScriptOk ? "content script 只读观察可达" : "content script 未响应（页面未注入或正在加载）",
                            contentScriptOk ? null : "扩展重载不会向已打开的旧标签页补注入脚本：请手动刷新（⌘R）目标网页标签页后重试。");
                    }
                }
            }
            catch (Exception error)
            {
                AddCheck("active_tab", "warn", $"标签页探测异常：{Truncate(error.Message, 160)}");
            }
        }

        var failed = checks.OfType<JsonObject>().Count(c => c["status"]?.GetValue<string>() == "fail");
        return new JsonObject
        {
            ["overall_ok"] = failed == 0,
            ["failed_checks"] = failed,
            ["cdp_enabled"] = _cdpSession.IsCdpEnabled,
            ["checks"] = checks,
        };
    }

    private async Task<bool> TryProbeBodyAsync(ulong tabId, CancellationToken ct)
    {
        if (!await _browserGate.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)) return false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            await _transport.ObserveAsync(new ObservationQuery
            {
                TabId = tabId,
                Selectors = [new SelectorQuery { Key = "__moko_doctor_body", Selector = "body" }],
                StorageKeys = [],
                MaxAttempts = 2,
            }, timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
        finally
        {
            _browserGate.Release();
        }
    }

    private async Task<JsonObject> TabsAsync(CancellationToken ct)
    {
        EnsureConnected();
        var tabs = await ListTabsAsync(ct).ConfigureAwait(false);
        var items = new JsonArray();
        foreach (var tab in tabs)
        {
            var match = PlatformRecognizer.Recognize(tab.Url, null, _registry.SensingProfiles);
            items.Add(new JsonObject
            {
                ["tab_id"] = tab.TabId,
                ["window_id"] = tab.WindowId,
                ["title"] = Truncate(tab.Title, 80),
                ["url"] = ObservationRedactor.SanitizeUrl(tab.Url),
                ["active"] = tab.Active,
                ["status"] = tab.Status,
                ["restricted"] = tab.Restricted,
                ["observable_by_content_script"] = tab.ObservableByContentScript,
                ["platform_id"] = match.PlatformId,
                ["is_local_fixture"] = match.IsLocalFixture,
            });
        }
        return new JsonObject { ["count"] = items.Count, ["tabs"] = items };
    }

    private async Task<JsonObject> AxAsync(JsonObject parameters, CancellationToken ct)
    {
        EnsureConnected();
        if (!_cdpSession.IsCdpEnabled)
        {
            throw new DevProbeCommandException(
                "diagnostic_cdp_disabled",
                "AX 快照需要会话级 CDP 诊断开关；当前开关关闭，未执行任何 CDP attach。",
                hint: "在桌面端「发布 → 诊断工具」开启「开启 CDP 诊断」后重试；若只查 DOM selector，可直接用 `probe` 命令（无需 CDP）。");
        }

        var requestedTabId = ReadNullableULong(parameters, "tab_id");
        var tabs = await ListTabsAsync(ct).ConfigureAwait(false);
        var tab = ResolveTab(tabs, requestedTabId);
        var maxNodes = ReadInt(parameters, "max_nodes", 1500, 50, 5000);
        var limit = ReadInt(parameters, "limit", 200, 1, 2000);
        var includeAll = parameters["all"]?.GetValue<bool>() == true;
        var filter = parameters["filter"]?.GetValue<string>()?.Trim();

        var probeParams = new JsonObject
        {
            ["snapshot_kind"] = "ax",
            ["max_nodes"] = maxNodes,
        };
        if (parameters["max_depth"] is JsonValue depthValue && depthValue.TryGetValue<int>(out var maxDepth))
            probeParams["max_depth"] = maxDepth;
        if (parameters["scope_ref"]?.GetValue<string>() is { Length: > 0 } scopeRef)
            probeParams["scope_ref"] = scopeRef;

        if (!await _browserGate.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
            throw BrowserBusyException();

        BrowserPrimitiveResult result;
        try
        {
            result = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = BrowserPrimitiveNames.Snapshot,
                Mode = BrowserPrimitiveModes.DiagnosticCdp,
                TabId = tab.TabId,
                Params = probeParams,
                TimeoutMs = 15000,
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _browserGate.Release();
        }

        if (!result.Ok)
        {
            throw new DevProbeCommandException(
                result.Error?.Code ?? "ax_snapshot_failed",
                result.Error?.Message ?? "AX 快照失败",
                result.Error?.Retryable ?? false,
                result.Error?.Code == "diagnostic_cdp_disabled" ? "请先在诊断页开启会话级 CDP 开关。" : "可运行 doctor 检查扩展状态与 CDP attach 情况。");
        }

        var rootResult = result.Result as JsonObject;
        var flat = new List<JsonObject>();
        FlattenAxNodes(rootResult?["nodes"] as JsonArray, parentPath: "", depth: 0, flat);
        var filtered = flat.Where(item => MatchesAxFilter(item, includeAll, filter)).ToList();
        var page = filtered.Take(limit).ToList();
        var itemsJson = new JsonArray(page.Select(p => (JsonNode)p.DeepClone()).ToArray());

        return new JsonObject
        {
            ["tab_id"] = tab.TabId,
            ["snapshot_id"] = rootResult?["snapshot_id"]?.GetValue<string>(),
            ["node_count"] = rootResult?["node_count"]?.GetValue<int>() ?? flat.Count,
            ["flattened_count"] = flat.Count,
            ["matched_count"] = filtered.Count,
            ["returned_count"] = page.Count,
            ["truncated"] = (rootResult?["truncated"]?.GetValue<bool>() ?? false) || filtered.Count > page.Count,
            ["hint"] = "节点里的 ref（如 @e3）来自本次 CDP 快照，可与诊断页 snapshot/click/fill 原语结合理解页面；正式开发 selector 请使用 probe 试算 CSS。",
            ["items"] = itemsJson,
        };
    }

    private static void FlattenAxNodes(JsonArray? nodes, string parentPath, int depth, List<JsonObject> output)
    {
        if (nodes is null) return;
        foreach (var nodeObj in nodes.OfType<JsonObject>())
        {
            var role = nodeObj["role"]?.GetValue<string>() ?? "unknown";
            var name = nodeObj["name"]?.GetValue<string>();
            var segment = string.IsNullOrWhiteSpace(name) ? role : $"{role}({Truncate(name, 24)})";
            var path = string.IsNullOrEmpty(parentPath) ? segment : $"{parentPath} > {segment}";
            var item = new JsonObject
            {
                ["ref"] = nodeObj["ref"]?.DeepClone(),
                ["role"] = role,
                ["name"] = name,
                ["value"] = nodeObj["value"]?.DeepClone(),
                ["description"] = nodeObj["description"]?.DeepClone(),
                ["depth"] = depth,
                ["path"] = Truncate(path, 240),
            };
            if (nodeObj["properties"] is JsonObject props) item["properties"] = props.DeepClone();
            output.Add(item);
            FlattenAxNodes(nodeObj["children"] as JsonArray, path, depth + 1, output);
        }
    }

    private static bool MatchesAxFilter(JsonObject item, bool includeAll, string? filter)
    {
        if (!includeAll && string.IsNullOrEmpty(item["ref"]?.GetValue<string>()))
        {
            var role = item["role"]?.GetValue<string>() ?? "";
            if (role is not ("dialog" or "heading" or "alert" or "group" or "form" or "main" or "tablist"))
                return false;
        }
        if (string.IsNullOrWhiteSpace(filter)) return true;
        foreach (var field in new[] { "ref", "role", "name", "value", "description", "path" })
        {
            var text = item[field]?.GetValue<string>() ?? "";
            if (text.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>只读回读一次扩展 hit_test（elementFromPoint 包含判定）的真实结果与桥接异常，供研发定位命中问题。</summary>
    private async Task<JsonObject> HitAsync(JsonObject parameters, CancellationToken ct)
    {
        EnsureConnected();
        var target = parameters["target"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(target)) throw new DevProbeException("invalid_params", "hit 需要提供 target（如 key 或 key#flatIndex）。");
        var xNode = parameters["x"]; var yNode = parameters["y"];
        var x = xNode?.GetValue<double>() ?? double.NaN;
        var y = yNode?.GetValue<double>() ?? double.NaN;

        var queries = new List<SelectorQuery>();
        if (parameters["selectors"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                List<string>? attrs = null;
                if (obj["attributes"] is JsonArray aarr)
                    attrs = aarr.Select(a => a?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList();
                queries.Add(new SelectorQuery
                {
                    Key = obj["key"]?.GetValue<string>() ?? "",
                    Selector = obj["selector"]?.GetValue<string>() ?? "",
                    Attributes = attrs ?? [],
                    Exclude = obj["exclude"]?.GetValue<string>(),
                    Read = ReadRule.Auto,
                });
            }
        }

        var tabId = ReadNullableULong(parameters, "tab_id");
        var query = new ObservationQuery { TabId = tabId, Selectors = queries, StorageKeys = [] };
        try
        {
            var hit = await _transport.VerifyTargetAsync(query, target, x, y, ct).ConfigureAwait(false);
            return new JsonObject { ["hit"] = hit, ["target"] = target, ["x"] = x, ["y"] = y };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new JsonObject { ["hit"] = false, ["bridge_exception"] = ex.GetType().Name, ["bridge_message"] = ex.Message, ["target"] = target, ["x"] = x, ["y"] = y };
        }
    }

    private async Task<JsonObject> ProbeAsync(JsonObject parameters, CancellationToken ct)
    {
        EnsureConnected();
        if (parameters["selectors"] is not JsonArray selectorInputs || selectorInputs.Count == 0)
            throw new DevProbeException("invalid_params", "probe 需要提供非空 selectors 数组（字符串 CSS 或 {selector, key?, read?} 对象）。");
        if (selectorInputs.Count > 50)
            throw new DevProbeException("invalid_params", "单次 probe 最多支持 50 个候选 selector，请分批测试。");

        var queries = new List<SelectorQuery>();
        var keyToCss = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in selectorInputs)
        {
            string css;
            string? explicitKey = null;
            string? readRaw = null;
            string? exclude = null;
            List<string>? attributes = null;
            if (item is JsonValue sv && sv.TryGetValue<string>(out var rawCss))
            {
                css = rawCss;
            }
            else if (item is JsonObject obj)
            {
                css = obj["selector"]?.GetValue<string>() ?? "";
                explicitKey = obj["key"]?.GetValue<string>();
                readRaw = obj["read"]?.GetValue<string>();
                exclude = obj["exclude"]?.GetValue<string>();
                if (obj["attributes"] is JsonArray attrArray)
                {
                    attributes = attrArray
                        .Select(a => a?.GetValue<string>())
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Select(a => a!.Trim())
                        .Distinct(StringComparer.Ordinal)
                        .Take(30)
                        .ToList();
                }
            }
            else
            {
                throw new DevProbeException("invalid_params", "selectors 数组元素必须是字符串或对象。");
            }

            css = css.Trim();
            if (css.Length == 0 || css.Length > 2000)
                throw new DevProbeException("invalid_params", "CSS selector 不能为空且长度不能超过 2000。");

            var key = string.IsNullOrWhiteSpace(explicitKey) ? $"p{index}" : explicitKey.Trim();
            if (!seenKeys.Add(key))
                throw new DevProbeException("invalid_params", $"selector key 重复：{key}");

            var rule = ReadRule.Auto;
            if (!string.IsNullOrWhiteSpace(readRaw) && !Enum.TryParse(readRaw, ignoreCase: true, out rule))
                throw new DevProbeException("invalid_params", $"不支持的 read 规则：{readRaw}（可选 auto/value/text/paragraphs）");

            keyToCss[key] = css;
            queries.Add(new SelectorQuery
            {
                Key = key,
                Selector = css,
                Attributes = attributes ?? [],
                Exclude = string.IsNullOrWhiteSpace(exclude) ? null : exclude,
                Read = rule,
            });
            index++;
        }

        var requestedTabId = ReadNullableULong(parameters, "tab_id");
        var tabs = await ListTabsAsync(ct).ConfigureAwait(false);
        var tab = ResolveTab(tabs, requestedTabId);

        Observation observation;
        if (!await _browserGate.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
            throw BrowserBusyException();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            observation = await _transport.ObserveAsync(new ObservationQuery
            {
                TabId = tab.TabId,
                Selectors = queries,
                StorageKeys = [],
                MaxAttempts = 3,
            }, timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _browserGate.Release();
        }

        var effectiveUrl = string.IsNullOrWhiteSpace(observation.Url) ? tab.Url : observation.Url;
        var explicitPlatform = parameters["platform"]?.GetValue<string>();
        var match = PlatformRecognizer.Recognize(effectiveUrl, observation, _registry.SensingProfiles);
        var profileId = explicitPlatform ?? match.PlatformId;
        var profile = profileId is not null ? _registry.TryGetSensingProfile(profileId) : null;
        var protectedCss = BuildProtectedCssList(profile);

        var resultItems = new JsonArray();
        foreach (var query in queries)
        {
            var matches = observation.Elements.Where(e => string.Equals(e.Key, query.Key, StringComparison.Ordinal)).ToList();
            var safeMatches = matches.Where(e => e.Safe).ToList();
            var visibleCount = matches.Count(m => m.Visible);
            var enabledCount = matches.Count(m => m.Enabled);
            var overlap = protectedCss.Count(p => CssOverlaps(query.Selector, p));
            var samples = new JsonArray();
            foreach (var sample in matches.Take(8))
            {
                samples.Add(new JsonObject
                {
                    ["role"] = sample.Role,
                    ["text"] = Truncate(sample.Text, 120),
                    ["value"] = Truncate(sample.Value, 200),
                    ["visible"] = sample.Visible,
                    ["enabled"] = sample.Enabled,
                    ["safe"] = sample.Safe,
                    ["bounds"] = new JsonObject { ["x"] = sample.Bounds.X, ["y"] = sample.Bounds.Y, ["width"] = sample.Bounds.Width, ["height"] = sample.Bounds.Height },
                    ["attributes"] = JsonSerializer.SerializeToNode(sample.Attributes, MokoJson.Options),
                });
            }

            resultItems.Add(new JsonObject
            {
                ["key"] = query.Key,
                ["selector"] = query.Selector,
                ["match_count"] = matches.Count,
                ["safe_count"] = safeMatches.Count,
                ["visible_count"] = visibleCount,
                ["enabled_count"] = enabledCount,
                ["unique_visible"] = visibleCount == 1,
                ["ambiguous"] = visibleCount > 1,
                ["protected_overlap"] = overlap > 0,
                ["protected_hint"] = overlap > 0 ? "该 selector 与平台保护提交 selector 重叠，属于受保护发布/提交按钮，请谨慎使用。" : null,
                ["samples"] = samples,
            });
        }

        return new JsonObject
        {
            ["tab_id"] = observation.TabId ?? tab.TabId,
            ["url"] = ObservationRedactor.SanitizeUrl(effectiveUrl),
            ["platform_id"] = profile?.PlatformId ?? match.PlatformId,
            ["is_local_fixture"] = match.IsLocalFixture,
            ["results"] = resultItems,
            ["note"] = "以上为只读试算结果（未点击、未写入、未改 DOM）；protected_overlap 为 CSS 字符串重叠提示。",
        };
    }

    private List<string> BuildProtectedCssList(PlatformSensingProfile? profile)
    {
        if (profile is null) return [];
        var allSelectors = _registry.GetSelectors(profile.PlatformId);
        var list = new List<string>();
        foreach (var key in profile.ProtectedCommitSelectorKeys)
        {
            var found = allSelectors.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal));
            if (found is not null) list.Add(found.Selector);
        }
        list.AddRange(profile.ProtectedCommitSelectors);
        return list.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
    }

    private static bool CssOverlaps(string candidate, string protectedCss)
    {
        var c = candidate.Trim();
        var p = protectedCss.Trim();
        if (c.Length == 0 || p.Length == 0) return false;
        return c.Equals(p, StringComparison.OrdinalIgnoreCase) ||
            c.Contains(p, StringComparison.Ordinal) ||
            p.Contains(c, StringComparison.Ordinal);
    }

    private async Task<JsonObject> HealthAsync(JsonObject parameters, CancellationToken ct)
    {
        EnsureConnected();
        var platform = parameters["platform"]?.GetValue<string>()?.Trim();
        if (!string.IsNullOrEmpty(platform) && _registry.TryGetSensingProfile(platform) is null)
            throw new DevProbeException("unknown_platform", $"未注册的感知平台：{platform}", $"可选：{string.Join("、", _registry.SensingProfiles.Select(p => p.PlatformId))}");

        var tabId = ReadNullableULong(parameters, "tab_id");
        var fresh = parameters["fresh"]?.GetValue<bool>() ?? false;
        var inspect = await _sensing.InspectPlatformAsync(new InspectPlatformRequest
        {
            TabId = tabId,
            ExpectedPlatformId = string.IsNullOrEmpty(platform) ? null : platform,
            CheckSelectors = true,
            Fresh = fresh,
        }, ct).ConfigureAwait(false);

        var verifyPlatform = platform ?? inspect.Platform.PlatformId;
        SelectorHealthReport? verify = null;
        if (!string.IsNullOrWhiteSpace(verifyPlatform))
        {
            // 1.5s 微缓存会让第二次感知直接复用同一次观察，避免重复读页面。
            verify = await _sensing.VerifySelectorsAsync(new VerifySelectorsRequest
            {
                TabId = tabId,
                PlatformId = verifyPlatform,
                Fresh = false,
            }, ct).ConfigureAwait(false);
        }

        var featureArray = new JsonArray(inspect.Features.Select(f => (JsonNode)new JsonObject
        {
            ["id"] = f.FeatureId,
            ["name"] = f.DisplayName,
            ["availability"] = f.Availability,
            ["reason_code"] = f.ReasonCode,
            ["reason"] = f.Reason,
            ["presence"] = f.Presence,
        }).ToArray());

        JsonObject selectorSummary;
        if (verify is null)
        {
            selectorSummary = new JsonObject { ["checked"] = false, ["reason"] = "未能确定平台，未执行 selector 体检" };
        }
        else
        {
            var problemKeys = verify.Selectors
                .Where(s => s.Applicability == "applicable" && s.Status is "missing" or "ambiguous" or "hidden_only")
                .Take(30)
                .Select(s => $"{s.Key}({s.Status}, match={s.MatchCount})")
                .ToArray();
            selectorSummary = new JsonObject
            {
                ["checked"] = true,
                ["status"] = verify.Status,
                ["summary_counts"] = JsonSerializer.SerializeToNode(verify.SummaryCounts, MokoJson.Options),
                ["problem_selectors"] = new JsonArray(problemKeys.Select(k => (JsonNode)k).ToArray()),
                ["fixture_status"] = verify.FixtureStatus,
            };
        }

        return new JsonObject
        {
            ["ok"] = inspect.Ok,
            ["tab_id"] = inspect.Tab?.TabId ?? tabId ?? 0,
            ["url"] = inspect.Tab?.Url ?? "",
            ["environment"] = inspect.Tab?.Environment ?? "unknown",
            ["platform"] = inspect.Platform.PlatformId,
            ["platform_mismatch"] = inspect.Platform.PlatformMismatch,
            ["page_state"] = new JsonObject
            {
                ["id"] = inspect.PageState.Id,
                ["label"] = inspect.PageState.Label,
                ["is_editor_ready"] = inspect.PageState.IsEditorReady,
                ["blockers"] = new JsonArray(inspect.PageState.Blockers.Select(b => (JsonNode)$"{b.Code}: {b.Message}").ToArray()),
            },
            ["account"] = inspect.Account is null ? null : new JsonObject { ["account_id"] = inspect.Account.AccountId, ["display_name"] = inspect.Account.DisplayName },
            ["account_read_status"] = inspect.AccountReadStatus,
            ["error"] = inspect.Error is null ? null : new JsonObject { ["code"] = inspect.Error.Code, ["message"] = inspect.Error.Message },
            ["features"] = featureArray,
            ["selectors"] = selectorSummary,
        };
    }

    private async Task<JsonObject> CaptureAsync(JsonObject parameters, CancellationToken ct)
    {
        EnsureConnected();
        var scenario = parameters["scenario"]?.GetValue<string>()?.Trim() ?? "";
        if (!SafeScenarioNameRegex.IsMatch(scenario))
            throw new DevProbeException("invalid_scenario_name", "scenario 只能是 1-64 位字母/数字/点/下划线/连字符（且以字母数字开头），禁止路径字符。");

        var requestedTabId = ReadNullableULong(parameters, "tab_id");
        var tabs = await ListTabsAsync(ct).ConfigureAwait(false);
        var tab = ResolveTab(tabs, requestedTabId);
        var explicitPlatform = parameters["platform"]?.GetValue<string>()?.Trim();
        if (!string.IsNullOrEmpty(explicitPlatform) && _registry.TryGetSensingProfile(explicitPlatform) is null)
            throw new DevProbeException("unknown_platform", $"未注册的感知平台：{explicitPlatform}");

        var initialMatch = PlatformRecognizer.Recognize(tab.Url, null, _registry.SensingProfiles);
        var capturePlatformId = explicitPlatform ?? initialMatch.PlatformId;

        Observation rawObservation;
        if (!await _browserGate.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
            throw BrowserBusyException();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            // 用目标平台（或初判未知时的全平台并集）selector 全集与账号 storage key 采集，保证样本足以回放 Adapter 状态机。
            var selectors = capturePlatformId is not null
                ? _registry.GetSelectors(capturePlatformId)
                : _registry.SensingProfiles.SelectMany(p => _registry.GetSelectors(p.PlatformId)).GroupBy(s => s.Key, StringComparer.Ordinal).Select(g => g.First()).ToArray();
            var storageKeys = capturePlatformId is not null
                ? _registry.TryGetSensingProfile(capturePlatformId)?.AccountStorageKeys ?? []
                : _registry.SensingProfiles.SelectMany(p => p.AccountStorageKeys).Distinct(StringComparer.Ordinal).ToArray();
            rawObservation = await _transport.ObserveAsync(new ObservationQuery
            {
                TabId = tab.TabId,
                Selectors = selectors,
                StorageKeys = storageKeys,
                MaxAttempts = 3,
            }, timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _browserGate.Release();
        }

        var observation = ObservationRedactor.Redact(rawObservation);
        var match = PlatformRecognizer.Recognize(observation.Url, observation, _registry.SensingProfiles);
        var platformId = explicitPlatform ?? match.PlatformId;
        var profile = platformId is not null ? _registry.TryGetSensingProfile(platformId) : null;
        if (profile is null)
            throw new DevProbeCommandException("platform_required", "无法自动识别当前页面的平台，无法生成有效样本。", hint: "请显式指定 --platform xiaohongshu 或 --platform twitter，或确认当前在已注册的感知平台页面。");

        var pageState = PageStateEvaluator.Evaluate(profile, observation.Url, observation, ambientReason: null);
        AccountInfo? account = null;
        if (_registry.Adapters.TryGetValue(profile.PlatformId, out var adapter) && adapter is IPlatformTargetReader targetReader)
        {
            try
            {
                var accountData = targetReader.ReadAccount(observation);
                if (accountData is not null) account = new AccountInfo { AccountId = accountData.AccountId, DisplayName = accountData.DisplayName };
            }
            catch { }
        }

        var features = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var feature in profile.Features)
        {
            var probe = FeatureTruthEvaluator.Evaluate(feature, profile, pageState, observation, account, ambientReason: null);
            features[feature.Id] = probe.Availability;
        }

        var adapterSmoke = _registry.Adapters.TryGetValue(profile.PlatformId, out var authoringAdapter) && authoringAdapter.Capability.IsAuthoring;
        var sample = new PlatformScenarioSample
        {
            SchemaVersion = 1,
            Platform = profile.PlatformId,
            Scenario = scenario,
            Note = parameters["note"]?.GetValue<string>(),
            CapturedAt = _timeProvider.GetUtcNow(),
            SourceOrigin = SafeOrigin(observation.Url),
            Expected = new PlatformScenarioExpected
            {
                PlatformId = profile.PlatformId,
                PageState = pageState.Id,
                Features = features,
                AdapterSmoke = adapterSmoke,
            },
            Observation = observation,
        };

        return new JsonObject
        {
            ["platform"] = profile.PlatformId,
            ["scenario"] = scenario,
            ["page_state"] = pageState.Id,
            ["environment"] = PlatformRecognizer.DetermineEnvironment(observation.Url, match),
            ["element_count"] = observation.Elements.Count,
            ["suggested_relative_path"] = $"fixtures/captures/{profile.PlatformId}/{scenario}.json",
            ["note"] = "样本已脱敏（storage 敏感字段、URL query 非白名单参数、密码与超长文本）。expected 为当前感知规则的判定快照，可用 replay 离线回归；若当前页面本就有识别误判，请先修正 expected 或 Profile 再入库。",
            ["sample"] = sample.ToJsonNode(),
        };
    }

    private async Task<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(CancellationToken ct)
    {
        var result = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
        {
            Primitive = BrowserPrimitiveNames.ListTabs,
            Mode = BrowserPrimitiveModes.Standard,
            TimeoutMs = 4000,
        }, ct).ConfigureAwait(false);
        if (!result.Ok)
            throw new BrowserPrimitiveException(result.Error ?? new BrowserPrimitiveError { Code = "list_tabs_failed", Message = "list_tabs 调用失败" });
        return BrowserTabInfo.ParseList(result.Result);
    }

    private static BrowserTabInfo ResolveTab(IReadOnlyList<BrowserTabInfo> tabs, ulong? requestedTabId)
    {
        if (requestedTabId is { } tid)
            return tabs.FirstOrDefault(t => t.TabId == tid)
                ?? throw new DevProbeException("target_tab_closed", $"目标标签页 {tid} 不存在或已关闭。", "使用 tabs 命令查看当前有效 tab_id。");

        return ResolveActiveTab(tabs)
            ?? throw new DevProbeException("no_target_tab", "未找到可用的普通网页标签页。", "请在 Chrome 中打开目标平台页面或显式传入 tab_id。");
    }

    private static BrowserTabInfo? ResolveActiveTab(IReadOnlyList<BrowserTabInfo> tabs) =>
        tabs.Where(t => !t.Restricted).FirstOrDefault(t => t.Active) ?? tabs.FirstOrDefault(t => !t.Restricted);

    private void EnsureConnected()
    {
        if (!_transport.IsConnected)
        {
            throw new DevProbeCommandException(
                "extension_disconnected",
                "浏览器扩展未连接到当前桌面进程。",
                hint: "确认桌面端正在运行，并在 chrome://extensions 中重载一次 Moko Observer 使其连接当前进程的 native.sock。");
        }
    }

    private static DevProbeCommandException BrowserBusyException() =>
        new("browser_busy", "浏览器正被发布或诊断任务占用，开发探针未执行，未抢占浏览器。", retryable: true, hint: "请等待当前发布或诊断结束后再重试。");

    private static ulong? ReadNullableULong(JsonObject input, string key)
    {
        if (input[key] is not { } node) return null;
        if (node is JsonValue value && value.TryGetValue<ulong>(out var id)) return id;
        if (ulong.TryParse(node.ToJsonString().Trim('"'), out var parsed)) return parsed;
        throw new DevProbeException("invalid_params", $"{key} 必须是非负整数");
    }

    private static int ReadInt(JsonObject input, string key, int fallback, int min, int max)
    {
        if (input[key] is JsonValue value && value.TryGetValue<int>(out var parsed))
            return Math.Clamp(parsed, min, max);
        return fallback;
    }

    private static string SafeOrigin(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https") ? uri.GetLeftPart(UriPartial.Authority) : "";

    private static string? Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? text : text.Length <= max ? text : text[..max] + "…";

    private sealed class DevProbeCommandException(string code, string message, bool retryable = false, string? hint = null, JsonNode? result = null) : Exception(message)
    {
        public string Code { get; } = code;
        public bool Retryable { get; } = retryable;
        public string? Hint { get; } = hint;
        public JsonNode? Result { get; } = result;
    }
}
