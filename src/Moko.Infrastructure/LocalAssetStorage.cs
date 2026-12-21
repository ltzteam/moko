using Moko.Domain;

namespace Moko.Application;

public sealed class LocalAssetStorage(IMokoStore store, string assetRoot) : IAssetStorage
{
    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
    };

    public static string DefaultAssetRoot()
    {
        if (Environment.GetEnvironmentVariable("MOKO_ASSET_ROOT") is { Length: > 0 } overridePath) return Path.GetFullPath(overridePath);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", "com.moko.app", "avalonia", "assets");
    }

    public async Task<LocalAsset> ImportAsync(string sourcePath, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(sourcePath)) throw new InvalidOperationException("图片路径无效");
        var info = new FileInfo(sourcePath);
        if (!info.Exists) throw new InvalidOperationException("图片文件不存在");
        if (info.Length > 10 * 1024 * 1024) throw new InvalidOperationException("单张图片不能超过 10 MiB");
        if (!MediaTypes.TryGetValue(info.Extension, out var mediaType)) throw new InvalidOperationException("仅支持 JPEG、PNG 和 WebP 图片");
        Directory.CreateDirectory(assetRoot);
        var destination = Path.Combine(assetRoot, Guid.NewGuid() + info.Extension.ToLowerInvariant());
        await using (var input = info.OpenRead())
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            return store.RegisterAsset(destination, info.Name, mediaType, info.Length);
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }
}
