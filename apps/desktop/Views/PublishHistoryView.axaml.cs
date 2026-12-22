using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Moko.Desktop.Views;

public partial class PublishHistoryView : UserControl
{
    private bool _compactToolbar;

    public PublishHistoryView()
    {
        AvaloniaXamlLoader.Load(this);
        SizeChanged += (_, _) => UpdateColumnWidths();
        UpdateColumnWidths();
    }

    private void UpdateColumnWidths()
    {
        var root = this.FindControl<Grid>("RootGrid");
        var toolbar = this.FindControl<Grid>("DetailToolbarGrid");
        var actions = this.FindControl<WrapPanel>("DetailActionsPanel");
        var tabs = this.FindControl<StackPanel>("DetailTabsPanel");
        if (root is null) return;

        var width = Bounds.Width > 0 ? Bounds.Width : 1440;
        var leftWidth = width < 860 ? 240 : width < 1150 ? 300 : 360;
        root.ColumnDefinitions[0].Width = new GridLength(leftWidth);

        if (toolbar is null || actions is null || tabs is null) return;
        var detailInner = width - leftWidth - 16 - 40 - 8;
        var compact = detailInner < 480;
        if (compact == _compactToolbar) return;
        _compactToolbar = compact;

        if (compact)
        {
            toolbar.ColumnDefinitions = ColumnDefinitions.Parse("*");
            toolbar.RowDefinitions = RowDefinitions.Parse("Auto,Auto");
            Grid.SetColumn(tabs, 0);
            Grid.SetRow(tabs, 0);
            Grid.SetColumn(actions, 0);
            Grid.SetRow(actions, 1);
            actions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            actions.Margin = new Thickness(0, 8, 0, 0);
        }
        else
        {
            toolbar.ColumnDefinitions = ColumnDefinitions.Parse("*,Auto");
            toolbar.RowDefinitions = RowDefinitions.Parse("Auto");
            Grid.SetColumn(tabs, 0);
            Grid.SetRow(tabs, 0);
            Grid.SetColumn(actions, 1);
            Grid.SetRow(actions, 0);
            actions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            actions.Margin = new Thickness(0);
        }
    }
}
