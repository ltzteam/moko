namespace Moko.Publishing;

/// <summary>应用内唯一的平台适配器注册表；适配器实例字典只在这里维护一份。</summary>
public sealed class PlatformRegistry
{
    private readonly Dictionary<string, IPlatformAdapter> _adapters;

    public PlatformRegistry(IEnumerable<IPlatformAdapter> adapters)
    {
        _adapters = new Dictionary<string, IPlatformAdapter>(StringComparer.Ordinal);
        foreach (var adapter in adapters)
        {
            if (!_adapters.TryAdd(adapter.Descriptor.Id, adapter))
            {
                throw new ArgumentException($"重复注册的平台适配器：{adapter.Descriptor.Id}", nameof(adapters));
            }
        }
        Adapters = _adapters;
        Capabilities = _adapters.Values.Select(adapter => adapter.Capability).ToArray();
        AuthoringCapabilities = Capabilities.Where(capability => capability.IsAuthoring).ToArray();
    }

    public IReadOnlyDictionary<string, IPlatformAdapter> Adapters { get; }
    public IReadOnlyList<PlatformCapability> Capabilities { get; }
    public IReadOnlyList<PlatformCapability> AuthoringCapabilities { get; }

    public IPlatformAdapter Get(string platformId) => _adapters.TryGetValue(platformId, out var adapter)
        ? adapter
        : throw new InvalidOperationException($"不支持的平台：{platformId}");

    public bool TryGet(string platformId, out IPlatformAdapter adapter) => _adapters.TryGetValue(platformId, out adapter!);

    public PlatformCapability GetCapability(string platformId) => Get(platformId).Capability;
}
