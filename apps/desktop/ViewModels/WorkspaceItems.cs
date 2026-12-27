using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Domain;

namespace Moko.Desktop.ViewModels;

public sealed partial class SyncTargetItemViewModel : ViewModelBase
{
    public SyncTargetItemViewModel(Guid draftId, string platformId, string platformLabel, string summaryText, bool hasIndependentEdits, string selectedChoice)
    {
        DraftId = draftId;
        PlatformId = platformId;
        PlatformLabel = platformLabel;
        SummaryText = summaryText;
        HasIndependentEdits = hasIndependentEdits;
        _selectedChoice = selectedChoice;
    }

    public Guid DraftId { get; }
    public string PlatformId { get; }
    public string PlatformLabel { get; }
    public string SummaryText { get; }
    public bool HasIndependentEdits { get; }
    public string IndependentEditWarning => HasIndependentEdits ? "该版本有独立修改，覆盖前请确认" : "";
    [ObservableProperty] private string _selectedChoice;
}

public sealed partial class VariantTabItemViewModel : ViewModelBase
{
    public VariantTabItemViewModel(Guid draftId, string platformId, string label, string statusText, bool isSelected)
    {
        DraftId = draftId;
        PlatformId = platformId;
        Label = label;
        _statusText = statusText;
        _isSelected = isSelected;
    }

    public Guid DraftId { get; }
    public string PlatformId { get; }
    public string Label { get; }
    [ObservableProperty] private string _statusText;
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class AssetItemViewModel : ViewModelBase
{
    public AssetItemViewModel(LocalAsset asset, int position, Func<Guid, int, Task> move, Func<Guid, Task> remove)
    {
        Asset = asset;
        _position = position;
        MoveLeftCommand = new AsyncRelayCommand(() => move(asset.Id, Position - 1));
        MoveRightCommand = new AsyncRelayCommand(() => move(asset.Id, Position + 1));
        RemoveCommand = new AsyncRelayCommand(() => remove(asset.Id));
        if (!IsVideo)
        {
            try { Image = new Bitmap(asset.Path); } catch { }
        }
    }

    public LocalAsset Asset { get; }
    public bool IsVideo => CreativeWorkspaceViewModel.IsVideoAsset(Asset);
    [ObservableProperty] private int _position;
    public string Name => Asset.OriginalName;
    public string PositionText => IsVideo ? "视频" : $"图片 {Position + 1}";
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
    [ObservableProperty] private string _attachmentText = "";

    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);
    public bool HasContent => Content.Length > 0;
    public bool IsStreaming => Status == "生成中";
    public bool HasAttachmentText => !string.IsNullOrWhiteSpace(AttachmentText);
    public bool CanRetry => _retry is not null && Status is "失败" or "已停止";
    public IAsyncRelayCommand RetryCommand { get; }

    partial void OnContentChanged(string value) => OnPropertyChanged(nameof(HasContent));

    partial void OnAttachmentTextChanged(string value) => OnPropertyChanged(nameof(HasAttachmentText));

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsStreaming));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(CanRetry));
        RetryCommand.NotifyCanExecuteChanged();
    }
}

public sealed partial class SessionItemViewModel : ViewModelBase
{
    private readonly Action<SessionItemViewModel, string> _rename;
    private readonly Func<SessionItemViewModel, Task> _archive;
    private readonly Func<SessionItemViewModel, Task> _restore;
    private readonly Func<SessionItemViewModel, Task>? _delete;
    private CreativeSessionSummary _summary;

