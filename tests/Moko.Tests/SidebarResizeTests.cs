using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Domain;
using Moko.Desktop;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class SidebarResizeTests
{
    [Fact]
    public void Preferences_preserve_theme_and_sidebar_width_together()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "moko-ui-prefs-" + Guid.NewGuid() + ".json");
        try
        {
            UiPreferences.SaveThemeMode("Dark", path);
            UiPreferences.SaveSidebarWidth(310, path);
            Assert.Equal("Dark", UiPreferences.LoadThemeMode(path));
            Assert.Equal(310, UiPreferences.LoadSidebarWidth(path));

            UiPreferences.SaveThemeMode("Light", path);
            Assert.Equal(310, UiPreferences.LoadSidebarWidth(path));
            Assert.Equal("Light", UiPreferences.LoadThemeMode(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Sidebar_width_clamps_persists_and_restores_across_collapse()
    {
        double? persisted = null;
        using var fixture = new TestStore();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new StubRunner()), new FakeInteractions(),
            initialSidebarWidth: 232, saveSidebarWidth: w => persisted = w);

        Assert.Equal(new Avalonia.Controls.GridLength(232), workspace.SidebarColumnWidth);
        workspace.SidebarColumnWidth = new Avalonia.Controls.GridLength(120);
        Assert.Equal(200, workspace.SidebarPixelWidth);
        workspace.SaveSidebarWidthPreference();
        Assert.Equal(200, persisted);

        workspace.SidebarColumnWidth = new Avalonia.Controls.GridLength(305);
        workspace.SaveSidebarWidthPreference();
        Assert.Equal(305, persisted);

        workspace.ToggleSidebarCommand.Execute(null);
        Assert.Equal(new Avalonia.Controls.GridLength(0), workspace.SidebarColumnWidth);

        workspace.ToggleSidebarCommand.Execute(null);
        Assert.Equal(new Avalonia.Controls.GridLength(305), workspace.SidebarColumnWidth);
    }

    [AvaloniaFact]
    public void Main_window_shows_sidebar_splitter_and_resizes_column()
    {
        using var fixture = new TestStore();
        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, new FakeInteractions());
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions()),
            new SettingsViewModel(new KeychainSecretStore(), new DisconnectedTransport(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), new StubExecutor(), new FakeInteractions()));
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var splitter = window.GetVisualDescendants().OfType<GridSplitter>().FirstOrDefault(s => s.IsEffectivelyVisible && s.Classes.Contains("sidebar-resizer"));
        Assert.NotNull(splitter);

        workspace.SidebarColumnWidth = new Avalonia.Controls.GridLength(320);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(320, splitter.Bounds.X, 1);

        window.Close();
    }

    [AvaloniaFact]
    public void Real_mouse_drag_respects_min_max_bounds_and_persists_once_at_end()
    {
        using var fixture = new TestStore();
        var widths = new List<double>();
        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, new FakeInteractions(),
            initialSidebarWidth: 232, saveSidebarWidth: w => widths.Add(w));
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions()),
            new SettingsViewModel(new KeychainSecretStore(), new DisconnectedTransport(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), new StubExecutor(), new FakeInteractions()));
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var grid = window.GetVisualDescendants().OfType<Grid>().First(g => g.ColumnDefinitions.Count == 3 && g.ColumnDefinitions[0].Width.IsAbsolute);
        var col = grid.ColumnDefinitions[0];
        var splitter = window.GetVisualDescendants().OfType<GridSplitter>().First(s => s.Classes.Contains("sidebar-resizer"));

        void DragTo(double targetX)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var start = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, 200), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(targetX, start.Y), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(targetX, start.Y), MouseButton.Left);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        DragTo(700);
        Assert.InRange(col.Width.Value, 200, 421);
        Assert.InRange(col.ActualWidth, 200, 421);
        Assert.Equal(col.Width.Value, workspace.SidebarPixelWidth, 0);

        widths.Clear();
        DragTo(40);
        Assert.InRange(col.Width.Value, 199, 420);
        Assert.InRange(col.ActualWidth, 199, 420);
        Assert.Equal(col.Width.Value, workspace.SidebarPixelWidth, 0);
        Assert.Single(widths); // 只在拖拽结束时持久化一次，而非逐 tick 写盘
        Assert.Equal(col.Width.Value, widths[0]);

        window.Close();
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class DisconnectedTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
