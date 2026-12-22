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
        var root = this.FindControl<Grid>("RootGrid");
        if (root is null) return;
        var width = Bounds.Width > 0 ? Bounds.Width : 1440;
        var leftWidth = width < 860 ? 220 : width < 1150 ? 290 : 360;
        root.ColumnDefinitions[0].Width = new GridLength(leftWidth);
    }
}
