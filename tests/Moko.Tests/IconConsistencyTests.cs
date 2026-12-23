using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Desktop.Controls;
using Xunit;
using Path = Avalonia.Controls.Shapes.Path;

namespace Moko.Tests;

public sealed class IconConsistencyTests
{
    [AvaloniaFact]
    public void Chevron_and_close_share_uniform_coordinate_box_and_stroke_weight()
    {
        var names = new[] { "chevron-left", "chevron-right", "close" };
        var icons = names.Select(n => new IconView { IconName = n, Width = 16, Height = 16 }).Cast<Control>().ToArray();
        var window = new Window { Content = new StackPanel { Children = { icons[0], icons[1], icons[2] } } };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        foreach (var icon in icons.OfType<IconView>())
        {
            var innerPaths = icon.GetVisualDescendants().OfType<Path>().ToArray();
            Assert.NotEmpty(innerPaths);
            var p = innerPaths[0];
            Assert.Equal(Stretch.None, p.Stretch);
            Assert.Equal(24, p.Width);
            Assert.Equal(24, p.Height);
            Assert.Equal(1.8, p.StrokeThickness);
        }

        var viewboxes = icons.SelectMany(i => i.GetVisualDescendants().OfType<Avalonia.Controls.Viewbox>()).ToArray();
        Assert.Equal(3, viewboxes.Length);
        Assert.All(viewboxes, v => Assert.Equal(viewboxes[0].Bounds.Size, v.Bounds.Size));
        window.Close();
    }
}
