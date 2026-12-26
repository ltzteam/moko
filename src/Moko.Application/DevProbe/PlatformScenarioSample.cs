using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Moko.Publishing;

namespace Moko.Application.DevProbe;

public sealed record PlatformScenarioExpected
{
    public string? PlatformId { get; init; }
    public string? Environment { get; init; }
    public string? PageState { get; init; }
    public Dictionary<string, string>? Features { get; init; }
    public Dictionary<string, string>? FeatureReasonCodes { get; init; }
    public string[]? RequiredSelectorKeys { get; init; }
    public bool AdapterSmoke { get; init; } = true;
    public string? ExpectedDecisionType { get; init; }
}

public sealed record PlatformScenarioSample
{
    public int SchemaVersion { get; init; } = 1;
    public string Platform { get; init; } = "";
    public string Scenario { get; init; } = "";
    public string? Note { get; init; }
    public DateTimeOffset? CapturedAt { get; init; }
    public string? SourceOrigin { get; init; }
    public PlatformScenarioExpected Expected { get; init; } = new();
    public Observation Observation { get; init; } = new();

    public string ToJson() => JsonSerializer.Serialize(this, SampleJsonContext.Options);

    public JsonNode ToJsonNode() => JsonSerializer.SerializeToNode(this, SampleJsonContext.Options) ?? new JsonObject();

    public static PlatformScenarioSample Parse(string json)
    {
        var sample = JsonSerializer.Deserialize<PlatformScenarioSample>(json, MokoJson.Options)
            ?? throw new JsonException("样本内容为空或不是合法 JSON 对象");
        return sample;
    }

    public static async Task<PlatformScenarioSample> LoadAsync(string path, CancellationToken cancellationToken = default) =>
        Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));

    private static class SampleJsonContext
    {
        public static readonly JsonSerializerOptions Options = new(MokoJson.Options)
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }
}

public sealed record ScenarioCheck(string Name, bool Ok, string? Expected, string? Actual, string Detail);

public sealed record ScenarioReplayReport(
    string Platform,
    string Scenario,
    bool Ok,
    IReadOnlyList<ScenarioCheck> Checks,
    IReadOnlyList<string> Warnings,
    JsonObject? AdapterDecision);

