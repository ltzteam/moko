using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Moko.Desktop.Views;

public partial class ConversationView : UserControl
{
    public ConversationView() => AvaloniaXamlLoader.Load(this);
}