    public SessionItemViewModel(
        CreativeSessionSummary summary,
        AsyncRelayCommand openCommand,
        Action<SessionItemViewModel, string> rename,
        Func<SessionItemViewModel, Task> archive,
        Func<SessionItemViewModel, Task> restore,
        Func<SessionItemViewModel, Task>? delete = null)
    {
        _summary = summary;
        _rename = rename;
        _archive = archive;
        _restore = restore;
        _delete = delete;
        _title = summary.Title;
        _renameText = summary.Title;
        OpenCommand = openCommand;
        ArchiveCommand = new AsyncRelayCommand(() => _archive(this));
        RestoreCommand = new AsyncRelayCommand(() => _restore(this));
        DeleteCommand = new AsyncRelayCommand(() => _delete?.Invoke(this) ?? Task.CompletedTask);
        StartRenameCommand = new RelayCommand(() => { RenameText = Title; IsEditing = true; });
        CancelRenameCommand = new RelayCommand(() => { RenameText = Title; IsEditing = false; });
        CommitRenameCommand = new RelayCommand(() => _rename(this, RenameText));
    }

    public AsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand ArchiveCommand { get; }
    public IAsyncRelayCommand RestoreCommand { get; }
    public IAsyncRelayCommand DeleteCommand { get; }
    public IRelayCommand StartRenameCommand { get; }
    public IRelayCommand CancelRenameCommand { get; }
    public IRelayCommand CommitRenameCommand { get; }

    [ObservableProperty] private string _title;
    [ObservableProperty] private string _renameText;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isEditing;

    public Guid Id => _summary.Id;
    public bool IsArchived => _summary.IsArchived;
    public string Kind => _summary.Kind;
    public string PlatformTag => _summary.PlatformId switch
    {
        PlatformIds.Twitter => "Twitter",
        PlatformIds.Xiaohongshu => "小红书",
        _ => "",
    };
    public bool HasPlatformBadge => _summary.DraftStatus is not null && PlatformTag.Length > 0;
    public string UpdatedAt
    {
        get
        {
            var local = _summary.UpdatedAt.ToLocalTime();
            return local.Date == DateTimeOffset.Now.Date ? local.ToString("HH:mm") : local.ToString("MM-dd");
        }
    }

    public string Subtitle
    {
        get
        {
            var preview = _summary.Preview;
            if (string.IsNullOrWhiteSpace(preview) || string.Equals(preview.Trim(), Title.Trim(), StringComparison.Ordinal))
                return _summary.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            return preview;
        }
    }

    public bool IsSubmittedStatus => _summary.DraftStatus == DraftStatus.Submitted;
    public bool IsAttentionStatus => _summary.DraftStatus == DraftStatus.NeedsHuman;
    public bool IsPublishingStatus => _summary.DraftStatus == DraftStatus.Publishing;
    public bool IsDraftBadge => _summary.DraftStatus == DraftStatus.Draft;
    public bool IsPlainChat => _summary.DraftStatus is null;

    public void UpdateSummary(CreativeSessionSummary summary)
    {
        _summary = summary;
        if (!IsEditing) Title = summary.Title;
        OnPropertyChanged(nameof(IsArchived));
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(PlatformTag));
        OnPropertyChanged(nameof(HasPlatformBadge));
        OnPropertyChanged(nameof(UpdatedAt));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsSubmittedStatus));
        OnPropertyChanged(nameof(IsAttentionStatus));
        OnPropertyChanged(nameof(IsPublishingStatus));
        OnPropertyChanged(nameof(IsDraftBadge));
        OnPropertyChanged(nameof(IsPlainChat));
    }

    partial void OnIsEditingChanged(bool value) => OnPropertyChanged(nameof(Subtitle));
}

public sealed class PendingAttachmentItemViewModel : ViewModelBase
{
    public PendingAttachmentItemViewModel(Guid key, string name, Bitmap? thumbnail, bool isImage, Action<PendingAttachmentItemViewModel> remove, bool isVideo = false)
    {
        Key = key;
        Name = name;
        Thumbnail = thumbnail;
        IsImage = isImage;
        IsVideo = isVideo;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public Guid Key { get; }
    public string Name { get; }
    public Bitmap? Thumbnail { get; }
    public bool IsImage { get; }
    public bool IsVideo { get; }
    public string BadgeText => IsVideo ? "视频" : "文";
    public bool IsDocument => !IsImage && !IsVideo;
    public IRelayCommand RemoveCommand { get; }
}
