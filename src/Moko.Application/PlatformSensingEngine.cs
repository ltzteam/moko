using System.Text.RegularExpressions;
using Moko.Publishing;

namespace Moko.Application;

internal sealed record PlatformMatchOutcome
{
    public string? PlatformId { get; init; }
    public PlatformSensingProfile? Profile { get; init; }
    public string Confidence { get; init; } = "none";
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public IReadOnlyList<string> Candidates { get; init; } = [];
    public bool IsLocalFixture { get; init; }
}

internal static class PlatformRecognizer
{
    public static PlatformMatchOutcome Recognize(string? url, Observation? observation, IReadOnlyList<PlatformSensingProfile> profiles)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return new PlatformMatchOutcome { Confidence = "none", Reasons = ["URL 无效或为空"] };

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;

        if (PlatformSensingService.IsLocalhostHost(host))
        {
            var fixtureMatches = new List<(int Score, string TargetId, string SourceLabel)>();
            foreach (var profile in profiles)
            {
                foreach (var route in profile.FixtureRoutes)
                {
                    if (route.Hostnames.Count > 0 && !route.Hostnames.Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase) || (h == "localhost" && host == "127.0.0.1")))
                        continue;
                    var matched = route.ExactPath
                        ? string.Equals(path.TrimEnd('/'), route.PathPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                        : path.StartsWith(route.PathPrefix, StringComparison.OrdinalIgnoreCase);
                    if (!matched) continue;
                    var targetId = route.PlatformIdOverride ?? profile.PlatformId;
                    fixtureMatches.Add((route.PathPrefix.Length, targetId, profile.PlatformId));
                }
            }
            if (fixtureMatches.Count > 0)
            {
                var bestScore = fixtureMatches.Max(m => m.Score);
                var bestIds = fixtureMatches.Where(m => m.Score == bestScore).Select(m => m.TargetId).Distinct(StringComparer.Ordinal).ToArray();
                if (bestIds.Length > 1)
                {
                    return new PlatformMatchOutcome { Confidence = "ambiguous", Candidates = bestIds, IsLocalFixture = true, Reasons = ["多个 fixture 路由同分匹配"] };
                }
                var targetId = bestIds[0];
                var targetProfile = profiles.FirstOrDefault(p => p.PlatformId == targetId);
                return new PlatformMatchOutcome
                {
                    PlatformId = targetId,
                    Profile = targetProfile,
                    Confidence = observation is not null ? "high" : "high",
                    Reasons = ["匹配本地 fixture 路由映射"],
                    IsLocalFixture = true,
                };
            }
            return new PlatformMatchOutcome { Confidence = "none", Reasons = ["未命中已知本地 fixture 路由的 localhost 页面"] };
        }

        var scored = new List<(int Score, PlatformSensingProfile Profile)>();
        foreach (var profile in profiles)
        {
            if (profile.Hostnames.Count == 0) continue;
            var hostScore = BestHostScore(profile.Hostnames, host);
            if (hostScore == 0) continue;
            var pathBonus = 0;
            if (profile.PathPatterns.Count > 0)
            {
                var matchingLengths = profile.PathPatterns.Where(p => PathGlobMatches(p, path)).Select(p => p.Length).ToArray();
                if (matchingLengths.Length == 0) continue;
                pathBonus = 10 + matchingLengths.Max();
            }
            scored.Add((hostScore + pathBonus, profile));
        }

        if (scored.Count == 0) return new PlatformMatchOutcome { Confidence = "none", Reasons = ["Host 未匹配任何平台感知描述"] };
        var max = scored.Max(s => s.Score);
        var topProfiles = scored.Where(s => s.Score == max).Select(s => s.Profile).ToArray();
        var distinctIds = topProfiles.Select(p => p.PlatformId).Distinct(StringComparer.Ordinal).ToArray();
        if (distinctIds.Length > 1)
        {
            return new PlatformMatchOutcome
            {
                Confidence = "ambiguous",
                Candidates = distinctIds,
                Reasons = ["多个平台匹配分数相同，不做猜测"],
            };
        }

        var chosen = topProfiles[0];
        var confidence = observation is not null ? "high" : "medium";
        return new PlatformMatchOutcome
        {
            PlatformId = chosen.PlatformId,
            Profile = chosen,
            Confidence = confidence,
            Reasons = [observation is not null ? "Host 精确/子域规则匹配且已有页面观察佐证" : "Host/Path 规则匹配（仅有标签页元数据）"],
        };
    }

    public static string DetermineEnvironment(string? url, PlatformMatchOutcome match)
    {
        if (match.IsLocalFixture) return "local_fixture";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && PlatformSensingService.IsLocalhostHost(uri.Host.ToLowerInvariant()))
            return "local";
        if (string.IsNullOrWhiteSpace(url)) return "unknown";
        return match.PlatformId is not null ? "production" : "unknown";
    }

    private static int BestHostScore(IReadOnlyList<string> patterns, string host)
    {
        var best = 0;
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var pattern = raw.Trim().ToLowerInvariant();
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = pattern[2..];
                if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)) best = Math.Max(best, 80);
            }
            else if (string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase))
            {
                best = Math.Max(best, 100);
            }
        }
        return best;
    }

    private static bool PathGlobMatches(string pattern, string path)
    {
        if (pattern.Length == 0 || pattern.Length > 256) return false;
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
        try { return Regex.IsMatch(path, regex, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50)); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}

