using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;

namespace Moko.Desktop.ViewModels;

public sealed partial class PublishNodeViewModel : ViewModelBase
{
    private readonly PublishService _publish;
    private readonly IMokoStore _store;
    private readonly CreationDraft _draft;
    private PublishConfirmation _confirmation;

    public PublishNodeViewModel(PublishService publish, IMokoStore store, CreationDraft draft, PublishConfirmation confirmation)
    {
        _publish = publish;
        _store = store;
        _draft = draft;
        _confirmation = confirmation;
        Title = string.IsNullOrWhiteSpace(confirmation.Snapshot.Title) ? "未填写标题" : confirmation.Snapshot.Title;
        ImageCount = confirmation.Snapshot.AssetIds.Count;
        TopicsText = confirmation.Snapshot.Topics.Count == 0 ? "无话题" : string.Join(" · ", confirmation.Snapshot.Topics.Select(topic => "#" + topic));
        TargetName = confirmation.Target.DisplayName;
        var assets = store.GetAssets(confirmation.Snapshot.AssetIds.Take(1));
        if (assets.Count > 0)
        {
            try { Cover = new Bitmap(assets[0].Path); } catch { }
        }
        ValidateContent();
        if (Issues.Count > 0) Status = "请先修复以上问题后再确认发布。";
    }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _topicsText = "";
    [ObservableProperty] private string _targetName;
    [ObservableProperty] private string _status = "确认后将使用当前 Chrome 中已登录的小红书账号发布。";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _submitted;
    [ObservableProperty] private Bitmap? _cover;
    [ObservableProperty] private IReadOnlyList<string> _issues = [];
    [ObservableProperty] private bool _canConfirm;

    public bool CanClose => !Busy;
    public bool HasIssues => Issues.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool HasStandaloneError => HasError && !HasIssues;

    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanClose));
        UpdateCanConfirm();
    }
    partial void OnIssuesChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasIssues));
        UpdateCanConfirm();
    }
    partial void OnErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasStandaloneError));
    }

    public int ImageCount { get; }
    public Guid ConfirmationId => _confirmation.Id;
    public event Action? Closed;

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (!CanConfirm || Busy) return;
        Busy = true;
        Error = "";
        try
        {
            await _publish.ConfirmAsync(_confirmation.Id);
            Status = "已确认，正在激活 Chrome 并准备内容…";
        }
        catch (Exception error)
        {
            Error = error.Message;
            Busy = false;
        }
        UpdateCanConfirm();
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!CanClose) return;
        _publish.Cancel(_confirmation.Id);
        Closed?.Invoke();
    }

    public void OnPublishCompleted(PublishTask task)
    {
        if (task.DraftId != _draft.Id) return;
        Busy = false;
        Submitted = task.Status is PublishRunStatus.Submitted or PublishRunStatus.RecordFailed;
        Status = task.Status switch
        {
            PublishRunStatus.Submitted => "已提交到小红书，审核结果以平台为准。",
            PublishRunStatus.RecordFailed => "平台已确认发布，但本地归档失败，请勿重复发布。",
            PublishRunStatus.NeedsHuman => "本次发布未完成，可核对当前页面后继续发布。",
            PublishRunStatus.Cancelled => "本次发布已取消，可以继续编辑或重新发布。",
            _ => "发布未完成，可以检查原因后继续发布。",
        };
        if (!string.IsNullOrWhiteSpace(task.Message)) Error = task.Message;
        if (!Submitted)
        {
            _confirmation = _publish.Prepare(_draft.Id, _draft.Revision);
            ValidateContent();
        }
        UpdateCanConfirm();
    }

    private void ValidateContent()
    {
        var assets = _store.GetAssets(_confirmation.Snapshot.AssetIds);
        var publishDraft = new PublishDraft(
            _draft.Id.ToString(), _draft.PlatformId, _draft.CreationRevision, _confirmation.DraftRevision,
            _confirmation.Snapshot.Title, _confirmation.Snapshot.Body, assets.Select(asset => asset.Path).ToArray(), _confirmation.Snapshot.Topics, []);
        Issues = new XiaohongshuAdapter().Validate(publishDraft).Select(issue => issue.Message).Distinct().ToArray();
        UpdateCanConfirm();
    }

    private void UpdateCanConfirm()
    {
        CanConfirm = !Busy && !Submitted && Issues.Count == 0;
        OnPropertyChanged(nameof(CanClose));
    }
}
