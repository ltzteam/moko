using System.Diagnostics;
using Moko.Application;

namespace Moko.Desktop.Services;

public sealed class ShellExternalUrlOpener : IExternalUrlOpener
{
    public Task OpenAsync(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
