using Moko.Publishing;
using Moko.Publishing.Twitter;
using Moko.Publishing.Xiaohongshu;

namespace Moko.Desktop.Services;

public static class PlatformCatalog
{
    public static PlatformRegistry Shared { get; } = CreateRegistry();

    public static PlatformRegistry CreateRegistry() => new(
    [
        new XiaohongshuAdapter(),
        new TwitterAdapter(),
        new LocalFixtureAdapter(),
    ]);

    public static IPlatformAdapter CreateAdapter(string platformId) => Shared.Get(platformId);
}