/// <summary>
/// 离线样本回放器：纯函数回放平台识别、页面阶段、功能可用性、selector 健康与适配器状态机第一步，
/// 不访问任何浏览器或网络。可直接用于单元测试或 CLI `replay`。
/// </summary>
public static class PlatformScenarioReplay
{
    public static ScenarioReplayReport Run(PlatformRegistry registry, PlatformScenarioSample sample)
    {
        var checks = new List<ScenarioCheck>();
        var warnings = new List<string>();
        var observation = sample.Observation.DeepCopy();
        var expected = sample.Expected;

        if (sample.SchemaVersion != 1)
            checks.Add(new ScenarioCheck("schema_version", false, "1", sample.SchemaVersion.ToString(), "不支持的样本 schema 版本"));

        var targetPlatformId = expected.PlatformId ?? (string.IsNullOrWhiteSpace(sample.Platform) ? null : sample.Platform);
        var profile = targetPlatformId is not null ? registry.TryGetSensingProfile(targetPlatformId) : null;
        checks.Add(new ScenarioCheck(
            "profile_declared",
            profile is not null,
            targetPlatformId ?? "非空平台 ID",
            profile?.PlatformId ?? "null",
            profile is not null ? "平台感知描述已注册" : "平台感知描述未注册或 platform 字段为空"));

        var url = observation.Url ?? "";
        var match = PlatformRecognizer.Recognize(url, observation, registry.SensingProfiles);
        if (targetPlatformId is not null)
        {
            checks.Add(new ScenarioCheck(
                "platform_recognized",
                string.Equals(match.PlatformId, targetPlatformId, StringComparison.Ordinal),
                targetPlatformId,
                match.PlatformId ?? "null",
                string.Join("; ", match.Reasons)));
        }

        var environment = PlatformRecognizer.DetermineEnvironment(url, match);
        if (!string.IsNullOrWhiteSpace(expected.Environment))
        {
            checks.Add(new ScenarioCheck(
                "environment",
                string.Equals(environment, expected.Environment, StringComparison.Ordinal),
                expected.Environment,
                environment,
                "页面环境判定（production / local_fixture / local / unknown）"));
        }

        var pageState = PageStateEvaluator.Evaluate(profile, url, observation, ambientReason: null);
        if (!string.IsNullOrWhiteSpace(expected.PageState))
        {
            var blockers = pageState.Blockers.Count == 0 ? "无" : string.Join(", ", pageState.Blockers.Select(b => b.Code));
            checks.Add(new ScenarioCheck(
                "page_state",
                string.Equals(pageState.Id, expected.PageState, StringComparison.Ordinal),
                expected.PageState,
                pageState.Id,
                $"页面阶段标签={pageState.Label}；Blockers={blockers}；IsEditorReady={pageState.IsEditorReady}"));
        }

        AccountInfo? account = null;
        var effectiveProfileId = profile?.PlatformId ?? targetPlatformId;
        if (profile is not null && effectiveProfileId is not null && registry.Adapters.TryGetValue(effectiveProfileId, out var targetReaderAdapter) && targetReaderAdapter is IPlatformTargetReader targetReader)
        {
            try
            {
                var platformAccount = targetReader.ReadAccount(observation);
                if (platformAccount is not null) account = new AccountInfo { AccountId = platformAccount.AccountId, DisplayName = platformAccount.DisplayName };
            }
            catch (Exception error)
            {
                warnings.Add($"账号读取在样本上抛出异常：{error.Message}");
            }
        }

        if (profile is not null)
        {
            var featureMap = profile.Features.ToDictionary(f => f.Id, StringComparer.Ordinal);
            foreach (var (featureId, expectedAvailability) in expected.Features ?? new Dictionary<string, string>())
            {
                if (!featureMap.TryGetValue(featureId, out var definition))
                {
                    checks.Add(new ScenarioCheck($"feature:{featureId}", false, expectedAvailability, "undeclared", "该功能未在 SensingProfile.Features 中声明"));
                    continue;
                }
                var probe = FeatureTruthEvaluator.Evaluate(definition, profile, pageState, observation, account, ambientReason: null);
                checks.Add(new ScenarioCheck(
                    $"feature:{featureId}",
                    string.Equals(probe.Availability, expectedAvailability, StringComparison.Ordinal),
                    expectedAvailability,
                    probe.Availability,
                    $"{probe.ReasonCode} — {probe.Reason}"));

                if (expected.FeatureReasonCodes is not null && expected.FeatureReasonCodes.TryGetValue(featureId, out var expectedReason))
                {
                    checks.Add(new ScenarioCheck(
                        $"feature_reason:{featureId}",
                        string.Equals(probe.ReasonCode, expectedReason, StringComparison.Ordinal),
                        expectedReason,
                        probe.ReasonCode,
                        probe.Reason));
                }
            }

            if (expected.RequiredSelectorKeys is { Length: > 0 } requiredKeys)
            {
                foreach (var key in requiredKeys.Distinct(StringComparer.Ordinal))
                {
                    var matches = PageStateEvaluator.SafeMatches(observation, key).Count;
                    checks.Add(new ScenarioCheck($"required_selector:{key}", matches > 0, ">0", matches.ToString(), "期望关键 selector 至少命中 1 个安全元素"));
                }
            }

            var selectors = registry.GetSelectors(profile.PlatformId);
            var health = SelectorHealthEvaluator.Evaluate(profile, selectors, pageState, observation, ambientReason: null);
            foreach (var item in health.Items)
            {
                if (item.Applicability == "applicable" && item.Severity == "required" && item.Status == "missing")
                {
                    warnings.Add($"必需 selector 未命中：{item.Key}");
                }
            }
            if (health.Counts.FailedRequired > 0)
                warnings.Add($"适用路由下必需 selector 失败数（missing/ambiguous）={health.Counts.FailedRequired}");
        }

        JsonObject? adapterDecisionJson = null;
        if (expected.AdapterSmoke)
        {
            var adapterPlatformId = effectiveProfileId;
            if (adapterPlatformId is not null && registry.Adapters.TryGetValue(adapterPlatformId, out var adapter) && adapter.Capability.IsAuthoring)
            {
                try
                {
                    var draft = new PublishDraft(
                        Guid.NewGuid().ToString("N"),
                        adapterPlatformId,
                        1, 1,
                        "回放测试标题",
                        "回放测试正文内容",
                        adapter.Capability.MinMediaCount > 0 ? Enumerable.Range(1, adapter.Capability.MinMediaCount).Select(i => $"/tmp/moko-probe-sample-{i}.jpg").ToArray() : [],
                        ["回放话题"],
                        PublishDraft.DefaultConfig());
                    var decision = adapter.Next(adapter.InitialState(draft), observation);
                    var decisionType = JsonSerializer.Serialize(decision.Type, MokoJson.Options).Trim('"');
                    var actionKind = decision.Action?.Kind is { } kind
                        ? JsonSerializer.Serialize(kind, MokoJson.Options).Trim('"')
                        : null;
                    var stepOk = !string.IsNullOrWhiteSpace(decision.State.Step);
                    var expectedDecisionOk = string.IsNullOrWhiteSpace(expected.ExpectedDecisionType) ||
                        string.Equals(decisionType, expected.ExpectedDecisionType, StringComparison.Ordinal);
                    checks.Add(new ScenarioCheck(
                        "adapter_smoke",
                        stepOk && expectedDecisionOk,
                        expected.ExpectedDecisionType ?? "状态机不抛异常且返回非空 Step",
                        $"{decisionType}/{decision.State.Step}",
                        decision.Message ?? (actionKind is not null ? $"下一动作={actionKind}" : "无消息")));

                    adapterDecisionJson = new JsonObject
                    {
                        ["platform_id"] = adapterPlatformId,
                        ["decision_type"] = decisionType,
                        ["step"] = decision.State.Step,
                        ["action_kind"] = actionKind,
                        ["action_target"] = decision.Action?.Target,
                        ["committing"] = decision.Action?.Committing,
                        ["message"] = decision.Message is { Length: > 200 } m ? m[..200] + "…" : decision.Message,
                    };
                }
                catch (Exception error)
                {
                    checks.Add(new ScenarioCheck("adapter_smoke", false, "状态机不抛异常", "exception", $"{error.GetType().Name}: {error.Message}"));
                }
            }
        }

        return new ScenarioReplayReport(sample.Platform, sample.Scenario, checks.All(c => c.Ok), checks, warnings.Distinct().ToArray(), adapterDecisionJson);
    }
}
