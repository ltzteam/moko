using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Domain;

namespace Moko.Desktop.ViewModels;

public sealed partial class AssetItemViewModel : ViewModelBase
{
    public AssetItemViewModel(LocalAsset asset, int position, Func<Guid, int, Task> move, Func<Guid, Task> remove)
    {
        Asset = asset;
        _position = position;
        MoveLeftCommand = new AsyncRelayCommand(() => move(asset.Id, Position - 1));
        MoveRightCommand = new AsyncRelayCommand(() => move(asset.Id, Position + 1));
        RemoveCommand = new AsyncRelayCommand(() => remove(asset.Id));
        try { Image = new Bitmap(asset.Path); } catch { }
    }

    public LocalAsset Asset { get; }
    [ObservableProperty] private int _position;
    public string Name => Asset.OriginalName;
    public string PositionText => $"图片 {Position + 1}";
    partial void OnPositionChanged(int value) => OnPropertyChanged(nameof(PositionText));
    public Bitmap? Image { get; }
    public AsyncRelayCommand MoveLeftCommand { get; }
    public AsyncRelayCommand MoveRightCommand { get; }
    public AsyncRelayCommand RemoveCommand { get; }
}

public sealed record MessageItemViewModel(Guid Id, string Content, bool IsUser, string RoleLabel, string Status);

public sealed record SessionItemViewModel(CreativeSessionSummary Summary, AsyncRelayCommand OpenCommand)
{
    public Guid Id => Summary.Id;
    public string Title => Summary.Title;
    public string Kind => Summary.Kind;
    public string UpdatedAt => Summary.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");
}
