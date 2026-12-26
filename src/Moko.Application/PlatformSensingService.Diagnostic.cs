using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Moko.Publishing;

namespace Moko.Application;

public sealed record DiagnosticAuditRecord(
    DateTimeOffset Timestamp,
    string Primitive,
    string Mode,
    ulong? TabId,
    string OriginPath,
    bool Confirmed,
    bool Protected,
    long DurationMs,
    bool Ok,
    string? ErrorCode,
    string? Operation = null,
    string? ScriptHash = null,
    int? ScriptLength = null);

public sealed partial class PlatformSensingService
{
    private static readonly HashSet<string> KnownDiagnosticPrimitives = new(StringComparer.Ordinal)
    {
        BrowserPrimitiveNames.ListTabs,
        BrowserPrimitiveNames.Snapshot,
        BrowserPrimitiveNames.Navigate,
        BrowserPrimitiveNames.Click,
        BrowserPrimitiveNames.Fill,
        BrowserPrimitiveNames.Upload,
        BrowserPrimitiveNames.KeyPress,
        BrowserPrimitiveNames.Scroll,
        BrowserPrimitiveNames.Screenshot,
        BrowserPrimitiveNames.Network,
        BrowserPrimitiveNames.WaitFor,
        BrowserPrimitiveNames.Evaluate,
    };

    private static readonly HashSet<string> StateChangingPrimitives = new(StringComparer.Ordinal)
    {
        BrowserPrimitiveNames.Navigate, BrowserPrimitiveNames.Click, BrowserPrimitiveNames.Fill,
        BrowserPrimitiveNames.Upload, BrowserPrimitiveNames.KeyPress, BrowserPrimitiveNames.Scroll,
        BrowserPrimitiveNames.Evaluate,
    };

    private readonly object _auditSync = new();
    private readonly List<DiagnosticAuditRecord> _auditLog = [];
    private BrowserPrimitiveCoordinator? _coordinatorFallback;

    private BrowserPrimitiveCoordinator Coordinator => _transport as BrowserPrimitiveCoordinator ?? (_coordinatorFallback ??= new BrowserPrimitiveCoordinator(_transport, null, _cdpSession));

    public IReadOnlyList<DiagnosticAuditRecord> GetDiagnosticAuditLog()
    {
        lock (_auditSync) return _auditLog.ToArray();
    }

