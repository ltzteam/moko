using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Moko.Application;
using Moko.Application.DevProbe;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.MacOS;
using Moko.Publishing;

namespace Moko.Desktop;

public partial class App : Avalonia.Application
{
    private NativeBridge? _bridge;
    private PublishService? _publish;
    private CreativeWorkspaceViewModel? _workspace;
    private MainViewModel? _main;
#if DEBUG
    private DevProbeServer? _devProbeServer;
#endif
    private bool _allowClose;
    private bool _checkingClose;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ThemeResources.Register(Resources);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var themeMode = UiPreferences.LoadThemeMode();
            RequestedThemeVariant = UiPreferences.ResolveVariant(themeMode);
            var window = new MainWindow();
            var store = new SqliteMokoStore(SqliteMokoStore.DefaultDatabasePath());
            store.RecoverInterruptedPublishTasks();
            var assets = new LocalAssetStorage(store, LocalAssetStorage.DefaultAssetRoot());
            var creations = new CreationService(store, assets);
            var secrets = new KeychainSecretStore();
            var endpointStore = new ClaudeEndpointStore();
            var model = new KeychainClaudeChatModel(secrets, new HttpClient(), endpointStore);
            var platforms = PlatformCatalog.Shared;

            IBrowserPrimitiveTransport transport;
            try
            {
                _bridge = NativeBridge.Listen(Environment.GetEnvironmentVariable("MOKO_NATIVE_SOCKET"));
                transport = _bridge;
            }
            catch
            {
                transport = new DisconnectedTransport();
            }
            var input = new MacInputController();
            var executor = new BrowserExecutor(transport, input);
            var sharedBrowserGate = new SemaphoreSlim(1, 1);
            var cdpSession = new DiagnosticSessionState();
            var evidenceStore = new DiagnosticEvidenceStore();
            var primitiveCoordinator = new BrowserPrimitiveCoordinator(transport, executor, cdpSession);
            var sensingService = new PlatformSensingService(platforms, primitiveCoordinator, sharedBrowserGate, cdpSession, evidenceStore: evidenceStore);
            var publicRateLimiter = new PublicInteractionRateLimiter(store);
            var actionTicketExecutor = new PublicActionTicketExecutor(store, platforms, executor, sharedBrowserGate, publicRateLimiter);
            var agent = new CreativeAgent(store, creations, model, CreativeSkill.Load(), platforms, sensingService, executor, sharedBrowserGate,
                isPublicLikeCollectAutoConfirm: () => UiPreferences.LoadPublicLikeCollectNoConfirm(), rateLimiter: publicRateLimiter);
            var runner = new SerialRunner(gate: sharedBrowserGate);
            var taskRunner = new PublishTaskRunner(store, runner, executor, platforms.Adapters);
            _publish = new PublishService(store, taskRunner, platforms);
#if DEBUG
            if (!string.Equals(Environment.GetEnvironmentVariable("MOKO_DEV_PROBE"), "0", StringComparison.Ordinal))
            {
                var probeService = new DevProbeService(platforms, primitiveCoordinator, sharedBrowserGate, cdpSession, sensingService);
                _devProbeServer = new DevProbeServer(DevProbeProtocol.DefaultSocketPath(), probeService.HandleAsync);
                _ = _devProbeServer.StartAsync();
            }
#endif

            var interactions = new AvaloniaUserInteractions(window);
            _workspace = new CreativeWorkspaceViewModel(store, creations, assets, agent, _publish, interactions, platforms: platforms, initialSidebarWidth: UiPreferences.LoadSidebarWidth(), saveSidebarWidth: w => UiPreferences.SaveSidebarWidth(w),
                executePublicActionTicket: (token, text, ct) => actionTicketExecutor.ExecuteTicketAsync(token, text, ct),
                cancelPublicActionTicket: token => actionTicketExecutor.CancelTicket(token));
            _main = new MainViewModel(
                _workspace,
                new PublishHistoryViewModel(store, _publish, interactions),
                new SettingsViewModel(secrets, transport, interactions, appearanceMode: themeMode, applyAppearance: mode =>
                {
                    UiPreferences.SaveThemeMode(mode);
                    RequestedThemeVariant = UiPreferences.ResolveVariant(mode);
                }, endpointStore: endpointStore, environment: Environment.GetEnvironmentVariable, cdpSession: cdpSession),
                new DiagnosticsViewModel(runner, executor, interactions, sensingService, primitiveCoordinator, evidenceStore, sharedBrowserGate, platforms, revealInFolder: null, cdpSession: cdpSession));
            window.DataContext = _main;
            desktop.MainWindow = window;
            window.Closing += async (_, args) =>
            {
                if (_allowClose) return;
                args.Cancel = true;
                if (_checkingClose) return;
                _checkingClose = true;
                var accepted = await _workspace.PrepareToLeaveAsync();
                _checkingClose = false;
                if (accepted)
                {
                    _allowClose = true;
                    window.Close();
                }
            };
            desktop.Exit += (_, _) =>
            {
                try
                {
                    cdpSession.SetCdpEnabled(false);
                    var closeTask = (primitiveCoordinator as IDiagnosticSessionTransport)?.CloseDiagnosticSessionAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);
                    closeTask?.GetAwaiter().GetResult();
                }
                catch { }
                Shutdown();
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void Shutdown()
    {
#if DEBUG
        try { _devProbeServer?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        _devProbeServer = null;
#endif
        _main?.Dispose();
        _workspace?.Dispose();
        _publish?.CancelActiveRuns();
        _bridge?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

internal sealed class DisconnectedTransport : IBrowserPrimitiveTransport
{
    public bool IsConnected => false;
    public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new ExecutorException("浏览器扩展未连接");
    public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new ExecutorException("浏览器扩展未连接");
    public Task<BrowserPrimitiveResult> InvokePrimitiveAsync(BrowserPrimitiveCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(BrowserPrimitiveResult.Failure(command.Primitive, "extension_disconnected", "浏览器扩展未连接", command.TabId));
    public Task<ExtensionInfo?> GetExtensionInfoAsync(CancellationToken cancellationToken) =>
        throw new BrowserPrimitiveException(new BrowserPrimitiveError { Code = "extension_disconnected", Message = "浏览器扩展未连接" });
}
