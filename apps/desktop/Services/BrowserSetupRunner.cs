using Moko.MacOS;

namespace Moko.Desktop.Services;

public interface IBrowserSetupRunner
{
    Task InstallAndRestartAsync(CancellationToken cancellationToken = default);
}

public sealed class BrowserSetupRunner : IBrowserSetupRunner
{
    public async Task InstallAndRestartAsync(CancellationToken cancellationToken = default)
    {
        await Task.Run(() =>
        {
            var setup = BrowserSetup.Discover();
            setup.InstallNativeHost();
            setup.RestartChromeWithDefaultProfile();
        }, cancellationToken);
    }
}
