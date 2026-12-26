namespace Moko.Application;

public sealed record ScreenshotEvidence(
    string FilePath,
    string FileName,
    int Width,
    int Height,
    string MimeType,
    long ByteCount,
    ulong TabId,
    string UrlPath,
    DateTimeOffset CapturedAt);

/// <summary>
/// 本地诊断证据目录（仅当前用户可读写，目录 0700 / 文件 0600）。
/// 与正式创作 Asset 存储完全隔离，绝不自动上传或发送给模型。
/// </summary>
public sealed class DiagnosticEvidenceStore(string? rootDirectory = null)
{
    public string RootDirectory { get; } = Path.GetFullPath(rootDirectory ?? DefaultRootDirectory());

    public static string DefaultRootDirectory()
    {
        if (Environment.GetEnvironmentVariable("MOKO_DIAGNOSTICS_EVIDENCE_DIR") is { Length: > 0 } custom)
            return custom;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", "com.moko.app", "avalonia", "diagnostics-evidence");
    }

    public async Task<ScreenshotEvidence> SaveScreenshotAsync(
        string base64Data,
        string mimeType,
        int width,
        int height,
        ulong tabId,
        string? url,
        CancellationToken cancellationToken = default)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64Data);
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("截图 base64 数据格式无效", error);
        }
        if (bytes.Length == 0 || bytes.Length > 2 * 1024 * 1024)
            throw new InvalidDataException("截图字节数为空或超过单张 2 MiB 上限");

        var normalizedMime = mimeType is "image/png" ? "image/png" : "image/jpeg";
        var ext = normalizedMime == "image/png" ? "png" : "jpg";
        EnsureProtectedDirectory();
        var fileName = $"screenshot-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..48] + $".{ext}";
        var fullPath = Path.Combine(RootDirectory, fileName);
        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken).ConfigureAwait(false);
        ProtectFile(fullPath);

        var urlPath = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";
        return new ScreenshotEvidence(fullPath, fileName, width, height, normalizedMime, bytes.Length, tabId, urlPath, DateTimeOffset.UtcNow);
    }

    public async Task<string> WriteProtectedTextAsync(string fileName, string content, CancellationToken cancellationToken = default)
    {
        EnsureProtectedDirectory();
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName) || safeName != fileName)
            throw new InvalidOperationException("证据文件名不能包含路径分隔符");
        var fullPath = Path.Combine(RootDirectory, safeName);
        await File.WriteAllTextAsync(fullPath, content, cancellationToken).ConfigureAwait(false);
        ProtectFile(fullPath);
        return fullPath;
    }

    public bool IsInsideRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var full = Path.GetFullPath(path);
        var rootWithSlash = RootDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(rootWithSlash, StringComparison.Ordinal) && !full.Contains("..", StringComparison.Ordinal);
    }

    private void EnsureProtectedDirectory()
    {
        Directory.CreateDirectory(RootDirectory);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(RootDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void ProtectFile(string fullPath)
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
