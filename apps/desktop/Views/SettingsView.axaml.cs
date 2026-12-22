using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using Avalonia.Interactivity;

namespace Moko.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => AvaloniaXamlLoader.Load(this);

    private void RevealKey_Changed(object? sender, RoutedEventArgs e)
    {
        var input = this.FindControl<TextBox>("ApiKeyInput");
        var toggle = this.FindControl<ToggleButton>("RevealKeyToggle");
        if (input is null || toggle is null) return;
        var reveal = toggle.IsChecked == true;
        input.PasswordChar = reveal ? '\0' : '•';
        toggle.Content = reveal ? "隐藏" : "显示";
    }
}
