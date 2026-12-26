using System.Diagnostics;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed record DiagnosticTabOption(ulong TabId, string Title, string Origin, bool IsActive, string Status)
{
    public string Display => $"{(IsActive ? "● " : "")}{Origin} · {Shorten(Title)} (#{TabId})";
    public override string ToString() => Display;

    private static string Shorten(string text) => text.Length <= 36 ? text : text[..36] + "…";
}

public sealed record SensingPlatformOption(string? PlatformId, string Label)
{
    public override string ToString() => Label;
}

public sealed record FeatureProbeRow(FeatureProbe Probe)
{
    public string FeatureId => Probe.FeatureId;
    public string DisplayName => Probe.DisplayName;
    public string Availability => Probe.Availability;
    public string AvailabilityLabel => Probe.Availability switch
    {
        "ready" => "可用",
        "unavailable" => "当前页不提供",
        "blocked" => "受阻",
        _ => "未确认",
    };
    public string Reason => Probe.Reason;
    public string ControlsSummary => string.Join("；", Probe.Controls
        .Where(c => c.Group == "required")
        .Select(c => $"{c.Key}: 匹配 {c.MatchCount}/可见 {c.VisibleCount}"));
}

public sealed partial class DiagnosticsViewModel
{
    [ObservableProperty] private string _extensionStatusText = "扩展连接状态未刷新";
    [ObservableProperty] private string _extensionDetailsText = "尚未查询扩展版本与原语信息";
    [ObservableProperty] private string _browserGateStatusText = "浏览器门空闲";
    [ObservableProperty] private IReadOnlyList<DiagnosticTabOption> _tabOptions = [];
    [ObservableProperty] private DiagnosticTabOption? _selectedTab;
    [ObservableProperty]
    private IReadOnlyList<SensingPlatformOption> _expectedPlatformOptions =
        [new SensingPlatformOption(null, "自动")];
    [ObservableProperty] private SensingPlatformOption _selectedExpectedPlatform = new(null, "自动");
    [ObservableProperty] private string _platformBadgeText = "平台：尚未检测";
    [ObservableProperty] private string _environmentBadgeText = "环境：未知";
    [ObservableProperty] private string _inspectionSummaryText = "尚未运行平台与功能感知。";
    [ObservableProperty] private string _accountSummaryText = "账号：尚未读取";
    [ObservableProperty] private IReadOnlyList<FeatureProbeRow> _featureRows = [];
    [ObservableProperty] private IReadOnlyList<SelectorHealthItem> _selectorRows = [];
    [ObservableProperty] private IReadOnlyList<SelectorHealthItem> _visibleSelectorRows = [];
    [ObservableProperty] private IReadOnlyList<string> _selectorFilterOptions = ["全部", "失败/异常", "未命中", "不适用"];
    [ObservableProperty] private string _selectedSelectorFilter = "全部";
    [ObservableProperty] private string _selectorSummaryText = "尚未运行选择器体检。";
    [ObservableProperty] private string? _lastScreenshotPath;
    [ObservableProperty] private string _exportStatusText = "";

    private string? _lastExtensionVersion;
    public string EvidenceDirectoryPath => _evidenceStore.RootDirectory;
    public bool HasSensing => _sensing is not null;
    public string? LastExportedSummaryPath { get; private set; }
    public PlatformInspectionResult? LastInspection { get; private set; }
    public SelectorHealthReport? LastSelectorReport { get; private set; }

    partial void OnSelectedSelectorFilterChanged(string value) => ApplySelectorFilter();

