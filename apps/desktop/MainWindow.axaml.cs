using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Moko.Desktop.ViewModels;

namespace Moko.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        var sidebarResizer = this.FindControl<GridSplitter>("SidebarResizer");
        if (sidebarResizer is not null)
        {
            sidebarResizer.DragCompleted += (_, _) =>
            {
                if (DataContext is MainViewModel main && sidebarResizer.Parent is Grid g)
                    main.Creative.SyncSidebarWidthFromColumn(g.ColumnDefinitions[0].Width.Value);
            };
        }
        Opened += (_, _) =>
        {
            if (DataContext is MainViewModel main) main.Creative.RequestComposerFocus();
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (DataContext is MainViewModel main)
        {
            if (e.Key == Key.Escape && main.Creative.ManualPublishOpen)
            {
                main.Creative.PublishNode?.CancelCommand.Execute(null);
                e.Handled = true;
                return;
            }

            var commandModifier = e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
            if (commandModifier && e.Key == Key.N)
            {
                if (!main.IsCreative) main.NavigateCommand.Execute(AppPage.Creative);
                main.Creative.NewConversationCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (commandModifier && e.Key == Key.L)
            {
                if (!main.IsCreative) main.NavigateCommand.Execute(AppPage.Creative);
                main.Creative.RequestComposerFocus();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && main.IsCreative && main.Creative.Busy)
            {
                main.Creative.StopCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        base.OnKeyDown(e);
    }
}