internal static class PageStateEvaluator
{
    public static PageStateInfo Evaluate(PlatformSensingProfile? profile, string url, Observation? observation, string? ambientReason)
    {
        var viewportReady = ComputeEditorReady(profile, observation);
        if (ambientReason is not null)
        {
            return new PageStateInfo
            {
                Id = ambientReason == "restricted_tab" ? "restricted" : "unknown",
                Label = ambientReason switch
                {
                    "restricted_tab" => "不可观察页面",
                    "browser_busy" => "浏览器忙",
                    "extension_disconnected" => "扩展未连接",
                    "content_script_unavailable" => "content script 未注入",
                    _ => "页面状态未确认",
                },
                Flags = [ambientReason],
                IsEditorReady = false,
                Blockers = [new BlockerInfo { Code = ambientReason, Message = PlatformSensingService.ReasonText(ambientReason), EvidenceSummary = ambientReason }],
            };
        }

        if (profile is null)
        {
            return new PageStateInfo { Id = "unknown", Label = "未识别平台", IsEditorReady = false };
        }

        Uri.TryCreate(url, UriKind.Absolute, out var uri);
        var pathAndQuery = uri?.PathAndQuery ?? url;
        var host = uri?.Host ?? "";

        foreach (var block in profile.BlockRules)
        {
            if (!MatchesBlockRule(block, pathAndQuery, observation)) continue;
            var flags = new List<string> { block.Code };
            var id = block.Code;
            var label = block.Code switch
            {
                "login_required" => "登录拦截",
                "captcha_or_challenge" => "安全验证",
                "risk_redirect" => "风控拦截",
                _ => block.Code,
            };
            if (block.Code == "captcha_or_challenge")
            {
                id = "challenge";
                flags.Add("challenge");
            }
            if (viewportReady) flags.Add("editor_visible");
            return new PageStateInfo
            {
                Id = id,
                Label = label,
                Flags = flags.Distinct().ToArray(),
                IsEditorReady = false,
                Blockers = [new BlockerInfo
                {
                    Code = block.Code,
                    Message = block.Message,
                    EvidenceSummary = block.UrlIncludes.Count > 0 ? "url_rule" : block.CheckObservationChallenge ? "visible_page_state" : "guard_selector",
                }],
            };
        }

        PageStateRule? matched = null;
        foreach (var rule in profile.PageStates.OrderByDescending(r => r.Priority))
        {
            if (MatchesStateRule(rule, host, pathAndQuery, observation)) { matched = rule; break; }
        }

        var stateFlags = new List<string>();
        if (viewportReady) stateFlags.Add("editor_visible");
        if (ReadBoolFlag(observation, "published") == true || ReadBoolFlag(observation, "submission_succeeded") == true) stateFlags.Add("published");

        return new PageStateInfo
        {
            Id = matched?.Id ?? "page",
            Label = matched?.Label ?? "平台页面（非编辑器）",
            Flags = stateFlags,
            IsEditorReady = viewportReady,
            Blockers = [],
        };
    }