    [RelayCommand]
    public async Task RefreshExtensionPanelAsync()
    {
        BrowserGateStatusText = IsGateBusy() ? "浏览器门占用中" : "浏览器门空闲";
        if (_primitives is null)
        {
            ExtensionStatusText = "原语通道未注入";
            return;
        }
        ExtensionStatusText = _primitives.IsConnected ? "扩展已连接" : "扩展未连接（请在设置页检查或重载扩展）";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var info = await _primitives.GetExtensionInfoAsync(cts.Token).ConfigureAwait(false);
            _lastExtensionVersion = info?.ExtensionVersion;
            ExtensionDetailsText = info is null
                ? "扩展版本信息不可用"
                : $"版本 {info.ExtensionVersion} · 协议 v{info.ProtocolVersion} · 原语 {string.Join("、", info.SupportedPrimitives)} · CDP {(info.CdpAvailable ? "可用" : "未开启")}";
        }
        catch (BrowserPrimitiveException error) when (error.Code == "extension_outdated")
        {
            ExtensionDetailsText = "扩展版本过旧：请到 chrome://extensions 重载 Moko Observer 扩展";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ExtensionDetailsText = "扩展信息查询失败：" + TruncatePlain(error.Message, 120);
        }
        await RefreshTabsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task RefreshTabsAsync()
    {
        if (_primitives is null) return;
        ExtensionStatusText = _primitives.IsConnected ? "扩展已连接" : "扩展未连接";
        try
        {
            var result = await _primitives.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = BrowserPrimitiveNames.ListTabs,
                Mode = BrowserPrimitiveModes.Standard,
                TimeoutMs = 4000,
            }, CancellationToken.None).ConfigureAwait(false);
            if (!result.Ok) return;
            var tabs = BrowserTabInfo.ParseList(result.Result);
            var options = tabs.Select(t => new DiagnosticTabOption(t.TabId, t.Title, t.Origin, t.Active, t.Status)).ToArray();
            TabOptions = options;
            var previousId = SelectedTab?.TabId;
            SelectedTab = (previousId is { } pid ? options.FirstOrDefault(o => o.TabId == pid) : null)
                ?? options.FirstOrDefault(o => o.IsActive && !IsRestrictedOption(o))
                ?? options.FirstOrDefault(o => o.IsActive)
                ?? options.FirstOrDefault();
        }
        catch
        {
            // 刷新失败保留旧列表，状态文本提示扩展状态
        }
    }

    [RelayCommand]
    public async Task InspectSensingAsync()
    {
        if (_sensing is null || Busy) return;
        Busy = true;
        _senseCts?.Dispose();
        _senseCts = new CancellationTokenSource();
        try
        {
            var result = await _sensing.InspectPlatformAsync(new InspectPlatformRequest
            {
                TabId = SelectedTab?.TabId,
                ExpectedPlatformId = SelectedExpectedPlatform?.PlatformId,
                Fresh = true,
            }, _senseCts.Token).ConfigureAwait(false);
            ApplyInspection(result);
        }
        catch (OperationCanceledException)
        {
            SetResult("已取消", "平台感知已取消。", false, false);
        }
        catch (Exception error)
        {
            Fail(error);
        }
        finally
        {
            Busy = false;
            _senseCts?.Dispose();
            _senseCts = null;
        }
    }

    [RelayCommand]
    public async Task VerifySelectorsSenseAsync()
    {
        if (_sensing is null || Busy) return;
        Busy = true;
        _senseCts?.Dispose();
        _senseCts = new CancellationTokenSource();
        try
        {
            var platformId = SelectedExpectedPlatform?.PlatformId ?? LastInspection?.Platform.PlatformId;
            if (string.IsNullOrWhiteSpace(platformId))
            {
                var context = await _sensing.InspectPlatformAsync(new InspectPlatformRequest { TabId = SelectedTab?.TabId, Fresh = true }, _senseCts.Token).ConfigureAwait(false);
                ApplyInspection(context);
                platformId = context.Platform.PlatformId;
            }
            if (string.IsNullOrWhiteSpace(platformId))
            {
                SetResult("无法体检", "当前标签页未唯一识别平台，请在「期望平台」下拉中手动选择平台。", true, true);
                return;
            }
            var report = await _sensing.VerifySelectorsAsync(new VerifySelectorsRequest
            {
                TabId = SelectedTab?.TabId,
                PlatformId = platformId,
                Fresh = true,
            }, _senseCts.Token).ConfigureAwait(false);
            LastSelectorReport = report;
            SelectorRows = report.Selectors;
            SelectorSummaryText = $"状态 {report.Status} · 共 {report.SummaryCounts.Total} 项（通过 {report.SummaryCounts.Ok} / 未命中 {report.SummaryCounts.Missing} / 多匹配 {report.SummaryCounts.Ambiguous} / 不适用 {report.SummaryCounts.NotApplicable}）";
            ApplySelectorFilter();
            SetResult("选择器体检已完成", $"平台 {report.Platform}，总体状态 {report.Status}。判断与模型工具一致。", report.Status is "failed" or "unverifiable", true);
        }
        catch (OperationCanceledException)
        {
            SetResult("已取消", "选择器体检已取消。", false, false);
        }
        catch (Exception error)
        {
            Fail(error);
        }
        finally
        {
            Busy = false;
            _senseCts?.Dispose();
            _senseCts = null;
        }
    }

    [RelayCommand]
    public async Task CaptureScreenshotEvidenceAsync()
    {
        if (_primitives is null) return;
        try
        {
            var tabId = SelectedTab?.TabId ?? await ResolveDefaultTabIdAsync().ConfigureAwait(false);
            var result = await _primitives.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = BrowserPrimitiveNames.Screenshot,
                Mode = BrowserPrimitiveModes.Standard,
                TabId = tabId,
                TimeoutMs = 15000,
                Params = new JsonObject { ["format"] = "jpeg", ["quality"] = 75, ["max_width"] = 1440 },
            }, CancellationToken.None).ConfigureAwait(false);
            if (!result.Ok || result.Result is null)
            {
                var message = result.Error?.Message ?? "截图失败";
                if (result.Error?.Code == "screenshot_permission_unavailable")
                    message += "（可开启下方会话级 CDP 诊断模式后重试截图）";
                SetResult("截图未保存", message, true, true);
                return;
            }
            var base64 = result.Result["data_base64"]?.GetValue<string>() ?? result.Result["base64"]?.GetValue<string>() ?? "";
            var mime = result.Result["mime_type"]?.GetValue<string>() ?? "image/jpeg";
            var width = result.Result["width"]?.GetValue<int>() ?? 0;
            var height = result.Result["height"]?.GetValue<int>() ?? 0;
            var evidence = await _evidenceStore.SaveScreenshotAsync(base64, mime, width, height, tabId ?? 0, null).ConfigureAwait(false);
            LastScreenshotPath = evidence.FilePath;
            SetResult("截图证据已保存", $"已保存到本机诊断证据目录（0600）：{evidence.FileName}。截图不会发送给模型。", false, true);
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    [RelayCommand]
    public async Task RevealScreenshotAsync()
    {
        if (string.IsNullOrWhiteSpace(LastScreenshotPath) || !_evidenceStore.IsInsideRoot(LastScreenshotPath)) return;
        if (_revealInFolder is not null)
        {
            _revealInFolder(LastScreenshotPath);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
            psi.ArgumentList.Add("-R");
            psi.ArgumentList.Add(LastScreenshotPath);
            Process.Start(psi);
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task ExportSensingSummaryAsync()
    {
        if (_sensing is null) return;
        try
        {
            if (LastInspection is null)
            {
                var inspection = await _sensing.InspectPlatformAsync(new InspectPlatformRequest { TabId = SelectedTab?.TabId }, CancellationToken.None).ConfigureAwait(false);
                LastInspection = inspection;
                ApplyInspection(inspection);
            }
            var json = BuildRedactedSummary(LastInspection, LastSelectorReport).ToJsonString(MokoJson.Options);
            var fileName = $"sensing-summary-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json";
            var path = await _evidenceStore.WriteProtectedTextAsync(fileName, json).ConfigureAwait(false);
            LastExportedSummaryPath = path;
            ExportStatusText = $"已导出脱敏摘要：{fileName}（分享前请人工检查内容）";
            SetResult("脱敏摘要已导出", "摘要仅包含平台、状态码与计数，不含正文、Cookie、query 或图片绝对路径；分享前请人工检查。", false, true);
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    public JsonObject BuildRedactedSummary(PlatformInspectionResult? inspection, SelectorHealthReport? verification)
    {
        var platformId = verification?.Platform ?? inspection?.Platform.PlatformId ?? "";
        var adapterVersion = platformId.Length > 0 && _platforms is not null && _platforms.TryGet(platformId, out var adapter)
            ? adapter.Descriptor.AdapterVersion
            : "";
        string originPath;
        if (verification is not null)
        {
            var tabOrigin = inspection?.Tab?.Origin ?? "";
            originPath = tabOrigin + verification.UrlPath;
        }
        else
        {
            originPath = (inspection?.Tab?.Origin ?? "") + UrlPathOf(inspection?.Tab?.Url);
        }

        var root = new JsonObject
        {
            ["schema_version"] = 1,
            ["exported_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["adapter_version"] = adapterVersion,
            ["extension_version"] = _lastExtensionVersion,
            ["tab_id"] = (inspection?.Tab?.TabId ?? (verification is not null && SelectedTab is { } tab ? tab.TabId : 0)),
            ["platform"] = platformId,
            ["environment"] = verification?.Environment ?? inspection?.Tab?.Environment ?? "unknown",
            ["origin_path"] = originPath,
            ["page_state"] = new JsonObject
            {
                ["id"] = (verification?.PageState ?? inspection?.PageState)?.Id ?? "unknown",
                ["label"] = (verification?.PageState ?? inspection?.PageState)?.Label ?? "",
                ["flags"] = new JsonArray(((verification?.PageState ?? inspection?.PageState)?.Flags ?? []).Select(f => (JsonNode)f).ToArray()),
                ["is_editor_ready"] = (verification?.PageState ?? inspection?.PageState)?.IsEditorReady ?? false,
            },
            ["blocker_codes"] = new JsonArray(((verification?.PageState ?? inspection?.PageState)?.Blockers ?? []).Select(b => (JsonNode)b.Code).ToArray()),
            ["features"] = new JsonArray((inspection?.Features ?? []).Select(f => (JsonNode)new JsonObject
            {
                ["id"] = f.FeatureId,
                ["availability"] = f.Availability,
                ["reason_code"] = f.ReasonCode,
                ["applicability"] = f.Applicability,
            }).ToArray()),
            ["selectors"] = new JsonArray((verification?.Selectors ?? []).Select(s => (JsonNode)new JsonObject
            {
                ["key"] = s.Key,
                ["status"] = s.Status,
                ["applicability"] = s.Applicability,
                ["severity"] = s.Severity,
                ["match_count"] = s.MatchCount,
                ["visible_count"] = s.VisibleCount,
                ["enabled_count"] = s.EnabledCount,
                ["sample_length"] = s.SampleText?.Length ?? 0,
                ["has_sample"] = !string.IsNullOrWhiteSpace(s.SampleText),
            }).ToArray()),
            ["fixture_status"] = verification?.FixtureStatus ?? "",
            ["transport_mode"] = "standard",
            ["duration_ms"] = verification?.DurationMs ?? inspection?.DurationMs ?? 0,
        };
        if (!string.IsNullOrWhiteSpace(LastScreenshotPath))
            root["screenshot_file_name"] = Path.GetFileName(LastScreenshotPath);
        return root;
    }

    private void ApplyInspection(PlatformInspectionResult result)
    {
        LastInspection = result;
        PlatformBadgeText = result.Platform.PlatformId is { Length: > 0 } id
            ? $"平台：{result.Platform.DisplayName ?? id}（置信度 {result.Platform.MatchConfidence}{(result.Platform.PlatformMismatch ? " · 与期望不一致" : "")}）"
            : $"平台：未识别（置信度 {result.Platform.MatchConfidence}）";
        EnvironmentBadgeText = result.Tab?.Environment switch
        {
            "local_fixture" => "环境：本地 fixture（非线上平台）",
            "local" => "环境：本机 localhost（未识别平台）",
            "production" => "环境：真实平台站点",
            _ => "环境：未知",
        };
        AccountSummaryText = result.Account is { } account
            ? $"账号：{account.DisplayName}（{account.AccountId}）"
            : $"账号：未读取到（{result.AccountReadStatus}）";
        InspectionSummaryText = $"页面阶段：{result.PageState.Label}（{result.PageState.Id}） · 耗时 {result.DurationMs}ms" +
            (result.PageState.Blockers.Count > 0 ? " · 阻塞：" + string.Join("、", result.PageState.Blockers.Select(b => b.Code)) : "") +
            (result.Error is { } err ? $" · 错误 {err.Code}：{err.Message}" : "");
        FeatureRows = result.Features.Select(f => new FeatureProbeRow(f)).ToArray();
    }

    private void ApplySelectorFilter()
    {
        IEnumerable<SelectorHealthItem> filtered = SelectorRows;
        filtered = SelectedSelectorFilter switch
        {
            "失败/异常" => filtered.Where(s => s.Status is "ambiguous" or "hidden_only" || (s.Severity == "required" && s.Applicability == "applicable" && s.Status == "missing")),
            "未命中" => filtered.Where(s => s.Status == "missing"),
            "不适用" => filtered.Where(s => s.Status == "not_applicable" || s.Applicability == "not_applicable"),
            _ => filtered,
        };
        VisibleSelectorRows = filtered.ToArray();
    }

    private bool IsGateBusy() => _browserGate is not null ? _browserGate.CurrentCount == 0 : _sensing is PlatformSensingService concrete && concrete.IsBrowserGateBusy;

    private async Task<ulong?> ResolveDefaultTabIdAsync()
    {
        if (_primitives is null) return null;
        var result = await _primitives.InvokePrimitiveAsync(new BrowserPrimitiveCommand { Primitive = BrowserPrimitiveNames.ListTabs, TimeoutMs = 4000 }, CancellationToken.None).ConfigureAwait(false);
        var tabs = BrowserTabInfo.ParseList(result.Result);
        return (tabs.FirstOrDefault(t => t.Active) ?? tabs.FirstOrDefault())?.TabId;
    }

    private static bool IsRestrictedOption(DiagnosticTabOption o) => string.IsNullOrWhiteSpace(o.Origin);

    private static string UrlPathOf(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";

    private static string TruncatePlain(string? value, int max) => value is null ? "" : value.Length <= max ? value : value[..max];
}

