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
    }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _topicsText = "";
    [ObservableProperty] private string _targetName;
    [ObservableProperty] private string _status = "请检查当前 Chrome 和小红书登录账号。";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _targetConfirmed;
    [ObservableProperty] private bool _submitted;
    [ObservableProperty] private Bitmap? _cover;
    [ObservableProperty] private IReadOnlyList<string> _issues = [];
    [ObservableProperty] private bool _canConfirm;

    public int ImageCount { get; }
    public Guid ConfirmationId => _confirmation.Id;
    public event Action? Closed;

    [RelayCommand]
    private async Task CheckTargetAsync()
    {
        if (Busy) return;
        Busy = true;
        Error = "";
        try
        {
            _confirmation = await _publish.CheckTargetAsync(_confirmation.Id, CancellationToken.None);
            TargetName = _confirmation.Target.DisplayName;
            TargetConfirmed = _confirmation.Target.IsConfirmed;
            Status = TargetConfirmed ? "目标已确认，发布后结果以小红书页面为准。" : "尚未确认发布目标";
        }
        catch (Exception error)
        {
            TargetConfirmed = false;
            Error = error.Message;
        }
        finally
        {
            Busy = false;
            UpdateCanConfirm();
        }
    }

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
        if (Busy && !Submitted) return;
        _publish.Cancel(_confirmation.Id);
        Closed?.Invoke();
    }

    public void OnPublishCompleted(PublishTask task)
    {
        if (task.DraftId != _draft.Id) return;
        Busy = false;
        Submitted = task.Status == PublishRunStatus.Submitted;
        Status = task.Status switch
        {
            PublishRunStatus.Submitted => "已提交到小红书，审核结果以平台为准。",
            PublishRunStatus.NeedsHuman => "需要人工核对：最终提交可能已发生，请勿直接重试。",
            PublishRunStatus.Cancelled => "本次发布已取消。",
            _ => "发布未完成，可以检查原因后重新发起。",
        };
        if (!string.IsNullOrWhiteSpace(task.Message)) Error = task.Message;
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

    private void UpdateCanConfirm() => CanConfirm = TargetConfirmed && !Busy && !Submitted && Issues.Count == 0;
}