    private static bool ComputeEditorReady(PlatformSensingProfile? profile, Observation? observation) =>
        profile is not null && observation is not null && profile.EditorReadySelectorKeys.Count > 0 &&
        profile.EditorReadySelectorKeys.All(k => SafeMatches(observation, k).Count > 0);

    private static bool MatchesBlockRule(BlockRule rule, string pathAndQuery, Observation? observation)
    {
        if (rule.UrlIncludes.Count > 0 && rule.UrlIncludes.Any(u => pathAndQuery.Contains(u, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (rule.CheckObservationChallenge && observation is not null)
        {
            if (ReadBoolFlag(observation, "challenge") == true) return true;
            var dialog = ReadStringFlag(observation, "dialog_text");
            if (!string.IsNullOrWhiteSpace(dialog) && Regex.IsMatch(dialog, "验证码|安全验证|captcha|verify your|unusual activity", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50)))
                return true;
        }
        if (rule.SelectorKeys.Count > 0 && observation is not null &&
            rule.SelectorKeys.Any(k => SafeMatches(observation, k).Any(e => e.Visible)))
            return true;
        return false;
    }

    private static bool MatchesStateRule(PageStateRule rule, string host, string pathAndQuery, Observation? observation)
    {
        if (!string.IsNullOrEmpty(rule.UrlIncludes) && !pathAndQuery.Contains(rule.UrlIncludes, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(rule.HostnameOrPath) &&
            !(string.Equals(host, rule.HostnameOrPath, StringComparison.OrdinalIgnoreCase) || pathAndQuery.Contains(rule.HostnameOrPath, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (rule.PageStateFlag is { Length: > 0 } flag)
        {
            if (observation is null || ReadBoolFlag(observation, flag) != true) return false;
        }
        if (rule.RequiredSelectorKeys.Count > 0)
        {
            if (observation is null) return false;
            if (!rule.RequiredSelectorKeys.All(k => SafeMatches(observation, k).Count > 0)) return false;
        }
        if (rule.ForbiddenSelectorKeys.Count > 0)
        {
            if (observation is null || rule.ForbiddenSelectorKeys.Any(k => SafeMatches(observation, k).Count > 0)) return false;
        }
        return true;
    }

    internal static List<ElementSnapshot> SafeMatches(Observation observation, string key) =>
        observation.Elements.Where(e => string.Equals(e.Key, key, StringComparison.Ordinal) && e.Safe).ToList();

    internal static bool? ReadBoolFlag(Observation? observation, string key)
    {
        if (observation?.PageState is null || !observation.PageState.TryGetValue(key, out var node) || node is null) return null;
        try { return node.GetValue<bool>(); }
        catch { return null; }
    }

    internal static string? ReadStringFlag(Observation? observation, string key)
    {
        if (observation?.PageState is null || !observation.PageState.TryGetValue(key, out var node) || node is null) return null;
        try { return node.GetValue<string>(); }
        catch { return node.ToJsonString(); }
    }
}

internal static class FeatureTruthEvaluator
{
    public static FeatureProbe Undeclared(string featureId) => new()
    {
        FeatureId = featureId,
        DisplayName = featureId,
        Category = "custom",
        Description = "",
        Declared = false,
        Applicability = "unknown",
        Availability = "unavailable",
        ReasonCode = "feature_not_declared",
        Reason = "该平台未声明此功能。",
        Presence = "not_checked",
    };

    public static FeatureProbe Evaluate(
        PlatformFeatureDefinition feature,
        PlatformSensingProfile profile,
        PageStateInfo pageState,
        Observation? observation,
        AccountInfo? account,
        string? ambientReason)
    {
        var viewportH = observation?.Viewport?.Height ?? 800;
        var controls = new List<ControlSummary>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (group, keys) in new (string, IReadOnlyList<string>)[]
        {
            ("required", feature.RequiredControlSelectorKeys),
            ("optional", feature.OptionalControlSelectorKeys),
            ("readback", feature.ReadbackSelectorKeys),
        })
        {
            foreach (var key in keys)
            {
                if (!seen.Add(key)) continue;
                controls.Add(BuildControlSummary(key, group, observation, viewportH));
            }
        }

        var submitControls = feature.FinalSubmitSelectorKeys.Select(key =>
        {
            // 提交按钮诊断展示不被 selector exclude 吞掉 disabled 状态（禁用按钮常因 exclude 标 Safe=false，仍需报告 enabled=false）。
            var matches = observation is null
                ? new List<ElementSnapshot>()
                : observation.Elements.Where(e => string.Equals(e.Key, key, StringComparison.Ordinal)).ToList();
            return new SubmitControlSummary
            {
                Key = key,
                MatchCount = matches.Count,
                EnabledCount = matches.Count(m => m.Enabled),
                Enabled = matches.Count == 0 ? null : matches.Any(m => m.Enabled),
            };
        }).ToArray();

        var presentRequired = feature.RequiredControlSelectorKeys.Count(k => observation is not null && PageStateEvaluator.SafeMatches(observation, k).Count > 0);
        var totalRequired = feature.RequiredControlSelectorKeys.Count;
        var computedPresence = observation is null
            ? "not_checked"
            : totalRequired == 0 || presentRequired == totalRequired
                ? "present"
                : presentRequired > 0 ? "partial" : "absent";

        var routeApplicable = feature.ApplicablePageStateIds.Count == 0 || feature.ApplicablePageStateIds.Contains(pageState.Id, StringComparer.Ordinal);

        var readback = new Dictionary<string, string>(StringComparer.Ordinal);
        var truncatedKeys = new List<string>();
        if (observation is not null)
        {
            foreach (var key in feature.ReadbackSelectorKeys)
            {
                var match = PageStateEvaluator.SafeMatches(observation, key).FirstOrDefault();
                if (match is null) continue;
                var raw = match.Value ?? match.Text ?? "";
                var truncated = PlatformSensingService.Truncate(raw, 2000) ?? "";
                readback[key] = truncated;
                if (truncated.Length < raw.Length) truncatedKeys.Add(key);
            }
        }

        string applicability;
        string availability;
        string reasonCode;
        string reason;
        string presence = computedPresence;

        var hardBlock = pageState.Blockers.FirstOrDefault(b => b.Code is "login_required" or "captcha_or_challenge" or "risk_redirect" or "restricted_route");

        if (ambientReason is not null)
        {
            applicability = "unknown";
            availability = "unknown";
            reasonCode = ambientReason;
            reason = PlatformSensingService.ReasonText(ambientReason);
            presence = observation is null ? "not_checked" : computedPresence;
        }
        else if (hardBlock is not null && (feature.ApplicablePageStateIds.Count > 0 || feature.Category is "account" or "compose" or "media" or "topics"))
        {
            applicability = routeApplicable ? "applicable" : "unknown";
            availability = "blocked";
            reasonCode = hardBlock.Code;
            reason = hardBlock.Message;
        }
        else if (!routeApplicable)
        {
            applicability = "not_on_current_route";
            availability = "unavailable";
            reasonCode = "route_not_supported";
            reason = "当前页面不在该功能所在页面阶段；功能在平台固定入口页提供。";
        }
        else
        {
            applicability = "applicable";
            if (feature.Category == "account")
            {
                if (account is not null)
                {
                    availability = "ready";
                    reasonCode = "ok";
                    reason = "已在当前页面观察到登录账号。";
                }
                else
                {
                    availability = "unknown";
                    reasonCode = "account_unavailable";
                    reason = "当前页面未读取到可识别的登录账号，可能未登录或页面未展示账号信息。";
                }
            }
            else if (feature.OnDemandTrigger)
            {
                var triggered = presentRequired > 0 || observation is not null && feature.OptionalControlSelectorKeys.Any(k => PageStateEvaluator.SafeMatches(observation, k).Count > 0);
                if (triggered)
                {
                    availability = "ready";
                    reasonCode = "triggered";
                    reason = "按需触发的控件已出现，当前可读取内容。";
                }
                else
                {
                    availability = "unknown";
                    reasonCode = "not_triggered";
                    reason = "控件仅在触发后出现（如输入话题弹出候选），当前未触发属于正常状态而非选择器失效。";
                    presence = "not_triggered";
                }
            }
            else if (totalRequired == 0 || presentRequired == totalRequired)
            {
                availability = "ready";
                reasonCode = "ready";
                reason = "功能所需控件在当前观察中已就绪（提交按钮灰置属正常内容前置条件，不影响功能就绪判断）。";
            }
            else if (presentRequired > 0)
            {
                availability = "unknown";
                reasonCode = "partial_controls_missing";
                reason = "部分必需控件未命中，可能页面仍在加载或选择器漂移。";
            }
            else
            {
                availability = "unknown";
                reasonCode = "selector_missing";
                reason = "必需控件未命中，可能选择器漂移、页面仍在加载或选择器未覆盖当前形态。";
            }
        }

        return new FeatureProbe
        {
            FeatureId = feature.Id,
            DisplayName = feature.DisplayName,
            Category = feature.Category,
            Description = feature.Description,
            Declared = true,
            Applicability = applicability,
            EntryUrl = feature.EntryUrl ?? profile.EntryUrl,
            Availability = availability,
            ReasonCode = reasonCode,
            Reason = reason,
            Presence = presence,
            Controls = controls,
            Readback = readback,
            ReadbackTruncatedKeys = truncatedKeys,
            SubmitControls = submitControls,
            Evidence = new FeatureEvidenceInfo
            {
                ObservationSource = observation is not null ? "content_script" : "tab_metadata",
                CapturedAt = observation is not null && observation.CapturedAt != default ? observation.CapturedAt : DateTimeOffset.UtcNow,
                FixtureStatus = profile.FixtureStatus,
                NetworkEvidence = "not_captured",
            },
        };
    }

    private static ControlSummary BuildControlSummary(string key, string group, Observation? observation, double viewportH)
    {
        var matches = observation is null ? new List<ElementSnapshot>() : PageStateEvaluator.SafeMatches(observation, key);
        var visibleCount = matches.Count(m => m.Visible);
        var enabledCount = matches.Count(m => m.Enabled);
        var requiresScroll = matches.Any(m => HasLayoutBox(m) && (m.Bounds.Y < 0 || m.Bounds.Y >= viewportH || m.Bounds.Y + m.Bounds.Height < 0));
        return new ControlSummary
        {
            Key = key,
            RoleHint = matches.FirstOrDefault()?.Role ?? "",
            Group = group,
            MatchCount = matches.Count,
            VisibleCount = visibleCount,
            EnabledCount = enabledCount,
            UniqueVisible = visibleCount == 1,
            RequiresScroll = requiresScroll,
            Summary = $"匹配 {matches.Count} / 可见 {visibleCount} / 可用 {enabledCount}",
        };
    }

    internal static bool HasLayoutBox(ElementSnapshot element) => element.Bounds.Width > 0 && element.Bounds.Height > 0;
}

internal static class SelectorHealthEvaluator
{
    public static (string Status, IReadOnlyList<SelectorHealthItem> Items, SelectorSummaryCounts Counts) Evaluate(
        PlatformSensingProfile profile,
        IReadOnlyList<SelectorQuery> allSelectors,
        PageStateInfo pageState,
        Observation? observation,
        string? ambientReason)
    {
        var routeStatesByKey = new Dictionary<string, (HashSet<string> States, bool RouteScoped)>(StringComparer.Ordinal);
        var allKeys = allSelectors.Select(x => x.Key)
            .Concat(profile.Features.SelectMany(f => f.RequiredControlSelectorKeys.Concat(f.OptionalControlSelectorKeys).Concat(f.ReadbackSelectorKeys).Concat(f.FinalSubmitSelectorKeys)))
            .Concat(profile.ProtectedCommitSelectorKeys)
            .Distinct(StringComparer.Ordinal);
        foreach (var key in allKeys)
        {
            var refs = profile.Features.Where(f => FeatureReferencesKey(f, key)).ToArray();
            var anyGlobal = refs.Any(f => f.ApplicablePageStateIds.Count == 0);
            var states = new HashSet<string>(refs.SelectMany(f => f.ApplicablePageStateIds), StringComparer.Ordinal);
            routeStatesByKey[key] = (states, !anyGlobal && states.Count > 0);
        }
        var requiredKeys = new HashSet<string>(profile.Features.SelectMany(f => f.RequiredControlSelectorKeys), StringComparer.Ordinal);
        var commitKeys = new HashSet<string>(profile.ProtectedCommitSelectorKeys.Concat(profile.Features.SelectMany(f => f.FinalSubmitSelectorKeys)), StringComparer.Ordinal);

        var orderedKeys = allSelectors.Select(s => s.Key).Distinct(StringComparer.Ordinal).ToList();
        foreach (var extra in routeStatesByKey.Keys.Where(k => !orderedKeys.Contains(k, StringComparer.Ordinal)).OrderBy(k => k, StringComparer.Ordinal))
            orderedKeys.Add(extra);

        var viewportH = observation?.Viewport?.Height ?? 800;
        var items = orderedKeys.Select(key =>
        {
            string applicability;
            if (ambientReason is not null) applicability = "unknown";
            else if (routeStatesByKey.TryGetValue(key, out var routeInfo) && routeInfo.RouteScoped && !routeInfo.States.Contains(pageState.Id)) applicability = "not_applicable";
            else applicability = "applicable";

            var severity = commitKeys.Contains(key) ? "commit_guard" : requiredKeys.Contains(key) ? "required" : "optional";
            var matches = observation is null ? new List<ElementSnapshot>() : PageStateEvaluator.SafeMatches(observation, key);
            var visibleCount = matches.Count(m => m.Visible);
            var enabledCount = matches.Count(m => m.Enabled);
            var sizedCount = matches.Count(FeatureTruthEvaluator.HasLayoutBox);
            var requiresScroll = matches.Any(m => FeatureTruthEvaluator.HasLayoutBox(m) && (m.Bounds.Y < 0 || m.Bounds.Y >= viewportH));

            string status;
            if (applicability == "not_applicable") status = "not_applicable";
            else if (matches.Count == 0) status = "missing";
            else if (visibleCount > 1) status = "ambiguous";
            else if (visibleCount == 1) status = "ok";
            else status = sizedCount > 0 ? "ok" : "hidden_only";

            var sample = matches.FirstOrDefault();
            return new SelectorHealthItem
            {
                Key = key,
                Applicability = applicability,
                Severity = severity,
                Status = status,
                MatchCount = matches.Count,
                VisibleCount = visibleCount,
                EnabledCount = enabledCount,
                UniqueVisible = visibleCount == 1,
                RequiresScroll = requiresScroll,
                SampleRole = PlatformSensingService.Truncate(sample?.Role, 40),
                SampleText = PlatformSensingService.Truncate(sample?.Text, 80),
            };
        }).ToArray();

        var counts = new SelectorSummaryCounts
        {
            Total = items.Length,
            Ok = items.Count(i => i.Status == "ok"),
            Missing = items.Count(i => i.Status == "missing"),
            HiddenOnly = items.Count(i => i.Status == "hidden_only"),
            Ambiguous = items.Count(i => i.Status == "ambiguous"),
            NotApplicable = items.Count(i => i.Status == "not_applicable"),
            FailedRequired = items.Count(i => i.Severity == "required" && i.Applicability == "applicable" && i.Status is "missing" or "ambiguous"),
        };

        if (ambientReason is not null) return ("unverifiable", items, counts);
        if (pageState.Blockers.Count > 0) return ("blocked_environment", items, counts);

        var onApplicableRoute = pageState.Id == "compose_editor" ||
            profile.Features.Any(f => f.ApplicablePageStateIds.Count > 0 && f.ApplicablePageStateIds.Contains(pageState.Id, StringComparer.Ordinal));
        if (!onApplicableRoute) return ("wrong_page", items, counts);

        var overall = counts.FailedRequired > 0
            ? "failed"
            : items.Any(i => i.Applicability == "applicable" && i.Severity is "required" or "optional" && i.Status is "missing" or "ambiguous" or "hidden_only")
                ? "degraded"
                : "healthy";
        return (overall, items, counts);
    }

    private static bool FeatureReferencesKey(PlatformFeatureDefinition feature, string key) =>
        feature.RequiredControlSelectorKeys.Contains(key, StringComparer.Ordinal) ||
        feature.OptionalControlSelectorKeys.Contains(key, StringComparer.Ordinal) ||
        feature.ReadbackSelectorKeys.Contains(key, StringComparer.Ordinal) ||
        feature.FinalSubmitSelectorKeys.Contains(key, StringComparer.Ordinal);
}
