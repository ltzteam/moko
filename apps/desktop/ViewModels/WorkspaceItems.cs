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

public sealed partial class MessageItemViewModel : ViewModelBase
{
    private readonly Func<Task>? _retry;

    public MessageItemViewModel(Guid id, string content, bool isUser, string roleLabel, string status, Func<Task>? retry = null)
    {
        Id = id;
        _content = content;
        IsUser = isUser;
        RoleLabel = roleLabel;
        _status = status;
        _retry = retry;
        RetryCommand = new AsyncRelayCommand(async () => { if (_retry is not null) await _retry(); }, () => CanRetry);
    }

    public Guid Id { get; }
    public bool IsUser { get; }
    public string RoleLabel { get; }
    [ObservableProperty] private string _content;
    [ObservableProperty] private string _status;

    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);
    public bool HasContent => Content.Length > 0;
    public bool CanRetry => _retry is not null && Status is "失败" or "已停止";
    public IAsyncRelayCommand RetryCommand { get; }

    partial void OnContentChanged(string value) => OnPropertyChanged(nameof(HasContent));

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(CanRetry));
        RetryCommand.NotifyCanExecuteChanged();
    }
}

public sealed record SessionItemViewModel(CreativeSessionSummary Summary, AsyncRelayCommand OpenCommand)
{
    public Guid Id => Summary.Id;
    public string Title => Summary.Title;
    public string Kind => Summary.Kind;
    public string UpdatedAt => Summary.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");
}
