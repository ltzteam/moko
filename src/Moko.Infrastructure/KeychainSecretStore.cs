using System.Diagnostics;

using Moko.Application;

namespace Moko.Infrastructure;

public sealed class KeychainSecretStore : IApiKeyStore, IReadableApiKeyStore
{
    private const string Service = "com.moko.app";
    private const string Account = "anthropic-api-key";

    public string? GetApiKey()
    {
        var result = Run(true, "find-generic-password", "-s", Service, "-a", Account, "-w");
        return result is null || result.Length == 0 ? null : result;
    }

    public bool IsConfigured() => GetApiKey() is not null;

    public void SaveApiKey(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("API Key 不能为空");
        Run(false, "add-generic-password", "-U", "-s", Service, "-a", Account, "-w", apiKey);
    }

    public void Clear() => Run(true, "delete-generic-password", "-s", Service, "-a", Account);

    private static string? Run(bool allowNotFound, params string[] arguments)
    {
        var start = new ProcessStartInfo("/usr/bin/security")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法访问 macOS Keychain");
        var output = process.StandardOutput.ReadToEnd().Trim();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode == 44 && allowNotFound) return null;
        if (process.ExitCode != 0) throw new InvalidOperationException("macOS Keychain 操作失败");
        return output;
    }
}
