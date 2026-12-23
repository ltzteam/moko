using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls.Shapes;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Moko.Desktop.Controls;

public sealed class IconView : Avalonia.Controls.Decorator
{
    private static readonly Dictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["trash"] = "M3 6h18 M8 6V4h8v2 M6 6l1 14h10l1-14 M10 11v6 M14 11v6",
        ["close"] = "M18 6L6 18 M6 6l12 12",
        ["more"] = "M6 12h.01 M12 12h.01 M18 12h.01",
        ["sparkle"] = "M12 3l1.9 5.1L19 10l-5.1 1.9L12 17l-1.9-5.1L5 10l5.1-1.9L12 3z M19 15l.9 2.1L22 18l-2.1.9L19 21l-.9-2.1L16 18l2.1-.9L19 15z",
        ["chat"] = "M21 11.5a8.38 8.38 0 0 1-.9 3.8 8.5 8.5 0 0 1-7.6 4.7 8.38 8.38 0 0 1-3.8-.9L3 21l1.9-5.7a8.38 8.38 0 0 1-.9-3.8 8.5 8.5 0 0 1 4.7-7.6 8.38 8.38 0 0 1 3.8-.9h.5a8.48 8.48 0 0 1 8 8v.5z",
        ["publish"] = "M22 2L11 13 M22 2l-7 20-4-9-9-4 20-7z",
        ["settings"] = "M12 15.5a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7z M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06A1.65 1.65 0 0 0 4.68 15a1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06A1.65 1.65 0 0 0 9 4.68a1.65 1.65 0 0 0 1-1.51V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06A1.65 1.65 0 0 0 19.4 9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 1 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z",
        ["image"] = "M19 3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V5a2 2 0 0 0-2-2z M8.5 10a1.5 1.5 0 1 0 0-3 1.5 1.5 0 0 0 0 3z M21 15l-5-5L5 21",
        ["file"] = "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z M14 2v6h6 M16 13H8 M16 17H8 M10 9H8",
        ["chevron-left"] = "M15 18l-6-6 6-6",
        ["chevron-right"] = "M9 18l6-6-6-6",
        ["undo"] = "M3 7v6h6 M3.5 13a9 9 0 1 0 2.1-5.7L3 10",
        ["plus"] = "M12 5v14 M5 12h14",
        ["check"] = "M20 6L9 17l-5-5",
        ["copy"] = "M8 17H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2v3 M10 9h9a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2h-9a2 2 0 0 1-2-2v-9a2 2 0 0 1 2-2z",
        ["folder"] = "M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z",
        ["browser"] = "M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20z M2 12h20 M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z",
    };

    public static readonly StyledProperty<string> IconNameProperty = AvaloniaProperty.Register<IconView, string>(nameof(IconName), "sparkle");
    public static readonly StyledProperty<IBrush?> IconBrushProperty = AvaloniaProperty.Register<IconView, IBrush?>(nameof(IconBrush));

    private readonly Avalonia.Controls.Shapes.Path _path;

    public string IconName
    {
        get => GetValue(IconNameProperty);
        set => SetValue(IconNameProperty, value);
    }

    public IBrush? IconBrush
    {
        get => GetValue(IconBrushProperty);
        set => SetValue(IconBrushProperty, value);
    }

    static IconView()
    {
        IconBrushProperty.Changed.AddClassHandler<IconView>((view, _) => view.ApplyBrush());
        WidthProperty.OverrideDefaultValue<IconView>(16.0);
        HeightProperty.OverrideDefaultValue<IconView>(16.0);
    }

    public IconView()
    {
        // 固定 24×24 逻辑网格 + 不做按外框归一化的缩放，保证不同图标同尺寸下视觉大小与线宽一致。
        _path = new Avalonia.Controls.Shapes.Path
        {
            Width = 24,
            Height = 24,
            Stretch = Stretch.None,
            StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };
        var viewbox = new Avalonia.Controls.Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = _path,
        };
        Child = viewbox;
        this.Bind(IconBrushProperty, new DynamicResourceExtension("SecondaryBrush"));
        UpdateData();
        ApplyBrush();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IconNameProperty) UpdateData();
    }

    private void UpdateData() => _path.Data = Geometry.Parse(Paths.TryGetValue(IconName ?? "", out var path) ? path : Paths["sparkle"]);

    private void ApplyBrush() => _path.Stroke = IconBrush;
}