    public async Task<DiagnosticActionResult> RunDiagnosticActionAsync(DiagnosticActionRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var primitive = request.Primitive ?? "";
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? BrowserPrimitiveModes.Standard : request.Mode;

        if (!KnownDiagnosticPrimitives.Contains(primitive))
            return FailAction(request, primitive, mode, "unsupported_primitive", $"不支持的诊断原语：{primitive}");

        if (mode is not (BrowserPrimitiveModes.Standard or BrowserPrimitiveModes.DiagnosticCdp))
            return FailAction(request, primitive, mode, "unsupported_mode", $"不支持的执行模式：{mode}");

        JsonObject parameters;
        try
        {
            parameters = string.IsNullOrWhiteSpace(request.ParamsJson)
                ? new JsonObject()
                : JsonNode.Parse(request.ParamsJson) as JsonObject ?? throw new JsonException("params 必须是 JSON 对象");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return FailAction(request, primitive, mode, "invalid_params", "params JSON 解析失败：" + Truncate(error.Message, 160));
        }

        if (primitive != BrowserPrimitiveNames.ListTabs && (request.TabId is not { } tid || tid == 0))
            return FailAction(request, primitive, mode, "tab_id_required", "非 list_tabs 原语必须提供有效的 TabId");

        if (primitive == BrowserPrimitiveNames.ListTabs)
        {
            var listOutcome = await ExecuteThroughChannelAsync(request, primitive, mode, null, parameters, cancellationToken).ConfigureAwait(false);
            RecordAudit(request, primitive, mode, null, "", false, false, stopwatch.ElapsedMilliseconds, listOutcome.Ok, listOutcome.Error?.Code);
            return listOutcome with { DurationMs = stopwatch.ElapsedMilliseconds };
        }

        // 1. 现场查询目标 tab 的真实当前 URL，绝不信任调用方在 ParamsJson 里填写的 url。
        if (!_transport.IsConnected)
        {
            var disconnected = FailAction(request, primitive, mode, "extension_disconnected", "浏览器扩展未连接");
            RecordAudit(request, primitive, mode, request.TabId, "", request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, disconnected.Error?.Code);
            return disconnected;
        }

        string realUrl = "";
        try
        {
            var tabsResult = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = BrowserPrimitiveNames.ListTabs,
                Mode = BrowserPrimitiveModes.Standard,
                TimeoutMs = 5000,
            }, cancellationToken).ConfigureAwait(false);
            if (!tabsResult.Ok)
            {
                var code = tabsResult.Error?.Code ?? "extension_disconnected";
                var failure = FailAction(request, primitive, mode, code, tabsResult.Error?.Message ?? "无法查询目标标签页");
                RecordAudit(request, primitive, mode, request.TabId, "", request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, code);
                return failure;
            }
            var tabs = BrowserTabInfo.ParseList(tabsResult.Result);
            var tab = tabs.FirstOrDefault(t => t.TabId == request.TabId.GetValueOrDefault());
            if (tab is null)
            {
                var closed = FailAction(request, primitive, mode, "target_tab_closed", $"目标标签页 {request.TabId} 已关闭或不存在");
                RecordAudit(request, primitive, mode, request.TabId, "", request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "target_tab_closed");
                return closed;
            }
            realUrl = tab.Url;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            var failure = FailAction(request, primitive, mode, "extension_disconnected", "标签页查询失败：" + Truncate(error.Message, 120));
            RecordAudit(request, primitive, mode, request.TabId, "", request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, failure.Error?.Code);
            return failure;
        }

        var origin = SafeOrigin(realUrl);
        var path = SafePath(realUrl);
        var originPath = origin + path;
        var isLocal = IsLocalDiagnosticOrigin(realUrl);
        var isRestricted = IsRestrictedUrl(realUrl);

        // 2. CDP 会话开关检查
        if (mode == BrowserPrimitiveModes.DiagnosticCdp && !_cdpSession.IsCdpEnabled)
        {
            var disabled = FailAction(request, primitive, mode, "diagnostic_cdp_disabled", "会话级 CDP 诊断模式未开启；请先在诊断页显式开启。", tabId: request.TabId);
            RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, disabled.Error?.Code);
            return disabled;
        }
        if (primitive == BrowserPrimitiveNames.Network && mode != BrowserPrimitiveModes.DiagnosticCdp)
        {
            var badMode = FailAction(request, primitive, mode, "unsupported_mode", "network 原语仅在 diagnostic_cdp 模式可用", tabId: request.TabId);
            RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "unsupported_mode");
            return badMode;
        }

        if (isRestricted)
        {
            var restricted = FailAction(request, primitive, mode, "restricted_tab", "目标标签页是浏览器内部页等受限页面", tabId: request.TabId);
            RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "restricted_tab");
            return restricted;
        }

        // 3. 非本机状态变更必须显式确认（服务端独立执行，不依赖 UI 弹窗）。
        if (!isLocal && StateChangingPrimitives.Contains(primitive) && !request.Confirmed)
        {
            var details = BuildConfirmationDetails(request, primitive, mode, realUrl, parameters);
            var confirmNeeded = new DiagnosticActionResult
            {
                Ok = false,
                Primitive = primitive,
                Mode = mode,
                TabId = request.TabId,
                Result = details,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Error = new SensingErrorInfo
                {
                    Code = "confirmation_required",
                    Message = $"在非本机页面执行 {primitive} 需要用户确认；未确认时不会向浏览器发送任何变更命令。",
                    Retryable = false,
                    Details = details,
                },
            };
            RecordAudit(request, primitive, mode, request.TabId, originPath, false, false, stopwatch.ElapsedMilliseconds, false, "confirmation_required");
            return confirmNeeded;
        }

        if (primitive == BrowserPrimitiveNames.Evaluate && !request.AllowDeveloperScript)
        {
            var noFlag = FailAction(request, primitive, mode, "developer_script_not_allowed", "开发者脚本未获允许：必须勾选「允许开发者 JS」并在诊断页确认。", tabId: request.TabId);
            RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "developer_script_not_allowed");
            return noFlag;
        }

        if (primitive == BrowserPrimitiveNames.Network)
        {
            var cmd = parameters["cmd"]?.GetValue<string>() ?? parameters["action"]?.GetValue<string>() ?? "";
            if (cmd is not ("start" or "stop" or "list" or "detail"))
            {
                var badCmd = FailAction(request, primitive, mode, "invalid_network_cmd", $"network cmd 仅支持 start/stop/list/detail，不支持：{cmd}", tabId: request.TabId);
                RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "invalid_network_cmd");
                return badCmd;
            }
        }

        // 诊断动作与正式发布共享同一把浏览器互斥门（有界等待最多 2s，不抢鼠标、不死锁）。
        bool gateEntered;
        try
        {
            gateEntered = await _browserGate.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        if (!gateEntered)
        {
            var busy = FailAction(request, primitive, mode, "browser_busy", "浏览器正被正式发布或其他任务占用，诊断动作未执行，请稍后再试。", tabId: request.TabId);
            RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "browser_busy");
            return busy;
        }
        try
        {
            // 4. 真实域名保护提交/删除目标硬拦截（即使 Confirmed=true 也拒绝）。
            if (!isLocal && ShouldCheckProtectedTarget(primitive, parameters))
            {
                var (isProtected, guardNote) = await CheckProtectedCommitTargetAsync(request, primitive, realUrl, parameters, cancellationToken).ConfigureAwait(false);
                if (isProtected)
                {
                    var blocked = FailAction(request, primitive, mode, "protected_commit_target",
                        "诊断动作命中平台最终发布/提交或删除保护目标，已硬拦截（确认弹窗也不能解除该保护）。", tabId: request.TabId, details: new JsonObject { ["reason"] = guardNote, ["target"] = JsonValue.Create(ReadTargetString(parameters)) });
                    RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, true, stopwatch.ElapsedMilliseconds, false, "protected_commit_target");
                    return blocked;
                }
                if (guardNote == "__stale_ref")
                {
                    var stale = FailAction(request, primitive, mode, "stale_ref", "目标 @e ref 已失效或不属于当前快照，请重新执行 AX snapshot。", tabId: request.TabId);
                    RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "stale_ref");
                    return stale;
                }
                if (guardNote == "__check_unavailable")
                {
                    var failClosed = FailAction(request, primitive, mode, "protected_check_unavailable",
                        "无法在真实页面上完成保护目标只读预检，为安全起见未执行动作。", tabId: request.TabId);
                    RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, true, stopwatch.ElapsedMilliseconds, false, "protected_check_unavailable");
                    return failClosed;
                }
            }

            if (primitive == BrowserPrimitiveNames.Evaluate)
            {
                var script = parameters["expression"]?.GetValue<string>() ?? parameters["script"]?.GetValue<string>() ?? "";
                if (!_confirmationTokens.Consume(request.ConfirmationToken, request.TabId, script))
                {
                    var badToken = FailAction(request, primitive, mode, "invalid_confirmation_token", "开发者脚本确认令牌无效、已消费、已过期或与目标 tab/脚本不匹配。", tabId: request.TabId);
                    RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, stopwatch.ElapsedMilliseconds, false, "invalid_confirmation_token");
                    return badToken;
                }
                parameters["diagnostic_confirmation_token"] = request.ConfirmationToken;
            }

            // 5. 执行动作（standard 走 BrowserExecutor 可信输入，diagnostic_cdp 走扩展白名单原语）。
            var outcome = await ExecuteThroughChannelAsync(request, primitive, mode, request.TabId, parameters, cancellationToken).ConfigureAwait(false);
            InvalidateCache();

            if (outcome.Ok && primitive == BrowserPrimitiveNames.Screenshot && outcome.Result is { } shotResult && _evidenceStore is not null)
            {
                try
                {
                    var base64 = shotResult["data_base64"]?.GetValue<string>() ?? "";
                    if (base64.Length > 0)
                    {
                        var mime = shotResult["mime_type"]?.GetValue<string>() ?? "image/jpeg";
                        var width = shotResult["width"]?.GetValue<int>() ?? 0;
                        var height = shotResult["height"]?.GetValue<int>() ?? 0;
                        var evidence = await _evidenceStore.SaveScreenshotAsync(base64, mime, width, height, request.TabId ?? 0, realUrl, cancellationToken).ConfigureAwait(false);
                        var cleaned = (JsonObject)shotResult.DeepClone();
                        cleaned.Remove("data_base64");
                        cleaned["screenshot_path"] = evidence.FilePath;
                        cleaned["screenshot_file_name"] = evidence.FileName;
                        cleaned["byte_count"] = evidence.ByteCount;
                        outcome = outcome with { Result = cleaned };
                    }
                }
                catch (Exception error)
                {
                    outcome = outcome with { Ok = false, Error = new SensingErrorInfo { Code = "screenshot_evidence_save_failed", Message = Truncate(error.Message, 200) ?? "截图证据保存失败" } };
                }
            }

            if (StateChangingPrimitives.Contains(primitive) || mode == BrowserPrimitiveModes.DiagnosticCdp)
            {
                var post = await BuildPostActionSummaryAsync(request.TabId, cancellationToken).ConfigureAwait(false);
                outcome = outcome with { PostActionSummary = post };
            }

            outcome = outcome with { DurationMs = stopwatch.ElapsedMilliseconds };
            if (primitive == BrowserPrimitiveNames.Network && request.TabId is { } netTab)
            {
                var cmd = parameters["cmd"]?.GetValue<string>() ?? "";
                if (outcome.Ok && cmd == "start") _activeNetworkCaptures[netTab] = true;
                if (outcome.Ok && cmd == "stop") _activeNetworkCaptures.TryRemove(netTab, out _);
            }
            if (primitive == BrowserPrimitiveNames.Evaluate)
            {
                var scriptText = parameters["expression"]?.GetValue<string>() ?? "";
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scriptText)));
                outcome = outcome with
                {
                    ScriptExecutedOnLiveOrigin = !isLocal && outcome.Ok,
                    Result = MergeScriptFlag(outcome.Result, !isLocal),
                };
                RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, outcome.DurationMs, outcome.Ok, outcome.Error?.Code,
                    operation: "evaluate", scriptHash: hash, scriptLength: scriptText.Length);
            }
            else
            {
                var op = primitive == BrowserPrimitiveNames.Network ? "network:" + (parameters["cmd"]?.GetValue<string>() ?? "") : null;
                RecordAudit(request, primitive, mode, request.TabId, originPath, request.Confirmed, false, outcome.DurationMs, outcome.Ok, outcome.Error?.Code, operation: op);
            }
            return outcome;
        }
        finally
        {
            _browserGate.Release();
        }
    }

    private async Task<DiagnosticActionResult> ExecuteThroughChannelAsync(
        DiagnosticActionRequest request,
        string primitive,
        string mode,
        ulong? tabId,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        var timeoutMs = 30000u;
        if (parameters["timeout_ms"] is JsonNode tn && uint.TryParse(tn.ToJsonString(), out var parsedTimeout))
            timeoutMs = Math.Clamp(parsedTimeout, 100u, 60000u);

        try
        {
            var result = await Coordinator.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = primitive,
                Mode = mode,
                TabId = tabId,
                TimeoutMs = timeoutMs,
                Params = parameters.DeepClone() as JsonObject ?? [],
            }, cancellationToken).ConfigureAwait(false);

            var resultObj = result.Result switch
            {
                null => new JsonObject(),
                JsonObject obj => obj.DeepClone() as JsonObject,
                _ => new JsonObject { ["value"] = result.Result.DeepClone() },
            };
            return new DiagnosticActionResult
            {
                Ok = result.Ok,
                Primitive = primitive,
                Mode = mode,
                TabId = result.TabId ?? tabId,
                Result = resultObj,
                Error = result.Error is { } e ? new SensingErrorInfo { Code = e.Code, Message = e.Message, Retryable = e.Retryable, Details = e.Details?.DeepClone() as JsonObject } : null,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is ExecutorException or BrowserPrimitiveException or TimeoutException)
        {
            var code = error switch
            {
                BrowserPrimitiveException bpe => bpe.Code,
                TimeoutException => "observation_timeout",
                _ => "primitive_error",
            };
            return FailAction(request, primitive, mode, code, Truncate(error.Message, 240) ?? error.Message, tabId: tabId);
        }
    }

    private async Task<(bool Protected, string Note)> CheckProtectedCommitTargetAsync(
        DiagnosticActionRequest request,
        string primitive,
        string realUrl,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        var match = PlatformRecognizer.Recognize(realUrl, null, _registry.SensingProfiles);
        var profile = match.Profile;
        if (profile is null) return (false, "no_profile");
        var protectedKeys = new HashSet<string>(profile.ProtectedCommitSelectorKeys, StringComparer.Ordinal);
        if (protectedKeys.Count == 0 && profile.ProtectedCommitSelectors.Count == 0) return (false, "none_declared");

        var targetStr = ReadTargetString(parameters);
        var targetKey = parameters["target_key"]?.GetValue<string>();

        // 先做确定性 selector 文本比对（快路径，不依赖页面 DOM 细节）。
        var protectedCss = new List<string>();
        var allSelectors = _registry.GetSelectors(profile.PlatformId);
        foreach (var key in profile.ProtectedCommitSelectorKeys)
        {
            var selector = allSelectors.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal))?.Selector;
            if (!string.IsNullOrWhiteSpace(selector)) protectedCss.Add(selector);
        }
        protectedCss.AddRange(profile.ProtectedCommitSelectors.Where(s => !string.IsNullOrWhiteSpace(s)));

        if (!string.IsNullOrWhiteSpace(targetKey) && protectedKeys.Contains(targetKey)) return (true, "target_key");
        if (!string.IsNullOrWhiteSpace(targetStr))
        {
            var trimmed = targetStr.Trim();
            if (protectedKeys.Contains(trimmed, StringComparer.Ordinal)) return (true, "target_is_protected_key");
            foreach (var css in protectedCss)
            {
                if (string.Equals(trimmed, css.Trim(), StringComparison.OrdinalIgnoreCase)) return (true, "selector_exact_match");
                if (trimmed.Contains(css, StringComparison.OrdinalIgnoreCase)) return (true, "selector_list_contains_protected");
                var segments = css.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                if (segments.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) return (true, "selector_segment_match");
            }
        }

        // @e ref 目标与 CDP 模式下 CSS 目标优先使用扩展原子 target_check（直接对解析节点 element.matches，穿透 shadow DOM 且不受 exclude 影响）。
        var isRefTarget = targetStr is not null && targetStr.StartsWith("@e", StringComparison.Ordinal);
        if (isRefTarget || (primitive is BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill && !string.IsNullOrWhiteSpace(targetStr) && request.Mode == BrowserPrimitiveModes.DiagnosticCdp))
        {
            var checkResult = await TryTargetCheckAsync(request, targetStr!, protectedCss, cancellationToken).ConfigureAwait(false);
            if (checkResult.Outcome == "checked")
                return checkResult.Matches ? (true, "target_check_element_matches") : (false, "");
            if (checkResult.Outcome == "stale_ref")
                return (false, "__stale_ref");
            if (isRefTarget)
                return (false, "__check_unavailable"); // @e ref 无法完成保护核验时 fail closed，绝不放行
            // CSS 目标在 target_check 未实现时回退下方只读 Observation 几何比对
        }

        // 再做只读目标/焦点解析（Exclude=null 保证 disabled 的提交按钮同样命中保护查询）。
        var probeSelectors = new List<SelectorQuery>();
        var targetProbeKey = "__diag_protection_target";
        if (primitive is BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill &&
            !string.IsNullOrWhiteSpace(targetStr) && !targetStr.StartsWith("@e", StringComparison.Ordinal))
        {
            probeSelectors.Add(new SelectorQuery { Key = targetProbeKey, Selector = targetStr, Exclude = null });
        }

        var protQueryKeys = new List<string>();
        for (var i = 0; i < protectedCss.Count; i++)
        {
            var qk = $"__diag_prot_{i}";
            protQueryKeys.Add(qk);
            probeSelectors.Add(new SelectorQuery { Key = qk, Selector = protectedCss[i], Exclude = null });
        }
        if (probeSelectors.Count == 0) return (false, "no_probe");

        var query = new ObservationQuery { TabId = request.TabId, Selectors = probeSelectors, StorageKeys = [], MaxAttempts = 2 };
        Observation? observation = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            observation = await _transport.ObserveAsync(query, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (request.Mode == BrowserPrimitiveModes.DiagnosticCdp)
            {
                try
                {
                    var viaCdp = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
                    {
                        Primitive = BrowserPrimitiveNames.Snapshot,
                        Mode = BrowserPrimitiveModes.DiagnosticCdp,
                        TabId = request.TabId,
                        TimeoutMs = 8000,
                        Params = new JsonObject { ["snapshot_kind"] = "selectors", ["query"] = JsonSerializer.SerializeToNode(query, MokoJson.Options) },
                    }, cancellationToken).ConfigureAwait(false);
                    if (viaCdp.Ok && viaCdp.Result?["observation"] is { } obsNode)
                        observation = obsNode.Deserialize<Observation>(MokoJson.Options);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return (false, "__check_unavailable");
                }
            }
            if (observation is null) return (false, "__check_unavailable");
        }

        var protectedSet = new HashSet<string>(protectedKeys, StringComparer.Ordinal);
        foreach (var qk in protQueryKeys) protectedSet.Add(qk);
        var testIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var css in profile.ProtectedCommitSelectors)
        {
            foreach (Match m in Regex.Matches(css, "data-testid=\"([^\"]+)\""))
                testIds.Add(m.Groups[1].Value);
        }

        if (primitive == BrowserPrimitiveNames.KeyPress)
        {
            var focusedProtected = observation.Elements.Any(e =>
                e.Focused &&
                (protectedSet.Contains(e.Key) || (e.Attributes.TryGetValue("data-testid", out var tid) && testIds.Contains(tid))));
            return focusedProtected ? (true, "focused_protected_button") : (false, "");
        }

        var targets = observation.Elements.Where(e =>
            string.Equals(e.Key, targetProbeKey, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(targetStr) && string.Equals(e.Key, targetStr, StringComparison.Ordinal))).ToArray();
        if (targets.Length == 0) return (false, "target_not_in_observation");

        foreach (var t in targets)
        {
            foreach (var p in observation.Elements)
            {
                var isProtectedNode = protectedSet.Contains(p.Key) ||
                    (protectedSet.Count > 0 && !p.Key.StartsWith(targetProbeKey, StringComparison.Ordinal) && !string.Equals(p.Key, targetStr, StringComparison.Ordinal) && p.Key.StartsWith("__diag_prot", StringComparison.Ordinal)) ||
                    (p.Attributes.TryGetValue("data-testid", out var ptid) && testIds.Contains(ptid));
                if (!isProtectedNode) continue;
                if (SameRect(t.Bounds, p.Bounds) || (t.Bounds.Width <= 0 && protectedSet.Contains(p.Key) && p.Key == t.Key))
                    return (true, "target_node_matches_protected");
            }
        }
        return (false, "");
    }

    private async Task<(string Outcome, bool Matches)> TryTargetCheckAsync(
        DiagnosticActionRequest request,
        string target,
        IReadOnlyList<string> protectedCss,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = BrowserPrimitiveNames.Snapshot,
                Mode = request.Mode == BrowserPrimitiveModes.DiagnosticCdp ? BrowserPrimitiveModes.DiagnosticCdp : BrowserPrimitiveModes.Standard,
                TabId = request.TabId,
                TimeoutMs = 8000,
                Params = new JsonObject
                {
                    ["target_check"] = new JsonObject
                    {
                        ["target"] = target,
                        ["protected_selectors"] = new JsonArray(protectedCss.Select(c => (JsonNode)c).ToArray()),
                    },
                },
            }, cancellationToken).ConfigureAwait(false);

            if (result.Ok && result.Result?["matches"] is { } m)
            {
                try { return ("checked", m.GetValue<bool>()); } catch { }
            }
            if (!result.Ok && result.Error?.Code == "stale_ref") return ("stale_ref", false);
            return ("unsupported", false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ("unsupported", false);
        }
    }

    private static bool SameRect(Rect a, Rect b) =>
        a.Width > 0 && a.Height > 0 &&
        Math.Abs(a.X - b.X) < 2 && Math.Abs(a.Y - b.Y) < 2 &&
        Math.Abs(a.Width - b.Width) < 2 && Math.Abs(a.Height - b.Height) < 2;

    private static bool ShouldCheckProtectedTarget(string primitive, JsonObject parameters)
    {
        if (primitive is BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill) return true;
        if (primitive == BrowserPrimitiveNames.KeyPress)
        {
            var key = parameters["key"]?.GetValue<string>() ?? "";
            return key.Equals("Enter", StringComparison.OrdinalIgnoreCase) ||
                   key.Equals("Return", StringComparison.OrdinalIgnoreCase) ||
                   key.Equals("Space", StringComparison.OrdinalIgnoreCase) || key == " ";
        }
        return false;
    }

    private static string? ReadTargetString(JsonObject parameters) =>
        parameters["target"]?.GetValue<string>() ?? parameters["selector"]?.GetValue<string>();

    private static JsonObject BuildConfirmationDetails(DiagnosticActionRequest request, string primitive, string mode, string realUrl, JsonObject parameters)
    {
        var summaryParts = new List<string>();
        if (ReadTargetString(parameters) is { Length: > 0 } target) summaryParts.Add("目标: " + Truncate(target, 200));
        if (parameters["text"]?.GetValue<string>() is { Length: > 0 } text) summaryParts.Add($"文本长度: {text.Length} 字符");
        if (parameters["files"] is JsonArray files) summaryParts.Add($"文件数: {files.Count}");
        if (parameters["url"]?.GetValue<string>() is { Length: > 0 } navUrl) summaryParts.Add("目标导航 URL: " + Truncate(navUrl, 200));
        if (parameters["key"]?.GetValue<string>() is { Length: > 0 } key) summaryParts.Add("按键: " + key);

        return new JsonObject
        {
            ["primitive"] = primitive,
            ["mode"] = mode,
            ["tab_id"] = request.TabId,
            ["url"] = realUrl,
            ["origin"] = SafeOrigin(realUrl),
            ["path"] = SafePath(realUrl),
            ["target"] = ReadTargetString(parameters),
            ["params_summary"] = string.Join("；", summaryParts),
            ["params"] = parameters.DeepClone(),
        };
    }

    private async Task<JsonObject?> BuildPostActionSummaryAsync(ulong? tabId, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var obs = await _transport.ObserveAsync(new ObservationQuery
            {
                TabId = tabId,
                MaxAttempts = 1,
                Selectors = [new SelectorQuery { Key = "__post_action_probe", Selector = "body", Exclude = null }],
            }, cts.Token).ConfigureAwait(false);
            return new JsonObject
            {
                ["url_path"] = SafePath(obs.Url),
                ["title_length"] = obs.Title?.Length ?? 0,
                ["element_count"] = obs.Elements.Count,
                ["challenge"] = obs.PageState.TryGetValue("challenge", out var ch) && ch?.GetValue<bool>() == true,
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool IsLocalDiagnosticOrigin(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1");
    }

    private static DiagnosticActionResult FailAction(DiagnosticActionRequest request, string primitive, string mode, string code, string message, ulong? tabId = null, JsonObject? details = null) =>
        new()
        {
            Ok = false,
            Primitive = primitive,
            Mode = mode,
            TabId = tabId ?? request.TabId,
            Error = new SensingErrorInfo { Code = code, Message = message, Retryable = code is "observation_timeout" or "cdp_timeout", Details = details },
            Result = details,
        };

    public IReadOnlyList<ulong> GetActiveNetworkCaptureTabIds() => _activeNetworkCaptures.Keys.ToArray();

    public void NotifyDiagnosticSessionClosed() => _activeNetworkCaptures.Clear();

    private static JsonObject MergeScriptFlag(JsonObject? existing, bool flag)
    {
        var clone = existing?.DeepClone() as JsonObject ?? new JsonObject();
        clone["script_executed_on_live_origin"] = flag;
        return clone;
    }

    private void RecordAudit(DiagnosticActionRequest request, string primitive, string mode, ulong? tabId, string originPath, bool confirmed, bool protectedHit, long durationMs, bool ok, string? errorCode, string? operation = null, string? scriptHash = null, int? scriptLength = null)
    {
        lock (_auditSync)
        {
            _auditLog.Add(new DiagnosticAuditRecord(_timeProvider.GetUtcNow(), primitive, mode, tabId, originPath, confirmed, protectedHit, durationMs, ok, errorCode, operation, scriptHash, scriptLength));
            if (_auditLog.Count > 1000) _auditLog.RemoveAt(0);
        }
    }
}
