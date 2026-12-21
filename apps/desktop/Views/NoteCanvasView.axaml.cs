using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Moko.Desktop.Views;

public partial class NoteCanvasView : UserControl
{
    public NoteCanvasView() => AvaloniaXamlLoader.Load(this);
}
