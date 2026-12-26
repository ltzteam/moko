namespace Moko.Publishing;

/// <summary>应用内唯一的平台适配器注册表；适配器实例字典只在这里维护一份。</summary>
public sealed class PlatformRegistry
{
    private readonly Dictionary<string, IPlatformAdapter> _adapters;
    private readonly Dictionary<string, PlatformSensingProfile> _sensingProfiles = new(StringComparer.Ordinal);

    public PlatformRegistry(IEnumerable<IPlatformAdapter> adapters)
    {
        var list = adapters?.ToArray() ?? throw new ArgumentNullException(nameof(adapters));
        _adapters = new Dictionary<string, IPlatformAdapter>(StringComparer.Ordinal);
        foreach (var adapter in list)
        {
            if (!_adapters.TryAdd(adapter.Descriptor.Id, adapter))
            {
                throw new ArgumentException($"重复注册的平台适配器：{adapter.Descriptor.Id}", nameof(adapters));
            }
        }
        Adapters = _adapters;
        Capabilities = _adapters.Values.Select(adapter => adapter.Capability).ToArray();
        AuthoringCapabilities = Capabilities.Where(capability => capability.IsAuthoring).ToArray();

        foreach (var adapter in list)
        {
            if (adapter is not IPlatformSensingProvider sensingProvider) continue;
            var profile = sensingProvider.SensingProfile;
            if (adapter is not IPlatformSelectorSource selectorSource)
                throw new ArgumentException($"平台 {adapter.Descriptor.Id} 声明了感知描述但未提供 IPlatformSelectorSource", nameof(adapters));
            ValidateProfile(adapter, profile, selectorSource.Selectors);
            if (!_sensingProfiles.TryAdd(profile.PlatformId, profile))
                throw new ArgumentException($"重复的感知描述 PlatformId：{profile.PlatformId}", nameof(adapters));
        }
        SensingProfiles = _sensingProfiles.Values.ToArray();
    }

    public IReadOnlyDictionary<string, IPlatformAdapter> Adapters { get; }
    public IReadOnlyList<PlatformCapability> Capabilities { get; }
    public IReadOnlyList<PlatformCapability> AuthoringCapabilities { get; }
    public IReadOnlyList<PlatformSensingProfile> SensingProfiles { get; }

    public IPlatformAdapter Get(string platformId) => _adapters.TryGetValue(platformId, out var adapter)
        ? adapter
        : throw new InvalidOperationException($"不支持的平台：{platformId}");

    public bool TryGet(string platformId, out IPlatformAdapter adapter) => _adapters.TryGetValue(platformId, out adapter!);

    public PlatformCapability GetCapability(string platformId) => Get(platformId).Capability;

    public PlatformSensingProfile? TryGetSensingProfile(string platformId) =>
        _sensingProfiles.GetValueOrDefault(platformId);

    public IReadOnlyList<SelectorQuery> GetSelectors(string platformId)
    {
        if (_adapters.TryGetValue(platformId, out var adapter) && adapter is IPlatformSelectorSource source)
            return source.Selectors;
        return [];
    }

    private static void ValidateProfile(IPlatformAdapter adapter, PlatformSensingProfile profile, IReadOnlyList<SelectorQuery> selectors)
    {
        var id = profile.PlatformId;
        if (!string.Equals(id, adapter.Descriptor.Id, StringComparison.Ordinal))
            throw new ArgumentException($"感知描述 PlatformId（{id}）与 Adapter Descriptor.Id（{adapter.Descriptor.Id}）不一致", nameof(adapter));
        if (profile.IsAuthoring != adapter.Capability.IsAuthoring)
            throw new ArgumentException($"平台 {id} 的感知 IsAuthoring 与 Capability.IsAuthoring 不一致", nameof(adapter));

        var keys = new HashSet<string>(selectors.Select(s => s.Key), StringComparer.Ordinal);
        var referenced = new List<string>();
        referenced.AddRange(profile.EditorReadySelectorKeys);
        referenced.AddRange(profile.ProtectedCommitSelectorKeys);
        foreach (var rule in profile.PageStates)
        {
            referenced.AddRange(rule.RequiredSelectorKeys);
            referenced.AddRange(rule.ForbiddenSelectorKeys);
        }
        foreach (var block in profile.BlockRules) referenced.AddRange(block.SelectorKeys);
        foreach (var feature in profile.Features)
        {
            referenced.AddRange(feature.RequiredControlSelectorKeys);
            referenced.AddRange(feature.OptionalControlSelectorKeys);
            referenced.AddRange(feature.ReadbackSelectorKeys);
            referenced.AddRange(feature.FinalSubmitSelectorKeys);
        }
        foreach (var key in referenced.Distinct(StringComparer.Ordinal))
        {
            if (!keys.Contains(key))
                throw new ArgumentException($"平台 {id} 的感知描述引用了 selectors.json 中不存在的 selector 键：{key}", nameof(adapter));
        }
    }
}
