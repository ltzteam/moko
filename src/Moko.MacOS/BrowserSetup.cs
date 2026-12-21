using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.MacOS;

public sealed record BrowserDiagnostics(
    bool ManifestPresent,
    bool ManifestHasStableId,
    bool HostBinaryPresent,
    bool ExtensionDirectoryPresent);

public sealed class BrowserSetup
{
    public const string ExtensionId = "jijmbokeffcbnccpkmgffonfhjajgaaj";
    private readonly string _extensionDirectory;
    private readonly string _hostBinary;
    private readonly string _manifestPath;

    private BrowserSetup(string extensionDirectory, string hostBinary, string manifestPath)
    {
        _extensionDirectory = extensionDirectory;
        _hostBinary = hostBinary;
        _manifestPath = manifestPath;
    }

    public static BrowserSetup Discover()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var manifest = Path.Combine(home, "Library", "Application Support", "Google", "Chrome", "NativeMessagingHosts", "com.moko.native_host.json");
        var executableDirectory = AppContext.BaseDirectory;
        var packagedExtension = Path.GetFullPath(Path.Combine(executableDirectory, "..", "Resources", "extension"));
        var packagedHost = Path.Combine(executableDirectory, "moko-native-host");
        if (Directory.Exists(packagedExtension) && File.Exists(packagedHost)) return new BrowserSetup(packagedExtension, packagedHost, manifest);

        var root = Environment.GetEnvironmentVariable("MOKO_ROOT") ?? Directory.GetCurrentDirectory();
        var developmentHost = Path.Combine(root, "apps", "native-host", "bin", "Debug", "net10.0", "moko-native-host");
        return new BrowserSetup(Path.Combine(root, "apps", "extension"), developmentHost, manifest);
    }

    public BrowserDiagnostics Diagnostics()
    {
        JsonObject? manifest = null;
        try { manifest = JsonNode.Parse(File.ReadAllText(_manifestPath))?.AsObject(); } catch { }
        return new BrowserDiagnostics(
            manifest is not null,
            manifest?["allowed_origins"]?.AsArray().Any(origin => origin?.GetValue<string>() == $"chrome-extension://{ExtensionId}/") == true,
            File.Exists(_hostBinary),
            Directory.Exists(_extensionDirectory));
    }

    public void InstallNativeHost()
    {
        var host = Path.GetFullPath(_hostBinary);
        if (!File.Exists(host)) throw new FileNotFoundException("Native host 尚未构建", host);
        Directory.CreateDirectory(Path.GetDirectoryName(_manifestPath)!);
        var manifest = new JsonObject
        {
            ["name"] = "com.moko.native_host",
            ["description"] = "Moko read-only browser observation bridge",
            ["path"] = host,
            ["type"] = "stdio",
            ["allowed_origins"] = new JsonArray($"chrome-extension://{ExtensionId}/"),
        };
        File.WriteAllText(_manifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>调用方必须先取得用户确认；只正常退出 Chrome，不强杀进程。</summary>
    public void RestartChromeWithDefaultProfile()
    {
        var extension = Path.GetFullPath(_extensionDirectory);
        if (!Directory.Exists(extension)) throw new DirectoryNotFoundException("找不到内置浏览器扩展");
        if (ChromeRunning())
        {
            Run("osascript", "-e", "tell application \"Google Chrome\" to quit");
            for (var attempt = 0; attempt < 100 && ChromeRunning(); attempt++) Thread.Sleep(100);
            if (ChromeRunning()) throw new InvalidOperationException("Chrome 尚未正常退出，请处理浏览器提示后重试");
        }
        Run("open", "-na", "Google Chrome", "--args", $"--load-extension={extension}", "--no-first-run");
    }

    private static bool ChromeRunning()
    {
        var start = new ProcessStartInfo("pgrep", "-x Google Chrome") { UseShellExecute = false };
        using var process = Process.Start(start);
        process?.WaitForExit();
        return process?.ExitCode == 0;
    }

    private static void Run(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {file}");
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{file} 执行失败");
    }
}
