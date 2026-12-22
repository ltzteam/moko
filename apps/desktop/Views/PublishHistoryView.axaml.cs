using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Moko.Desktop.Views;

public partial class PublishHistoryView : UserControl
{
    public PublishHistoryView()
    {
        AvaloniaXamlLoader.Load(this);
        SizeChanged += (_, _) => UpdateColumnWidths();
        UpdateColumnWidths();
    }

    private void UpdateColumnWidths()
    {
        var grid = this.FindControl<Grid>("RootGrid");
        if (grid is null) return;
        var column = grid.ColumnDefinitions[0];
        column.Width = new GridLength(Bounds.Width > 0 && Bounds.Width < 1050 ? 300 : 360);
    }
}
