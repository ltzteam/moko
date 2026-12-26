using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;

namespace Moko.Application;

public sealed partial class PlatformSensingService : IPlatformSensingService
{
    private static readonly TimeSpan MicroCacheTtl = TimeSpan.FromMilliseconds(1500);
    private static readonly string[] HardBlockCodes = ["login_required", "captcha_or_challenge", "risk_redirect", "restricted_route"];

    private readonly PlatformRegistry _registry;
    private readonly IBrowserPrimitiveTransport _transport;
    private readonly SemaphoreSlim _browserGate;
    private readonly DiagnosticSessionState _cdpSession;
    private readonly TimeProvider _timeProvider;
    private readonly DiagnosticEvidenceStore? _evidenceStore;
    private readonly DiagnosticConfirmationTokenStore _confirmationTokens;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, Observation Observation)> _microCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, bool> _activeNetworkCaptures = new();

    public PlatformSensingService(
        PlatformRegistry registry,
        IBrowserPrimitiveTransport transport,
        SemaphoreSlim browserGate,
        DiagnosticSessionState? cdpSession = null,
        TimeProvider? timeProvider = null,
        DiagnosticEvidenceStore? evidenceStore = null,
        DiagnosticConfirmationTokenStore? confirmationTokens = null)
    {
        _registry = registry;
        _transport = transport;
        _browserGate = browserGate;
        _cdpSession = cdpSession ?? new DiagnosticSessionState();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _evidenceStore = evidenceStore;
        _confirmationTokens = confirmationTokens ?? new DiagnosticConfirmationTokenStore(_timeProvider);
    }

    public bool IsBrowserGateBusy => !_browserGate.Wait(0) ? true : ReleaseAndReportFalse(_browserGate);

    private async Task<T> RunWithBrowserReadGateAsync<T>(Func<Task<T>> action, Func<T> busyResult)
    {
        if (!_browserGate.Wait(0)) return busyResult();
        try { return await action().ConfigureAwait(false); }
        finally { _browserGate.Release(); }
    }

    private static bool ReleaseAndReportFalse(SemaphoreSlim gate)
    {
        gate.Release();
        return false;
    }

    internal TimeSpan? ObserveTimeoutOverride { get; set; }

    public void InvalidateCache() => _microCache.Clear();

    public Task<BrowserContextResult> GetContextAsync(BrowserContextRequest request, CancellationToken cancellationToken = default) =>
        GetContextInternalAsync(request, cancellationToken);

    private async Task<BrowserContextResult> GetContextInternalAsync(BrowserContextRequest request, CancellationToken cancellationToken)
    {
        var core = await SenseCoreAsync(
            request.TabId,
            expectedPlatformId: null,
            featureIds: null,
            includeObservation: true,
            includeVerifySelectors: false,
            observeTimeout: ObserveTimeoutOverride ?? TimeSpan.FromSeconds(6),
            fresh: false,
            includeAxSummary: false,
            cancellationToken).ConfigureAwait(false);

        var features = core.FeatureProbes;
        var summary = new FeaturesSummaryInfo
        {
            DeclaredCount = features.Count(f => f.Declared),
            ReadyCount = features.Count(f => f.Availability == "ready"),
            BlockedCount = features.Count(f => f.Availability == "blocked"),
            UnknownCount = features.Count(f => f.Availability == "unknown"),
            Features = features.Take(12).Select(f => new FeatureSummaryEntry { Id = f.FeatureId, Availability = f.Availability, ReasonCode = f.ReasonCode }).ToArray(),
        };
        var isExtensionFatal = core.AmbientReason is "extension_disconnected" or "extension_outdated";
        return new BrowserContextResult
        {
            Ok = !isExtensionFatal,
            Error = isExtensionFatal ? new SensingErrorInfo { Code = core.AmbientReason!, Message = core.AmbientMessage ?? ReasonText(core.AmbientReason!), Retryable = true } : null,
            Extension = await BuildExtensionInfoAsync(cancellationToken).ConfigureAwait(false),
            DiagnosticCdpEnabled = _cdpSession.IsCdpEnabled,
            Tab = core.TabSummary,
            TabCandidates = core.Candidates,
            Platform = core.PlatformMatch,
            PageState = core.PageState,
            Account = core.Account,
            AccountReadStatus = core.AccountReadStatus,
            FeaturesSummary = summary,
            TransportNotes = core.TransportNotes,
        };
    }

    public Task<PlatformFeaturesResult> ListPlatformFeaturesAsync(PlatformFeaturesRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<PlatformSensingProfile> profiles;
        if (!string.IsNullOrWhiteSpace(request.PlatformId))
        {
            var profile = _registry.TryGetSensingProfile(request.PlatformId.Trim());
            if (profile is null)
            {
                return Task.FromResult(new PlatformFeaturesResult
                {
                    Ok = false,
                    Error = new SensingErrorInfo { Code = "unknown_platform", Message = $"未注册的平台感知描述：{request.PlatformId}", Retryable = false },
                });
            }
            profiles = [profile];
        }
        else
        {
            profiles = _registry.SensingProfiles;
        }

        var items = profiles.Select(profile =>
        {
            var capability = _registry.Get(profile.PlatformId).Capability;
            return new PlatformFeatureCatalog
            {
                PlatformId = profile.PlatformId,
                DisplayName = profile.DisplayName,
                IsAuthoring = profile.IsAuthoring,
                IsFixture = profile.IsFixturePlatform,
                EntryUrl = profile.EntryUrl,
                Capabilities = new PlatformCapabilityInfo
                {
                    SupportsTitle = capability.SupportsTitle,
                    TitleRequired = capability.TitleRequired,
                    MaxTitleUtf16Length = capability.MaxTitleUtf16Length,
                    MaxBodyWithTopicsLength = capability.MaxBodyWithTopicsLength,
                    MaxTopicCount = capability.MaxTopicCount,
                    UsesWeightedBodyLength = capability.UsesWeightedBodyLength,
                    MaxWeightedBodyLength = capability.MaxWeightedBodyLength,
                    MinMediaCount = capability.MinMediaCount,
                    MaxMediaCount = capability.MaxMediaCount,
                    MaxMediaBytes = capability.MaxMediaBytes,
                    AllowedImageExtensions = capability.AllowedImageExtensions,
                },
                Features = profile.Features.Select(feature => new FeatureCatalogItem
                {
                    Id = feature.Id,
                    Name = feature.DisplayName,
                    Category = feature.Category,
                    Description = feature.Description,
                    EntryUrl = feature.EntryUrl ?? profile.EntryUrl,
                    ContentConstraints = SummarizeConstraints(capability, feature.Category),
                }).ToArray(),
            };
        }).ToArray();

        return Task.FromResult(new PlatformFeaturesResult { Ok = true, Platforms = items });
    }

    public async Task<PlatformInspectionResult> InspectPlatformAsync(InspectPlatformRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var core = await SenseCoreAsync(
            request.TabId,
            request.ExpectedPlatformId,
            request.FeatureIds,
            includeObservation: request.CheckSelectors || true,
            includeVerifySelectors: false,
            observeTimeout: ObserveTimeoutOverride ?? TimeSpan.FromSeconds(8),
            fresh: request.Fresh,
            includeAxSummary: request.IncludeAxSummary,
            cancellationToken).ConfigureAwait(false);

        var isExtensionFatal = core.AmbientReason is "extension_disconnected" or "extension_outdated";
        return new PlatformInspectionResult
        {
            Ok = !isExtensionFatal,
            Error = isExtensionFatal ? new SensingErrorInfo { Code = core.AmbientReason!, Message = core.AmbientMessage ?? ReasonText(core.AmbientReason!), Retryable = true } : null,
            Tab = core.TabSummary,
            Platform = core.PlatformMatch,
            PageState = core.PageState,
            Account = core.Account,
            AccountReadStatus = core.AccountReadStatus,
            Features = core.FeatureProbes,
            PageObservation = core.PageObservation,
            AxSummary = core.AxSummary,
            CapturedAt = _timeProvider.GetUtcNow(),
            DurationMs = stopwatch.ElapsedMilliseconds,
        };
    }

    public async Task<SelectorHealthReport> VerifySelectorsAsync(VerifySelectorsRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        string? effectivePlatformId = string.IsNullOrWhiteSpace(request.PlatformId) ? null : request.PlatformId.Trim();
        if (effectivePlatformId is not null && _registry.TryGetSensingProfile(effectivePlatformId) is null)
        {
            return new SelectorHealthReport
            {
                Ok = false,
                Platform = effectivePlatformId,
                Status = "unverifiable",
                FixtureStatus = "",
                Error = new SensingErrorInfo { Code = "unknown_platform", Message = $"未注册的平台：{effectivePlatformId}", Retryable = false },
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var core = await SenseCoreAsync(
            request.TabId,
            effectivePlatformId,
            featureIds: null,
            includeObservation: true,
            includeVerifySelectors: true,
            observeTimeout: ObserveTimeoutOverride ?? TimeSpan.FromSeconds(12),
            fresh: request.Fresh,
            includeAxSummary: false,
            cancellationToken,
            verifyPlatformId: effectivePlatformId).ConfigureAwait(false);

        if (core.AmbientReason is not null)
        {
            return new SelectorHealthReport
            {
                Ok = false,
                Platform = effectivePlatformId ?? core.PlatformMatch.PlatformId ?? "",
                Environment = core.Environment,
                Origin = SafeOrigin(core.TabSummary?.Url ?? ""),
                UrlPath = core.UrlPath,
                PageState = core.PageState,
                Status = "unverifiable",
                FixtureStatus = core.Profile?.FixtureStatus ?? "",
                Error = new SensingErrorInfo { Code = core.AmbientReason, Message = core.AmbientMessage ?? ReasonText(core.AmbientReason), Retryable = true },
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var profile = core.VerifyProfile!;
        var observation = core.Observation;
        if (profile is null)
        {
            return new SelectorHealthReport
            {
                Ok = false,
                Platform = core.PlatformMatch.PlatformId ?? "",
                Environment = core.Environment,
                Origin = SafeOrigin(core.TabSummary?.Url ?? ""),
                UrlPath = core.UrlPath,
                Status = "unverifiable",
                Error = new SensingErrorInfo { Code = "platform_required", Message = "无法唯一确定目标平台，请显式指定 platform。", Retryable = false },
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var selectors = SelectorHealthEvaluator.Evaluate(profile, core.AllSelectors, core.PageState, observation, core.AmbientReason);
        return new SelectorHealthReport
        {
            Ok = selectors.Status != "unverifiable",
            Platform = profile.PlatformId,
            Environment = core.Environment,
            Origin = SafeOrigin(core.TabSummary?.Url ?? ""),
            UrlPath = core.UrlPath,
            PageState = core.PageState,
            Status = selectors.Status,
            Selectors = selectors.Items,
            SummaryCounts = selectors.Counts,
            FixtureStatus = profile.FixtureStatus,
            DurationMs = stopwatch.ElapsedMilliseconds,
        };
    }

    public string IssueDiagnosticConfirmationToken(ulong tabId, string script)
    {
        // 仅供诊断 ViewModel 在用户确认弹窗确认后调用；不挂在 IPlatformSensingService 接口，也不注册为模型工具。
        return _confirmationTokens.Issue(tabId, script);
    }

    private async Task<IReadOnlyList<FeatureProbe>> BuildFeatureProbesWithEvidenceAsync(
        ulong? tabId,
        PlatformSensingProfile? profile,
        string url,
        PageStateInfo pageState,
        Observation? observation,
        AccountInfo? account,
        string? ambientReason,
        IReadOnlyList<string>? featureIds,
        CancellationToken cancellationToken)
    {
        var baseProbes = BuildFeatureProbes(profile, url, pageState, observation, account, ambientReason, featureIds);
        if (profile is null || tabId is not { } tid || !_cdpSession.IsCdpEnabled || !_activeNetworkCaptures.ContainsKey(tid))
            return baseProbes;

        // 只在用户已在诊断实验室启动抓包时读取一次 list 计数交叉摘要；绝不读取 body 或触发 start。
        try
        {
            var result = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = BrowserPrimitiveNames.Network,
                Mode = BrowserPrimitiveModes.DiagnosticCdp,
                TabId = tid,
                TimeoutMs = 4000,
                Params = new JsonObject { ["cmd"] = "list" },
            }, cancellationToken).ConfigureAwait(false);
            if (!result.Ok || result.Result?["entries"] is not JsonArray entries)
            {
                _activeNetworkCaptures.TryRemove(tid, out _);
                return baseProbes;
            }
            return baseProbes.Select(p => p.Evidence.NetworkEvidence != "not_captured" ? p : p with
            {
                Evidence = p.Evidence with { NetworkEvidence = $"active_capture_entries:{entries.Count}" },
            }).ToArray();
        }
        catch
        {
            return baseProbes;
        }
    }

    private async Task<ExtensionContextInfo> BuildExtensionInfoAsync(CancellationToken cancellationToken)
    {
        var cached = _transport.CachedExtensionInfo;
        if (cached is null && _transport.IsConnected)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                cached = await _transport.GetExtensionInfoAsync(cts.Token).ConfigureAwait(false);
            }
            catch { /* 缓存失败时仅返回 connected 状态 */ }
        }
        return new ExtensionContextInfo
        {
            Connected = _transport.IsConnected,
            Version = cached?.ExtensionVersion,
            ProtocolVersion = cached?.ProtocolVersion,
            SupportedPrimitives = cached?.SupportedPrimitives,
            CdpAvailable = cached?.CdpAvailable,
        };
    }

    private async Task<SenseCoreResult> SenseCoreAsync(
        ulong? requestedTabId,
        string? expectedPlatformId,
        IReadOnlyList<string>? featureIds,
        bool includeObservation,
        bool includeVerifySelectors,
        TimeSpan observeTimeout,
        bool fresh,
        bool includeAxSummary,
        CancellationToken cancellationToken,
        string? verifyPlatformId = null)
    {
        var stopwatch = Stopwatch.StartNew();
        // TryWait(0) 非阻塞进入共享浏览器门，避免在发布或诊断忙时让对话排队卡死。
        if (!_browserGate.Wait(0, cancellationToken))
        {
            return BuildAmbientOnly(requestedTabId, expectedPlatformId, "browser_busy", "浏览器正被发布或诊断任务占用，请稍后再试。");
        }

        try
        {
            if (!_transport.IsConnected)
            {
                return BuildAmbientOnly(requestedTabId, expectedPlatformId, "extension_disconnected", "浏览器扩展未连接，请到设置页检查并重载 Moko Observer 扩展。");
            }

            var transportNotes = new List<string>();
            IReadOnlyList<BrowserTabInfo> tabs = [];
            BrowserTabInfo? tabMeta = null;
            try
            {
                var listResult = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
                {
                    Primitive = BrowserPrimitiveNames.ListTabs,
                    Mode = BrowserPrimitiveModes.Standard,
                    TimeoutMs = 4000,
                }, cancellationToken).ConfigureAwait(false);
                if (listResult.Ok)
                {
                    tabs = BrowserTabInfo.ParseList(listResult.Result);
                    if (requestedTabId is { } tid)
                    {
                        tabMeta = tabs.FirstOrDefault(t => t.TabId == tid);
                        if (tabMeta is null && tabs.Count > 0)
                        {
                            return BuildAmbientOnly(requestedTabId, expectedPlatformId, "target_tab_closed", $"目标标签页 {tid} 已不存在，请重新选择标签页。", tabs);
                        }
                    }
                    else
                    {
                        tabMeta = ChooseActiveTab(tabs);
                        if (tabMeta is null)
                        {
                            return BuildAmbientOnly(requestedTabId, expectedPlatformId, "no_target_tab", "未找到可用的 Chrome 普通标签页，请打开目标网页。", tabs);
                        }
                        requestedTabId = tabMeta.TabId;
                    }
                }
                else if (listResult.Error?.Code == "extension_outdated")
                {
                    return BuildAmbientOnly(requestedTabId, expectedPlatformId, "extension_outdated", "扩展版本过旧，请重载 Moko Observer 扩展。");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                transportNotes.Add("list_tabs_unavailable");
            }

            var metadataUrl = tabMeta?.Url ?? "";
            if (metadataUrl.Length > 0 && tabMeta is not null)
            {
                if (tabMeta.Restricted || IsRestrictedUrl(metadataUrl))
                {
                    var restrictedMatch = PlatformRecognizer.Recognize(metadataUrl, null, _registry.SensingProfiles);
                    return BuildAmbientOnly(requestedTabId, expectedPlatformId, "restricted_tab", "当前标签页是浏览器内部页或商店页等不可观察页面，请切换到目标平台网页。", tabs, restrictedMatch.Profile ?? (expectedPlatformId is not null ? _registry.TryGetSensingProfile(expectedPlatformId) : null), metadataUrl);
                }
            }

            var initialMatch = PlatformRecognizer.Recognize(metadataUrl, null, _registry.SensingProfiles);
            var targetProfile = ResolveProfileForInspection(initialMatch, expectedPlatformId, verifyPlatformId);

            Observation? observation = null;
            string? ambientReason = null;
            string? ambientMessage = null;
            if (includeObservation)
            {
                var allSelectors = targetProfile is not null
                    ? GetUniqueSelectors(targetProfile.PlatformId)
                    : [];
                var storageKeys = targetProfile?.AccountStorageKeys ?? [];
                var query = new ObservationQuery
                {
                    TabId = requestedTabId,
                    Selectors = allSelectors,
                    StorageKeys = storageKeys,
                    MaxAttempts = 2,
                };
                try
                {
                    if (!fresh)
                    {
                        observation = TryReadCache(query, metadataUrl);
                    }
                    if (observation is null)
                    {
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeoutCts.CancelAfter(observeTimeout);
                        try
                        {
                            observation = await _transport.ObserveAsync(query, timeoutCts.Token).ConfigureAwait(false);
                            StoreCache(query, observation, metadataUrl);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (TimeoutException)
                        {
                            ambientReason = "observation_timeout";
                            ambientMessage = "页面观察超时，可能是页面仍在加载或 content script 未响应。";
                        }
                        catch (OperationCanceledException)
                        {
                            ambientReason = "observation_timeout";
                            ambientMessage = "页面观察超时，可能是页面仍在加载或 content script 未响应。";
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    (ambientReason, ambientMessage) = ClassifyObserveError(error);
                    transportNotes.Add(ambientReason);
                }
            }

            if (observation?.TabId is { } observedTabId) requestedTabId = observedTabId;
            var effectiveUrl = string.IsNullOrWhiteSpace(observation?.Url) ? metadataUrl : observation!.Url;
            var match = PlatformRecognizer.Recognize(effectiveUrl, observation, _registry.SensingProfiles);
            targetProfile = ResolveProfileForInspection(match, expectedPlatformId, verifyPlatformId) ?? targetProfile;
            var environment = PlatformRecognizer.DetermineEnvironment(effectiveUrl, match);
            if (ambientReason is not null && targetProfile is null && ambientReason != "content_script_unavailable")
                transportNotes.Add(ambientReason);

            var pageState = PageStateEvaluator.Evaluate(targetProfile, effectiveUrl, observation, ambientReason);
            var (account, accountStatus) = ReadAccountSafely(targetProfile, observation);
            var probes = await BuildFeatureProbesWithEvidenceAsync(requestedTabId, targetProfile, effectiveUrl, pageState, observation, account, ambientReason, featureIds, cancellationToken).ConfigureAwait(false);
            var tabSummary = BuildTabSummary(requestedTabId, effectiveUrl, tabMeta, environment, observation);
            var pageObservation = BuildPageObservation(targetProfile, observation, probes);
            string? axSummary = null;
            if (includeAxSummary && _cdpSession.IsCdpEnabled && requestedTabId is { } axTabId)
            {
                axSummary = await TryReadAxSummaryAsync(axTabId, cancellationToken).ConfigureAwait(false);
            }

            return new SenseCoreResult
            {
                TabSummary = tabSummary,
                Candidates = requestedTabId is { } tid2 ? BuildCandidates(tabs) : null,
                AmbientReason = ambientReason,
                AmbientMessage = ambientMessage,
                TransportNotes = transportNotes,
                PlatformMatch = ToMatchInfo(match, targetProfile, expectedPlatformId),
                PageState = pageState,
                Environment = environment,
                UrlPath = SafePath(effectiveUrl),
                Profile = match.Profile,
                VerifyProfile = verifyPlatformId is { } vp ? _registry.TryGetSensingProfile(vp) : targetProfile,
                AllSelectors = targetProfile is not null ? GetUniqueSelectors(targetProfile.PlatformId) : [],
                Observation = observation,
                Account = account,
                AccountReadStatus = accountStatus,
                FeatureProbes = probes,
                PageObservation = pageObservation,
                AxSummary = axSummary,
            };
        }
        finally
        {
            _browserGate.Release();
        }
    }

    private static BrowserTabInfo? ChooseActiveTab(IReadOnlyList<BrowserTabInfo> tabs)
    {
        if (tabs.Count == 0) return null;
        var nonRestricted = tabs.Where(t => !t.Restricted).ToArray();
        if (nonRestricted.Length == 0) return tabs[0];
        return nonRestricted.FirstOrDefault(t => t.Active) ?? nonRestricted[0];
    }

    private PlatformSensingProfile? ResolveProfileForInspection(PlatformMatchOutcome match, string? expectedPlatformId, string? verifyPlatformId)
    {
        if (verifyPlatformId is { } vpid) return _registry.TryGetSensingProfile(vpid);
        if (match.Profile is not null) return match.Profile;
        if (!string.IsNullOrWhiteSpace(expectedPlatformId)) return _registry.TryGetSensingProfile(expectedPlatformId);
        return null;
    }

    private IReadOnlyList<SelectorQuery> GetUniqueSelectors(string platformId) =>
        _registry.GetSelectors(platformId).GroupBy(s => s.Key, StringComparer.Ordinal).Select(g => g.First()).ToArray();

    private static string QueryFingerprint(ObservationQuery query, string? url) =>
        query.TabId + "|" + (url ?? "") + "|" + query.StorageKeys.Count + "|" + string.Join(",", query.Selectors.Select(s => s.Key + ":" + s.Selector + ":" + s.Exclude));

    private Observation? TryReadCache(ObservationQuery query, string? url)
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var (key, value) in _microCache)
        {
            if (now - value.At > MicroCacheTtl) _microCache.TryRemove(key, out _);
        }
        return _microCache.TryGetValue(QueryFingerprint(query, url), out var entry) && now - entry.At <= MicroCacheTtl
            ? entry.Observation.DeepCopy()
            : null;
    }

    private void StoreCache(ObservationQuery query, Observation observation, string? url)
    {
        _microCache[QueryFingerprint(query, url)] = (_timeProvider.GetUtcNow(), observation.DeepCopy());
        _microCache[QueryFingerprint(query, observation.Url)] = (_timeProvider.GetUtcNow(), observation.DeepCopy());
    }

    private static (string Reason, string Message) ClassifyObserveError(Exception error)
    {
        var message = error.Message;
        if (message.Contains("未连接", StringComparison.Ordinal) || message.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
            return ("extension_disconnected", "浏览器扩展未连接，请检查扩展连接状态。");
        if (message.Contains("Receiving end", StringComparison.OrdinalIgnoreCase) || message.Contains("Could not establish connection", StringComparison.OrdinalIgnoreCase) || message.Contains("content script", StringComparison.OrdinalIgnoreCase))
            return ("content_script_unavailable", "当前页面未注入 content script（如非授权域名或未刷新页面），可在诊断页开启 CDP 模式探查或换到已匹配页面。");
        if (message.Contains("No tab with id", StringComparison.OrdinalIgnoreCase) || message.Contains("No target Chrome tab", StringComparison.OrdinalIgnoreCase) || message.Contains("已关闭", StringComparison.Ordinal))
            return ("target_tab_closed", "目标标签页已关闭或不存在，请切换标签页。");
        return ("observation_failed", "页面观察失败：" + Truncate(message, 200));
    }

    private static BrowserTabSummary BuildTabSummary(ulong? tabId, string url, BrowserTabInfo? meta, string environment, Observation? observation)
    {
        var clean = CleanUrl(url);
        return new BrowserTabSummary
        {
            TabId = tabId ?? meta?.TabId ?? observation?.TabId ?? 0,
            Url = clean,
            Origin = SafeOrigin(url),
            Title = Truncate(observation?.Title ?? meta?.Title ?? "", 120) ?? "",
            Environment = environment,
            Restricted = IsRestrictedUrl(url),
            Status = meta?.Status ?? (observation is not null ? "complete" : ""),
        };
    }

    private static List<BrowserTabCandidate> BuildCandidates(IReadOnlyList<BrowserTabInfo> tabs) =>
        tabs.Take(20).Select(t => new BrowserTabCandidate { TabId = t.TabId, Title = Truncate(t.Title, 80) ?? "", Origin = t.Origin, IsActive = t.Active }).ToList();

    private static PlatformMatchInfo ToMatchInfo(PlatformMatchOutcome match, PlatformSensingProfile? inspectProfile, string? expectedPlatformId)
    {
        var expected = string.IsNullOrWhiteSpace(expectedPlatformId) ? null : expectedPlatformId;
        var mismatch = expected is not null && match.PlatformId is not null && !string.Equals(match.PlatformId, expected, StringComparison.Ordinal);
        return new PlatformMatchInfo
        {
            PlatformId = match.PlatformId,
            DisplayName = match.Profile?.DisplayName ?? inspectProfile?.DisplayName,
            MatchConfidence = match.Confidence,
            MatchReasons = match.Reasons,
            CandidatePlatformIds = match.Candidates.Count > 0 ? match.Candidates : null,
            PlatformMismatch = mismatch,
            ExpectedPlatformId = expected,
        };
    }

    private (AccountInfo? Account, string Status) ReadAccountSafely(PlatformSensingProfile? profile, Observation? observation)
    {
        if (profile is null || observation is null) return (null, "not_checked");
        if (_registry.Adapters.TryGetValue(profile.PlatformId, out var adapter) && adapter is IPlatformTargetReader reader)
        {
            try
            {
                var account = reader.ReadAccount(observation);
                return account is not null
                    ? (new AccountInfo { AccountId = account.AccountId, DisplayName = account.DisplayName }, "ok")
                    : (null, "not_found_on_page");
            }
            catch (Exception)
            {
                return (null, "read_error");
            }
        }
        return (null, "unsupported_by_platform");
    }

    private IReadOnlyList<FeatureProbe> BuildFeatureProbes(
        PlatformSensingProfile? profile,
        string url,
        PageStateInfo pageState,
        Observation? observation,
        AccountInfo? account,
        string? ambientReason,
        IReadOnlyList<string>? featureIds)
    {
        if (profile is null) return [];

        var map = new Dictionary<string, PlatformFeatureDefinition>(StringComparer.Ordinal);
        foreach (var f in profile.Features) map[f.Id] = f;

        IReadOnlyList<string?> idsToProbe;
        if (featureIds is { Count: > 0 })
            idsToProbe = featureIds.Distinct(StringComparer.Ordinal).Select(id => (string?)id).ToArray();
        else
            idsToProbe = profile.Features.Select(f => (string?)f.Id).ToArray();

        return idsToProbe.Select(id =>
        {
            if (id is not null && map.TryGetValue(id, out var feature))
                return FeatureTruthEvaluator.Evaluate(feature, profile, pageState, observation, account, ambientReason);
            return FeatureTruthEvaluator.Undeclared(id ?? "");
        }).ToArray();
    }

    private static PageObservationInfo? BuildPageObservation(PlatformSensingProfile? profile, Observation? observation, IReadOnlyList<FeatureProbe> probes)
    {
        if (observation is null || profile is null) return null;
        string? body = null;
        foreach (var readKey in profile.Features.SelectMany(f => f.ReadbackSelectorKeys).Distinct())
        {
            var el = observation.Elements.FirstOrDefault(e => e.Key == readKey && e.Safe);
            var text = el?.Value ?? el?.Text;
            if (!string.IsNullOrWhiteSpace(text) && (readKey.EndsWith("body", StringComparison.Ordinal) || body is null))
            {
                body = text;
                if (readKey.EndsWith("body", StringComparison.Ordinal)) break;
            }
        }

        var dialogText = PageStateEvaluator.ReadStringFlag(observation, "dialog_text");
        var alertText = PageStateEvaluator.ReadStringFlag(observation, "error") ?? PageStateEvaluator.ReadStringFlag(observation, "alert_text");
        var profileKeys = new HashSet<string>(profile.Features.SelectMany(f => f.ReadbackSelectorKeys.Concat(f.OptionalControlSelectorKeys).Concat(f.RequiredControlSelectorKeys)), StringComparer.Ordinal);
        return new PageObservationInfo
        {
            Url = SafePath(observation.Url),
            Title = Truncate(observation.Title, 200) ?? "",
            Body = Truncate(body, 2000) ?? "",
            BodyTruncated = body is { Length: > 2000 },
            DialogText = Truncate(dialogText, 400) ?? "",
            AlertText = Truncate(alertText, 300) ?? "",
            Items = observation.Elements
                .Where(e => profileKeys.Contains(e.Key) && !string.IsNullOrWhiteSpace(e.Text))
                .GroupBy(e => e.Key, StringComparer.Ordinal)
                .Select(g => new PageObservationItem { Key = g.Key, Text = Truncate(g.First().Text, 200) })
                .ToArray(),
        };
    }

    private async Task<string?> TryReadAxSummaryAsync(ulong tabId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
            {
                Primitive = BrowserPrimitiveNames.Snapshot,
                Mode = BrowserPrimitiveModes.DiagnosticCdp,
                TabId = tabId,
                TimeoutMs = 8000,
                Params = new JsonObject { ["snapshot_kind"] = "ax", ["max_nodes"] = 200 },
            }, cancellationToken).ConfigureAwait(false);
            if (!result.Ok || result.Result is not JsonObject obj) return null;
            var nodes = obj["nodes"] as JsonArray;
            var interactive = nodes?.OfType<JsonObject>().Count(n => !string.IsNullOrEmpty(n["ref"]?.GetValue<string>())) ?? 0;
            return $"AX nodes={nodes?.Count ?? 0}, interactive_refs={interactive}, truncated={obj["truncated"]?.GetValue<bool>() == true}";
        }
        catch
        {
            return null;
        }
    }

    private SenseCoreResult BuildAmbientOnly(ulong? tabId, string? expectedPlatformId, string reasonCode, string message, IReadOnlyList<BrowserTabInfo>? tabs = null, PlatformSensingProfile? profile = null, string? effectiveUrl = null)
    {
        var match = effectiveUrl is not null && profile is not null ? PlatformRecognizer.Recognize(effectiveUrl, null, _registry.SensingProfiles) : null;
        var environment = effectiveUrl is not null && match is not null ? PlatformRecognizer.DetermineEnvironment(effectiveUrl, match) : "unknown";
        var pageState = new PageStateInfo
        {
            Id = reasonCode == "restricted_tab" ? "restricted" : "unknown",
            Label = reasonCode switch
            {
                "restricted_tab" => "不可观察页面",
                "browser_busy" => "浏览器忙",
                "extension_disconnected" => "扩展未连接",
                _ => "页面状态未确认",
            },
            Flags = [reasonCode],
            Blockers = [new BlockerInfo { Code = reasonCode, Message = message, EvidenceSummary = reasonCode }],
        };
        var probes = profile is not null
            ? profile.Features.Select(f => FeatureTruthEvaluator.Evaluate(f, profile, pageState, null, null, reasonCode)).ToArray()
            : [];
        var (account, accountStatus) = (null as AccountInfo, "not_checked");
        return new SenseCoreResult
        {
            AmbientReason = reasonCode,
            AmbientMessage = message,
            TransportNotes = [reasonCode],
            TabSummary = new BrowserTabSummary
            {
                TabId = tabId ?? 0,
                Url = CleanUrl(effectiveUrl),
                Origin = SafeOrigin(effectiveUrl),
                Environment = environment,
                Restricted = reasonCode == "restricted_tab",
            },
            Environment = environment,
            UrlPath = SafePath(effectiveUrl),
            Candidates = tabs is not null ? BuildCandidates(tabs) : null,
            PlatformMatch = new PlatformMatchInfo
            {
                PlatformId = match?.PlatformId,
                DisplayName = match?.Profile?.DisplayName,
                MatchConfidence = match?.Confidence ?? "none",
                MatchReasons = match?.Reasons ?? [],
                ExpectedPlatformId = string.IsNullOrWhiteSpace(expectedPlatformId) ? null : expectedPlatformId,
            },
            PageState = pageState,
            FeatureProbes = probes,
            Account = account,
            AccountReadStatus = accountStatus,
            Profile = profile,
            VerifyProfile = profile,
        };
    }

    internal static string ReasonText(string code) => code switch
    {
        "extension_disconnected" => "浏览器扩展未连接，请在设置页检查并重载扩展。",
        "restricted_tab" => "当前标签页是浏览器内部页等不可观察页面，请切换到平台网页标签页。",
        "content_script_unavailable" => "当前页面未注入扩展 content script，无法做 DOM 观察。",
        "observation_timeout" => "页面观察超时，页面可能仍在加载。",
        "browser_busy" => "浏览器正被发布或诊断任务占用，请稍后再试。",
        "target_tab_closed" => "目标标签页已关闭。",
        "no_target_tab" => "未找到可用的 Chrome 标签页。",
        _ => code,
    };

    internal static bool IsRestrictedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url.StartsWith("chrome", StringComparison.OrdinalIgnoreCase) || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase);
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is "chrome" or "edge" or "about" or "chrome-extension" or "devtools" or "view-source" or "moz-extension") return true;
        if (scheme is not ("http" or "https")) return true;
        var host = uri.Host.ToLowerInvariant();
        return host is "chrome.google.com" or "chromewebstore.google.com" && uri.AbsolutePath.StartsWith("/webstore", StringComparison.OrdinalIgnoreCase) || host == "chromewebstore.google.com";
    }

    internal static bool IsLocalhostHost(string host) => host is "localhost" or "127.0.0.1" or "[::1]";
    private static bool IsLocalhostUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && IsLocalhostHost(u.Host.ToLowerInvariant());

    internal static string SafeOrigin(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : "";

    internal static string SafePath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Truncate(url.Split('?', '#')[0], 200) ?? "";
        return uri.AbsolutePath;
    }

    internal static string CleanUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Truncate(url.Split('?', '#')[0], 300) ?? "";
        return uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath;
    }

    internal static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];

    private static string SummarizeConstraints(PlatformCapability cap, string category)
    {
        if (category != "compose") return "";
        var parts = new List<string>();
        if (cap.SupportsTitle && cap.MaxTitleUtf16Length is { } mt) parts.Add($"标题最多 {mt} 字");
        if (cap.MaxWeightedBodyLength is { } mw) parts.Add($"正文与话题最多 {mw} 加权字符");
        else if (cap.MaxBodyWithTopicsLength is { } mb) parts.Add($"正文与话题最多 {mb} 字");
        parts.Add($"图片 {cap.MinMediaCount}–{cap.MaxMediaCount} 张");
        return string.Join("；", parts);
    }

    private sealed record SenseCoreResult
    {
        public BrowserTabSummary? TabSummary { get; init; }
        public IReadOnlyList<BrowserTabCandidate>? Candidates { get; init; }
        public string? AmbientReason { get; init; }
        public string? AmbientMessage { get; init; }
        public IReadOnlyList<string> TransportNotes { get; init; } = [];
        public PlatformMatchInfo PlatformMatch { get; init; } = new();
        public PageStateInfo PageState { get; init; } = new();
        public string Environment { get; init; } = "unknown";
        public string UrlPath { get; init; } = "";
        public PlatformSensingProfile? Profile { get; init; }
        public PlatformSensingProfile? VerifyProfile { get; init; }
        public IReadOnlyList<SelectorQuery> AllSelectors { get; init; } = [];
        public Observation? Observation { get; init; }
        public AccountInfo? Account { get; init; }
        public string AccountReadStatus { get; init; } = "not_checked";
        public IReadOnlyList<FeatureProbe> FeatureProbes { get; init; } = [];
        public PageObservationInfo? PageObservation { get; init; }
        public string? AxSummary { get; init; }
    }
}
