using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace Moko.Desktop.ViewModels;

public interface IUserInteractions
{
    Task<bool> ConfirmAsync(string title, string message, string confirmLabel);
    Task<IReadOnlyList<string>> PickImagesAsync();
    Task<IReadOnlyList<string>> PickVideosAsync() => PickImagesAsync();
    Task<IReadOnlyList<string>> PickChatMediaAsync() => PickImagesAsync();
    Task<IReadOnlyList<string>> PickDocumentsAsync();
}

public sealed class AvaloniaUserInteractions(Window owner) : IUserInteractions
{
    public async Task<bool> ConfirmAsync(string title, string message, string confirmLabel)
    {
        var dialog = new ConfirmWindow(title, message, confirmLabel);
        return await dialog.ShowDialog<bool>(owner);
    }

    public async Task<IReadOnlyList<string>> PickImagesAsync() => await PickAsync("选择图片", [new FilePickerFileType("图片") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp"] }]);

    public async Task<IReadOnlyList<string>> PickVideosAsync() => await PickAsync("选择视频", [new FilePickerFileType("视频") { Patterns = ["*.mp4", "*.mov"] }]);

    public async Task<IReadOnlyList<string>> PickChatMediaAsync() => await PickAsync("选择图片或视频", [new FilePickerFileType("图片 / 视频") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp", "*.mp4", "*.mov"] }]);

    public async Task<IReadOnlyList<string>> PickDocumentsAsync() => await PickAsync("选择参考文档", [new FilePickerFileType("Markdown / 文本") { Patterns = ["*.md", "*.txt"] }]);

    private async Task<IReadOnlyList<string>> PickAsync(string title, IReadOnlyList<FilePickerFileType> types)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true, FileTypeFilter = types });
        return files.Select(file => file.Path.LocalPath).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
    }
}

internal sealed class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string message, string confirmLabel)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var confirm = new Button { Content = confirmLabel, Classes = { "primary" }, MinWidth = 112 };
        var cancel = new Button { Content = "取消", MinWidth = 88 };
        confirm.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(24),
            Spacing = 18,
            Children =
            {
                new TextBlock { Text = title, FontSize = 20, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap, LineHeight = 23 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, confirm },
                },
            },
        };
    }
}
