using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Moko.Publishing.Xiaohongshu;

namespace Moko.Desktop.Services;

public static class PlatformCatalog
{
    public static IPlatformAdapter CreateAdapter(string platformId) => platformId switch
    {
        PlatformIds.Xiaohongshu => new XiaohongshuAdapter(),
        PlatformIds.Twitter => new TwitterAdapter(),
        PlatformIds.LocalFixture => new LocalFixtureAdapter(),
        _ => throw new InvalidOperationException($"不支持的平台：{platformId}"),
    };

    public static Dictionary<string, IPlatformAdapter> CreatePublishAdapters() => new()
    {
        [PlatformIds.Xiaohongshu] = new XiaohongshuAdapter(),
        [PlatformIds.Twitter] = new TwitterAdapter(),
        [PlatformIds.LocalFixture] = new LocalFixtureAdapter(),
    };
}
