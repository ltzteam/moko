using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed partial class DiagnosticsViewModel
{
    private static readonly JsonSerializerOptions IndentedLabJson = new(MokoJson.Options) { WriteIndented = true };
    private CancellationTokenSource? _labCts;

    public static IReadOnlyList<string> LabPrimitiveOptions { get; } =
    [
        "list_tabs", "snapshot", "navigate", "click", "fill", "upload",
        "key_press", "scroll", "screenshot", "network", "wait_for", "evaluate",
    ];

    public static IReadOnlyList<string> LabModeOptions { get; } = ["standard", "diagnostic_cdp"];

    [ObservableProperty] private bool _cdpEnabled;
    [ObservableProperty] private string _cdpBannerText = "CDP 诊断未开启（默认关闭，仅本次会话内存有效）";
    [ObservableProperty] private IReadOnlyList<string> _labPrimitiveChoices = LabPrimitiveOptions;
    [ObservableProperty] private string _selectedLabPrimitive = "snapshot";
    [ObservableProperty] private IReadOnlyList<string> _labModeChoices = LabModeOptions;
    [ObservableProperty] private string _labMode = "diagnostic_cdp";
    [ObservableProperty] private string _labTabIdText = "";
    [ObservableProperty] private string _labParamsJson = "";
    [ObservableProperty] private string _labTimeoutText = "10000";
    [ObservableProperty] private string _labResultJson = "尚未执行实验室原语。";
    [ObservableProperty] private string _labErrorCode = "";
    [ObservableProperty] private long _labElapsedMs;
    [ObservableProperty] private string? _labScreenshotPath;
    [ObservableProperty] private bool _allowDeveloperScript;
    [ObservableProperty] private bool _isNetworkCaptureActive;
    [ObservableProperty] private string _networkBadgeText = "网络抓包未开启";

    partial void OnSelectedLabPrimitiveChanged(string value) => LabParamsJson = LabTemplateFor(value);

    public void InitializeLabState()
    {
        CdpEnabled = _cdpSession.IsCdpEnabled;
        CdpBannerText = CdpEnabled ? "CDP 诊断已开启 · 断开全部调试器" : "CDP 诊断未开启（默认关闭，仅本次会话内存有效）";
        if (string.IsNullOrWhiteSpace(LabParamsJson)) LabParamsJson = LabTemplateFor(SelectedLabPrimitive);
    }

    public static string LabTemplateFor(string primitive) => primitive switch
    {
        "list_tabs" => "{}",
        "snapshot" => "{\n  \"snapshot_kind\": \"ax\",\n  \"max_nodes\": 200\n}",
        "navigate" => "{\n  \"url\": \"http://localhost:8765/fixtures/local-editor.html\",\n  \"new_tab\": false,\n  \"wait\": \"load\",\n  \"timeout_ms\": 15000\n}",
        "click" => "{\n  \"target\": \"@e1\"\n}",
        "fill" => "{\n  \"target\": \"[data-moko-key=\\\"body\\\"]\",\n  \"text\": \"本地实验室测试文本\"\n}",
        "upload" => "{\n  \"target\": \"input[type=\\\"file\\\"]\",\n  \"files\": [\"/绝对路径/图片.png\"]\n}",
        "key_press" => "{\n  \"key\": \"Escape\",\n  \"repeat\": 1\n}",
        "scroll" => "{\n  \"delta_y\": 400\n}",
        "screenshot" => "{\n  \"format\": \"jpeg\",\n  \"quality\": 75\n}",
        "network" => "{\n  \"cmd\": \"list\"\n}",
        "wait_for" => "{\n  \"condition\": { \"kind\": \"selector\", \"selector\": \"[data-moko-key=\\\"body\\\"]\", \"state\": \"visible\" },\n  \"timeout_ms\": 8000\n}",
        "evaluate" => "{\n  \"expression\": \"document.title\"\n}",
        _ => "{}",
    };

    [RelayCommand]
    public async Task EnableCdpDiagnosticsAsync()
    {
        if (_cdpSession.IsCdpEnabled)
        {
            CdpEnabled = true;
            CdpBannerText = "CDP 诊断已开启 · 断开全部调试器";
            return;
        }
        var accepted = await _interactions.ConfirmAsync(
            "开启会话级 CDP 诊断模式",
            "开启后，当你对指定标签页执行 CDP 诊断时，Chrome 会显示「正在调试此浏览器」提示条。若手动点击提示条上的「取消」，当前调试任务会立即中止并报 debugger_detached。此开关仅在本次运行内存中有效、重启不恢复；正式创作发布仍走只读扩展与 macOS 可信输入。",
            "开启 CDP 诊断").ConfigureAwait(false);
        if (!accepted)
        {
            CdpEnabled = false;
            CdpBannerText = "已取消开启：CDP 诊断保持关闭";
            return;
        }
        _cdpSession.SetCdpEnabled(true);
        CdpEnabled = true;
        CdpBannerText = "CDP 诊断已开启 · 断开全部调试器";
    }

    [RelayCommand]
    public async Task DisableCdpDiagnosticsAsync()
    {
        NotifyNetworkSessionClosed();
        _cdpSession.SetCdpEnabled(false);
        CdpEnabled = false;
        await DisconnectAllDebuggersAsync().ConfigureAwait(false);
        CdpBannerText = "CDP 诊断已关闭（调试器已全部断开）";
    }

    [RelayCommand]
    public async Task ToggleCdpAsync()
    {
        if (_cdpSession.IsCdpEnabled) await DisableCdpDiagnosticsAsync().ConfigureAwait(false);
        else await EnableCdpDiagnosticsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task DisconnectAllDebuggersAsync()
    {
        NotifyNetworkSessionClosed();
        _cdpSession.SetCdpEnabled(false);
        CdpEnabled = false;
        try
        {
            if (_primitives is IDiagnosticSessionTransport sessionTransport)
                await sessionTransport.CloseDiagnosticSessionAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            SetResult("断开调试器出现异常", error.Message, true, true);
            return;
        }
        CdpBannerText = CdpEnabled ? "CDP 诊断已开启" : "CDP 诊断已关闭（已发送断开全部调试器命令）";
    }

    [RelayCommand]
    public void CancelLab() => _labCts?.Cancel();

    [RelayCommand]
    public async Task RunLabPrimitiveAsync()
    {
        if (_sensing is null || Busy) return;
        if (SelectedLabPrimitive == "evaluate" && !AllowDeveloperScript)
        {
            LabErrorCode = "developer_script_not_allowed";
            LabResultJson = "请先勾选「允许开发者 JS」后再执行 evaluate。";
            SetResult("开发者脚本未允许", "未勾选「允许开发者 JS」，未发送任何脚本命令。", true, true);
            return;
        }
        ulong? tabId = SelectedTab?.TabId;
        if (!string.IsNullOrWhiteSpace(LabTabIdText))
        {
            if (!ulong.TryParse(LabTabIdText.Trim(), out var parsed))
            {
                LabErrorCode = "tab_id_invalid";
                LabResultJson = "tab_id 必须是非负整数";
                return;
            }
            tabId = parsed;
        }

        uint timeoutMs = 10000;
        if (uint.TryParse(LabTimeoutText.Trim(), out var parsedTimeout)) timeoutMs = Math.Clamp(parsedTimeout, 100u, 60000u);

        Busy = true;
        _labCts?.Dispose();
        _labCts = new CancellationTokenSource();
        try
        {
            var baseParams = LabParamsJson;
            // 将 UI 超时写入 params（如果调用方未显式在 JSON 指定）
            string paramsJson = MergeTimeout(baseParams, timeoutMs);

            var request = new DiagnosticActionRequest
            {
                Primitive = SelectedLabPrimitive,
                Mode = LabMode,
                TabId = tabId,
                ParamsJson = paramsJson,
                Confirmed = false,
                AllowDeveloperScript = AllowDeveloperScript,
            };
            var result = await _sensing.RunDiagnosticActionAsync(request, _labCts.Token).ConfigureAwait(false);

            var needsModal = result.Error?.Code == "confirmation_required" ||
                             (result.Primitive == "evaluate" && result.Error?.Code == "invalid_confirmation_token" && AllowDeveloperScript);
            if (needsModal)
            {
                var details = result.Error?.Details ?? result.Result;
                var url = details?["url"]?.GetValue<string>() ?? FindTabUrl(result.TabId);
                var origin = details?["origin"]?.GetValue<string>() ?? TryOrigin(url);
                var path = details?["path"]?.GetValue<string>() ?? TryPath(url);
                var target = details?["target"]?.GetValue<string>() ?? "";
                var summary = details?["params_summary"]?.GetValue<string>() ?? "";
                var isLocal = origin.StartsWith("http://localhost:", StringComparison.Ordinal) || origin.StartsWith("http://127.0.0.1:", StringComparison.Ordinal);
                var displayUrl = isLocal ? url : origin + path;
                var script = result.Primitive == "evaluate" ? ExtractScript(paramsJson) : "";
                var message = string.Join("\n", new[]
                {
                    $"目标标签页：#{result.TabId ?? tabId}",
                    $"当前真实 URL：{displayUrl}",
                    $"原语：{result.Primitive}（{result.Mode}）",
                    target.Length > 0 ? $"目标元素：{target}" : "",
                    summary.Length > 0 ? $"参数摘要：{summary}" : "",
                    result.Primitive == "evaluate" ? $"JavaScript 代码长度：{script.Length} 字符" : "",
                    result.Primitive == "evaluate" ? "JavaScript 代码全文（请逐行审阅）：\n" + script : "",
                    "警告：该动作会改变目标页面状态。平台最终发布/删除保护目标即使确认后也会被服务端硬拦截。",
                }.Where(line => !string.IsNullOrEmpty(line)));

                var confirmed = await _interactions.ConfirmAsync("确认执行实验室诊断动作", message, "确认执行").ConfigureAwait(false);
                if (!confirmed)
                {
                    LabErrorCode = result.Error?.Code ?? "confirmation_required";
                    LabElapsedMs = result.DurationMs;
                    LabResultJson = MokoJson.Serialize(new { ok = false, executed = false, confirmed = false, note = "用户取消确认，未向浏览器发送变更命令" });
                    SetResult("实验室动作已取消", "用户未确认，浏览器未收到任何变更命令。", false, true);
                    return;
                }
                string? token = null;
                if (result.Primitive == "evaluate" && _sensing is PlatformSensingService concrete && tabId is { } targetTabId)
                    token = concrete.IssueDiagnosticConfirmationToken(targetTabId, script);
                result = await _sensing.RunDiagnosticActionAsync(request with
                {
                    Confirmed = true,
                    ConfirmationToken = token,
                    AllowDeveloperScript = AllowDeveloperScript,
                }, _labCts.Token).ConfigureAwait(false);
            }

            LabElapsedMs = result.DurationMs;
            LabErrorCode = result.Error?.Code ?? "";
            LabResultJson = BuildLabResultDisplay(result);
            if (result.Result?["screenshot_path"]?.GetValue<string>() is { Length: > 0 } shotPath)
                LabScreenshotPath = shotPath;
            RefreshNetworkBadge();

            if (result.Error?.Code == "protected_commit_target")
            {
                SetResult("已硬拦截保护目标", result.Error.Message, true, true);
            }
            else if (!result.Ok)
            {
                SetResult("实验室原语未完成", result.Error?.Message ?? "原语返回失败", true, true);
            }
            else
            {
                SetResult("实验室原语执行完成", $"耗时 {result.DurationMs}ms。完整 JSON 见下方结果区。", false, true);
            }
        }
        catch (OperationCanceledException)
        {
            LabErrorCode = "cancelled";
            LabResultJson = "实验室执行已取消";
            SetResult("已取消", "实验室动作已取消。", false, false);
        }
        catch (Exception error)
        {
            LabErrorCode = "exception";
            LabResultJson = error.Message;
            SetResult("实验室执行异常", error.Message, true, true);
        }
        finally
        {
            Busy = false;
            _labCts?.Dispose();
            _labCts = null;
        }
    }

    [RelayCommand]
    public async Task RevealLabScreenshotAsync()
    {
        if (string.IsNullOrWhiteSpace(LabScreenshotPath) || !_evidenceStore.IsInsideRoot(LabScreenshotPath)) return;
        LastScreenshotPath = LabScreenshotPath;
        await RevealScreenshotAsync().ConfigureAwait(false);
    }

    private string FindTabUrl(ulong? tabId)
    {
        if (tabId is { } id)
        {
            var match = TabOptions.FirstOrDefault(t => t.TabId == id);
            if (match is not null) return match.Origin;
        }
        return TabOptions.FirstOrDefault()?.Origin ?? "";
    }

    private static string TryOrigin(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : "";
    private static string TryPath(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath : "";

    private static string ExtractScript(string paramsJson)
    {
        try
        {
            var obj = JsonNode.Parse(paramsJson) as JsonObject;
            return obj?["expression"]?.GetValue<string>() ?? obj?["script"]?.GetValue<string>() ?? "";
        }
        catch { return ""; }
    }

    private void NotifyNetworkSessionClosed()
    {
        (_sensing as PlatformSensingService)?.NotifyDiagnosticSessionClosed();
        IsNetworkCaptureActive = false;
        NetworkBadgeText = "网络抓包已停止";
    }

    private void RefreshNetworkBadge()
    {
        var active = (_sensing as PlatformSensingService)?.GetActiveNetworkCaptureTabIds() ?? [];
        IsNetworkCaptureActive = active.Count > 0;
        NetworkBadgeText = IsNetworkCaptureActive
            ? $"网络抓包进行中（{string.Join(",", active)} 号标签页）· 可点击停止抓包"
            : "网络抓包未开启";
    }

    [RelayCommand]
    public async Task StopNetworkCaptureAsync()
    {
        if (_sensing is null) return;
        var tabs = (_sensing as PlatformSensingService)?.GetActiveNetworkCaptureTabIds() ?? [];
        foreach (var tid in tabs)
        {
            await _sensing.RunDiagnosticActionAsync(new DiagnosticActionRequest
            {
                Primitive = "network",
                Mode = "diagnostic_cdp",
                TabId = tid,
                ParamsJson = "{\"cmd\":\"stop\"}",
            }, CancellationToken.None).ConfigureAwait(false);
        }
        RefreshNetworkBadge();
        SetResult("网络抓包已停止", "已向仍在抓包的标签页发送停止命令并清理缓冲。", false, false);
    }

    public async Task HandleLeftDiagnosticsPageAsync()
    {
        var active = (_sensing as PlatformSensingService)?.GetActiveNetworkCaptureTabIds() ?? [];
        if (active.Count == 0 && !IsNetworkCaptureActive) return;
        await StopNetworkCaptureAsync().ConfigureAwait(false);
        SetResult("已离开诊断页", "检测到有未关闭的网络抓包，已自动停止并清理。", false, false);
    }

    private static string MergeTimeout(string paramsJson, uint timeoutMs)
    {
        try
        {
            var obj = JsonNode.Parse(string.IsNullOrWhiteSpace(paramsJson) ? "{}" : paramsJson) as JsonObject ?? new JsonObject();
            if (obj["timeout_ms"] is null) obj["timeout_ms"] = timeoutMs;
            return obj.ToJsonString(MokoJson.Options);
        }
        catch
        {
            return paramsJson;
        }
    }

    private static string BuildLabResultDisplay(DiagnosticActionResult result)
    {
        var envelope = new JsonObject
        {
            ["ok"] = result.Ok,
            ["primitive"] = result.Primitive,
            ["mode"] = result.Mode,
            ["tab_id"] = result.TabId,
            ["duration_ms"] = result.DurationMs,
        };
        if (result.Result is { } r) envelope["result"] = r.DeepClone();
        if (result.Error is { } e)
        {
            envelope["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message, ["retryable"] = e.Retryable };
        }
        return envelope.ToJsonString(IndentedLabJson);
    }
}
