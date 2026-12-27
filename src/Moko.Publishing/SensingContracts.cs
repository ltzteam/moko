namespace Moko.Publishing;

public interface IPlatformSensingProvider
{
    PlatformSensingProfile SensingProfile { get; }
}

/// <summary>可选只读 selector 源；直接返回 Adapter 已加载的同一份 selector 集，避免第二份真相源。</summary>
public interface IPlatformSelectorSource
{
    IReadOnlyList<SelectorQuery> Selectors { get; }
}

public sealed record FixtureRouteRule
{
    public IReadOnlyList<string> Hostnames { get; init; } = [];
    public string PathPrefix { get; init; } = "";
    public bool ExactPath { get; init; }
    public string? PlatformIdOverride { get; init; }
}

public sealed record PageStateRule
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public int Priority { get; init; }
    public string? HostnameOrPath { get; init; }
    public IReadOnlyList<string> RequiredSelectorKeys { get; init; } = [];
    public IReadOnlyList<string> ForbiddenSelectorKeys { get; init; } = [];
    public string? UrlIncludes { get; init; }
    public string? StorageAccount { get; init; }
    public string? PageStateFlag { get; init; }
}

public sealed record BlockRule
{
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
    public IReadOnlyList<string> UrlIncludes { get; init; } = [];
    public IReadOnlyList<string> SelectorKeys { get; init; } = [];
    public bool CheckObservationChallenge { get; init; }
}

public sealed record NetworkEvidenceHint
{
    public string UrlIncludes { get; init; } = "";
    public string? Method { get; init; }
}

public sealed record PlatformFeatureDefinition
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Category { get; init; } = "custom";
    public string Description { get; init; } = "";
    public string? EntryUrl { get; init; }
    public IReadOnlyList<string> ApplicablePageStateIds { get; init; } = [];
    public IReadOnlyList<string> RequiredControlSelectorKeys { get; init; } = [];
    public IReadOnlyList<string> OptionalControlSelectorKeys { get; init; } = [];
    public IReadOnlyList<string> ReadbackSelectorKeys { get; init; } = [];
    public IReadOnlyList<string> FinalSubmitSelectorKeys { get; init; } = [];
    public IReadOnlyList<NetworkEvidenceHint>? NetworkEvidenceHints { get; init; }
    public bool OnDemandTrigger { get; init; }
}

public sealed record PlatformSensingProfile
{
    public string PlatformId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsAuthoring { get; init; }
    public bool IsFixturePlatform { get; init; }
    public string? EntryUrl { get; init; }
    public string FixtureStatus { get; init; } = "synthetic_live_capture_pending";
    public IReadOnlyList<string> Hostnames { get; init; } = [];
    public IReadOnlyList<string> PathPatterns { get; init; } = [];
    public IReadOnlyList<FixtureRouteRule> FixtureRoutes { get; init; } = [];
    public IReadOnlyList<PageStateRule> PageStates { get; init; } = [];
    public IReadOnlyList<BlockRule> BlockRules { get; init; } = [];
    public IReadOnlyList<PlatformFeatureDefinition> Features { get; init; } = [];
    public IReadOnlyList<string> EditorReadySelectorKeys { get; init; } = [];
    public IReadOnlyList<string> ProtectedCommitSelectorKeys { get; init; } = [];
    public IReadOnlyList<string> ProtectedCommitSelectors { get; init; } = [];
    public IReadOnlyList<string> AccountStorageKeys { get; init; } = [];
}

public sealed class DiagnosticSessionState
{
    private readonly object _sync = new();
    private bool _cdpEnabled;

    public string OwnerToken { get; } = Guid.NewGuid().ToString("N");

    public event Action<bool>? CdpEnabledChanged;

    public bool IsCdpEnabled
    {
        get { lock (_sync) return _cdpEnabled; }
    }

    public void SetCdpEnabled(bool enabled)
    {
        var changed = false;
        lock (_sync)
        {
            if (_cdpEnabled != enabled)
            {
                _cdpEnabled = enabled;
                changed = true;
            }
        }
        if (changed) CdpEnabledChanged?.Invoke(enabled);
    }
}
