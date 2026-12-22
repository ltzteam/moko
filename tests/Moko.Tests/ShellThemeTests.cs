using Application = Avalonia.Application;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.Controls;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ShellThemeTests
{
    [AvaloniaFact]
    public void Theme_dictionaries_provide_distinct_light_and_dark_tokens()
    {
        var app = Avalonia.Application.Current!;
        Assert.True(app.TryGetResource("SurfaceBrush", ThemeVariant.Light, out var lightBrush));
        Assert.True(app.TryGetResource("SurfaceBrush", ThemeVariant.Dark, out var darkBrush));
        Assert.True(app.TryGetResource("PrimaryBrush", ThemeVariant.Light, out var primaryLight));
        Assert.True(app.TryGetResource("PrimaryBrush", ThemeVariant.Dark, out var primaryDark));

        Assert.Equal(Color.Parse("#FFFFFF"), ((ISolidColorBrush)lightBrush!).Color);

        Assert.Equal(Color.Parse("#18181B"), ((ISolidColorBrush)primaryLight!).Color);
        Assert.Equal(Color.Parse("#FAFAFA"), ((ISolidColorBrush)primaryDark!).Color);
    }

    [AvaloniaFact]
    public async Task Appearance_selector_switches_runtime_theme_variant_via_callback()
    {
        using var fixture = new TestStore();
        var applied = new List<string>();
        var vm = new SettingsViewModel(new FakeKeyStore(), new NullTransport(), new FakeInteractions(), appearanceMode: "System",
            applyAppearance: mode =>
            {
                applied.Add(mode);
                Avalonia.Application.Current!.RequestedThemeVariant = mode switch { "Dark" => ThemeVariant.Dark, "Light" => ThemeVariant.Light, _ => ThemeVariant.Default };
            });

        var window = new Window { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            Avalonia.Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            window.Background = (IBrush)Avalonia.Application.Current.Resources["WindowBrush"]!;
            vm.SelectedAppearance = vm.AppearanceOptions.Single(o => o.Key == "Dark");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ThemeVariant.Dark, Avalonia.Application.Current.ActualThemeVariant);
            Assert.Contains("Dark", applied);

            // Dynamic resource resolved by a control follows the variant.
            var swatch = new Border();
            swatch.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SurfaceBrush"));
            window.Content = swatch;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Color.Parse("#1F1F23"), ((SolidColorBrush)swatch.Background!).Color);

            Avalonia.Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Color.Parse("#FFFFFF"), ((SolidColorBrush)swatch.Background!).Color);
        }
        finally { Avalonia.Application.Current!.RequestedThemeVariant = ThemeVariant.Light; window.Close(); }
        await Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task Unified_shell_has_icon_nav_no_duplicate_brand_bar_and_splitter()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("图文草稿");
        var draft = fixture.Creations.Create(session.Id, TestData.Content("标题", "正文"));
        var publish = new PublishService(fixture.Store, new NullRunner());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new FakeKeyStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));

        var window = new Moko.Desktop.MainWindow { DataContext = main, Width = 960, Height = 640 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        try
        {
            var cv = window.GetVisualDescendants().OfType<Moko.Desktop.Views.CreativeWorkspaceView>().First();
            var pv = window.GetVisualDescendants().OfType<Moko.Desktop.Views.PublishCenterView>().First();
            var sv = window.GetVisualDescendants().OfType<Moko.Desktop.Views.SettingsView>().First();
            Assert.True(cv.IsEffectivelyVisible);
            Assert.False(pv.IsEffectivelyVisible);
            Assert.False(sv.IsEffectivelyVisible);
            var textBlocks = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.DoesNotContain("共创与可靠分发", textBlocks);

            // Nav buttons navigate and mark themselves active.
            var publishNav = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("nav") && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "发布"));
            publishNav.Command!.Execute(publishNav.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.True(main.IsPublish);
            Assert.Contains("active", publishNav.Classes);

            var settingsNav = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("nav") && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "设置"));
            settingsNav.Command!.Execute(settingsNav.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.True(main.IsSettings);
            Assert.Contains(window.GetVisualDescendants().OfType<ComboBox>(), c => IsVisibleInTree(c));

            // Back to creative, open draft -> split with GridSplitter and icons visible.
            main.NavigateCommand.Execute(AppPage.Creative);
            await workspace.OpenDraftFromHistoryAsync(draft.Id);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(window.GetVisualDescendants().OfType<GridSplitter>(), IsVisibleInTree);
            Assert.True(window.GetVisualDescendants().OfType<IconView>().Count(IsVisibleInTree) >= 4);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Headless_layout_matrix_fits_minimum_and_default_sizes_in_light_and_dark()
    {
        using var fixture = new TestStore();
        var draft = fixture.Creations.Create(fixture.Store.CreateSession("矩阵测试").Id, TestData.Content("矩阵标题", "矩阵正文内容"));
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);

        var publish = new PublishService(fixture.Store, new NullRunner());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);

        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Avalonia.Application.Current!.RequestedThemeVariant = variant;
                foreach (var (width, height) in new[] { (960, 640), (1440, 900) })
                {
                    var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, interactions),
                        new SettingsViewModel(new FakeKeyStore(), new NullTransport(), interactions),
                        new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
                    var window = new Moko.Desktop.MainWindow { DataContext = main, Width = width, Height = height };
                    window.Show();
                    try
                    {
                        await workspace.OpenDraftFromHistoryAsync(draft.Id);
                        foreach (var page in new[] { AppPage.Creative, AppPage.Publish, AppPage.Settings })
                        {
                            main.NavigateCommand.Execute(page);
                            window.UpdateLayout();
                            Dispatcher.UIThread.RunJobs();

                            var rightLimit = window.Bounds.Width + 1;
                            var visibleCards = window.GetVisualDescendants().OfType<Border>()
                                .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("card")).ToArray();
                            foreach (var card in visibleCards)
                            {
                                var cardRight = card.TranslatePoint(new Avalonia.Point(card.Bounds.Width, 0), window)!.Value.X;
                                Assert.True(cardRight <= rightLimit, $"{page} {variant} {width}x{height}: card right {cardRight} exceeded window {width}");
                            }
                        }
                    }
                    finally { window.Close(); }
                }
            }
        }
        finally { Avalonia.Application.Current!.RequestedThemeVariant = ThemeVariant.Light; }
    }

    private static bool IsVisibleInTree(Avalonia.Visual visual)
        => visual.IsVisible && (visual.GetVisualParent() is not Avalonia.Visual parent || IsVisibleInTree(parent));

    private sealed class FakeKeyStore : IApiKeyStore
    {
        public bool IsConfigured() => false;
        public void SaveApiKey(string apiKey) { }
        public void Clear() { }
    }

    private sealed class NullTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }
}
