using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed partial class PublishNodeViewModel : ViewModelBase
{
    private readonly PublishService _publish;
    private readonly IMokoStore _store;
    private readonly CreationDraft _draft;
    private PublishConfirmation _confirmation;
    private CancellationTokenSource? _targetCheckCancellation;

    public PublishNodeViewModel(PublishService publish, IMokoStore store, CreationDraft draft, PublishConfirmation confirmation)
    {
        _publish = publish;
        _store = store;
        _draft = draft;
        _confirmation = confirmation;
        _targetName = confirmation.Target.DisplayName;
        _targetConfirmed = confirmation.Target.IsConfirmed;
        PlatformShortName = PlatformIds.ShortName(draft.PlatformId);
        IsTwitter = draft.PlatformId == PlatformIds.Twitter;
        Title = string.IsNullOrWhiteSpace(confirmation.Snapshot.Title)
            ? IsTwitter ? "无标题推文" : "未填写标题"
            : confirmation.Snapshot.Title;
        BodyPreview = confirmation.Snapshot.Body.Length <= 180
            ? confirmation.Snapshot.Body
            : confirmation.Snapshot.Body[..180] + "…";
        HasBodyPreview = !string.IsNullOrWhiteSpace(BodyPreview);
        ImageCount = confirmation.Snapshot.AssetIds.Count;
        TopicsText = confirmation.Snapshot.Topics.Count == 0 ? "无话题" : string.Join(" · ", confirmation.Snapshot.Topics.Select(topic => "#" + topic));
        var assets = store.GetAssets(confirmation.Snapshot.AssetIds.Take(1));
        if (assets.Count > 0)
        {
            try { Cover = new Bitmap(assets[0].Path); } catch { }
        }
        HasCover = Cover is not null;
        ValidateContent();
        TargetStatusText = TargetStatusTextForCurrentState();
        Status = Issues.Count > 0 ? "请先修复以上问题后再确认发布。" : TargetStatusText;
    }

    public string PlatformShortName { get; }
    public bool IsTwitter { get; }
    public string DialogTitle => IsTwitter ? "发布到 Twitter？" : "发布到小红书？";
    public string BodyPreview { get; }
    public bool HasBodyPreview { get; }
    public bool HasCover { get; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _topicsText = "";
    [ObservableProperty] private string _targetName = "当前 Chrome";
    [ObservableProperty] private string _targetStatusText = "";
    [ObservableProperty] private string _status = "确认后将使用当前 Chrome 中已登录的小红书账号发布。";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _targetCheckError = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _submitted;
    [ObservableProperty] private bool _checkingTarget;
    [ObservableProperty] private bool _targetConfirmed;
    [ObservableProperty] private Bitmap? _cover;
    [ObservableProperty] private IReadOnlyList<string> _issues = [];
    [ObservableProperty] private bool _canConfirm;

    public bool CanClose => !Busy;
    public bool CanCheckTarget => !Busy && !CheckingTarget && !Submitted;
    public bool HasIssues => Issues.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool HasStandaloneError => HasError && !HasIssues && !Submitted;
    public bool HasPreflightError => !string.IsNullOrWhiteSpace(TargetCheckError);
    public string CheckTargetButtonText => CheckingTarget ? "正在核对…" : TargetConfirmed ? "重新核对账号" : "连接 Chrome 并核对账号";
    public string TargetHintText => TargetConfirmed
        ? "账号已与当前草稿快照绑定；如更换了浏览器账号，请重新核对。"
        : IsTwitter
            ? "核对时会激活 Chrome 并打开 Twitter 首页，只读取当前登录账号，不会写入帖子内容。"
            : "核对时会激活 Chrome 并打开小红书创作页，不会写入草稿内容。";

    public int ImageCount { get; }
    public Guid ConfirmationId => _confirmation.Id;
    public event Action? Closed;
    public event Action? SettingsRequested;

    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanClose));
        OnPropertyChanged(nameof(CanCheckTarget));
        UpdateCanConfirm();
    }
    partial void OnCheckingTargetChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCheckTarget));
        OnPropertyChanged(nameof(CheckTargetButtonText));
        UpdateCanConfirm();
    }
    partial void OnTargetConfirmedChanged(bool value)
    {
        OnPropertyChanged(nameof(TargetStatusText));
        OnPropertyChanged(nameof(TargetHintText));
        OnPropertyChanged(nameof(CheckTargetButtonText));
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
    partial void OnTargetCheckErrorChanged(string value) => OnPropertyChanged(nameof(HasPreflightError));


    private string TargetStatusTextForCurrentState() => TargetConfirmed
        ? $"已核对发布账号：{_confirmation.Target.DisplayName}"
        : IsTwitter ? "尚未核对当前 Chrome 实际登录的 Twitter 账号" : "尚未核对当前 Chrome 实际登录的小红书账号";

    [RelayCommand]
    private async Task CheckTargetAsync()
    {
        if (!CanCheckTarget) return;
        _targetCheckCancellation?.Cancel();
        _targetCheckCancellation?.Dispose();
        _targetCheckCancellation = new CancellationTokenSource();
        var token = _targetCheckCancellation.Token;
        EnsureCurrentConfirmationBeforeCheck();
        if (!CanCheckTarget) return;
        CheckingTarget = true;
        TargetCheckError = "";
        Status = $"正在连接 Chrome 并读取已登录的{PlatformShortName}账号…";
        try
        {
            var updated = await _publish.CheckTargetAsync(_confirmation.Id, token);
            _confirmation = updated;
            TargetName = updated.Target.DisplayName;
            TargetConfirmed = updated.Target.IsConfirmed;
            TargetStatusText = TargetStatusTextForCurrentState();
            Status = TargetConfirmed
                ? $"发布目标已锁定为账号 {updated.Target.DisplayName}，确认后将以此账号发布。"
                : "预检返回了未确认的目标，请重试。";
            if (!TargetConfirmed) TargetCheckError = $"未能识别当前登录的{PlatformShortName}账号，请确认已在浏览器中登录后重新核对。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Closed while checking; do not overwrite modal state.
        }
        catch (Exception error)
        {
            _confirmation = _store.GetPublishConfirmation(_confirmation.Id) ?? _confirmation;
            TargetConfirmed = false;
            TargetName = _confirmation.Target.IsConfirmed ? _confirmation.Target.DisplayName : "当前 Chrome";
            TargetCheckError = error.Message;
            RecoverStaleConfirmationIfNeeded(error);
            TargetStatusText = TargetStatusTextForCurrentState();
            Status = "发布目标尚未核对成功。修复浏览器连接或登录状态后重新点击核对。";
        }
        finally
        {
            CheckingTarget = false;
            UpdateCanConfirm();
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        SettingsRequested?.Invoke();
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
            RecoverStaleConfirmationIfNeeded(error);
        }
        UpdateCanConfirm();
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!CanClose) return;
        _targetCheckCancellation?.Cancel();
        DiscardPendingConfirmation();
        Closed?.Invoke();
    }

    public void DisposeNodeResources()
    {
        _targetCheckCancellation?.Cancel();
        _targetCheckCancellation?.Dispose();
        _targetCheckCancellation = null;
    }

    public void DiscardPendingConfirmation()
    {
        if (Busy || Submitted) return;
        try { _publish.Cancel(_confirmation.Id); } catch (PublishConfirmationException) { }
    }

    public void OnPublishCompleted(PublishTask task)
    {
        if (task.DraftId != _draft.Id) return;
        Busy = false;
        Submitted = task.Status is PublishRunStatus.Submitted or PublishRunStatus.RecordFailed;
        Status = task.Status switch
        {
            PublishRunStatus.Submitted => IsTwitter ? "已发布到 Twitter。" : "已提交到小红书，审核结果以平台为准。",
            PublishRunStatus.RecordFailed => "平台已确认发布，但本地归档失败，请勿重复发布。",
            PublishRunStatus.NeedsHuman => "本次发布未完成，可核对当前页面后继续发布。",
            PublishRunStatus.Cancelled => "本次发布已取消，可以继续编辑或重新发布。",
            _ => "发布未完成，可以检查原因后继续发布。",
        };
        Error = task.Message ?? "";
        if (!Submitted)
        {
            _confirmation = _publish.Prepare(_draft.Id, _draft.Revision);
            TargetConfirmed = _confirmation.Target.IsConfirmed;
            TargetName = _confirmation.Target.DisplayName;
            TargetStatusText = TargetStatusTextForCurrentState();
        }
        UpdateCanConfirm();
    }

    private void EnsureCurrentConfirmationBeforeCheck()
    {
        var currentDraft = _store.GetDraft(_draft.Id);
        var latestConfirmation = _store.GetPublishConfirmation(_confirmation.Id);
        if (currentDraft is not null && currentDraft.Status == DraftStatus.Draft
            && latestConfirmation?.Status == PublishConfirmationStatus.Pending
            && latestConfirmation.DraftRevision == currentDraft.Revision) return;

        if (!TryRefreshConfirmationSnapshot())
            TargetCheckError = "当前草稿已锁定或不存在，请关闭弹窗查看最新状态。";
        else
            TargetCheckError = "草稿已更新，已加载最新快照继续核对。";
    }

    private void RecoverStaleConfirmationIfNeeded(Exception error)
    {
        var currentDraft = _store.GetDraft(_draft.Id);
        var latestConfirmation = _store.GetPublishConfirmation(_confirmation.Id);
        var isStale = currentDraft is null
            || _confirmation.DraftRevision != currentDraft.Revision
            || latestConfirmation?.Status != PublishConfirmationStatus.Pending;
        if (!isStale) return;

        if (!TryRefreshConfirmationSnapshot())
        {
            TargetConfirmed = false;
            Status = "当前草稿状态已锁定，无法继续本次确认，请关闭弹窗查看最新状态。";
        }
        else
        {
            TargetCheckError = "草稿或发布快照已更新，已加载最新快照，请确认后继续核对。";
            Status = "草稿或确认单已变化，已加载最新快照，请重新核对。";
        }
        UpdateCanConfirm();
    }

    private bool TryRefreshConfirmationSnapshot()
    {
        var currentDraft = _store.GetDraft(_draft.Id);
        if (currentDraft is not { Status: DraftStatus.Draft }) { TargetConfirmed = false; UpdateCanConfirm(); return false; }
        try
        {
            _confirmation = _publish.Prepare(_draft.Id, currentDraft.Revision);
            TargetName = _confirmation.Target.DisplayName;
            TargetConfirmed = _confirmation.Target.IsConfirmed;
            ValidateContent();
            TargetStatusText = TargetStatusTextForCurrentState();
            return true;
        }
        catch (Exception prepareError)
        {
            TargetConfirmed = false;
            Status = "发布状态已变化，请关闭弹窗后重新打开发布前检查。" + prepareError.Message;
            UpdateCanConfirm();
            return false;
        }
    }

    private void ValidateContent()
    {
        var assets = _store.GetAssets(_confirmation.Snapshot.AssetIds);
        var publishDraft = new PublishDraft(
            _draft.Id.ToString(), _draft.PlatformId, _draft.CreationRevision, _confirmation.DraftRevision,
            _confirmation.Snapshot.Title, _confirmation.Snapshot.Body, assets.Select(asset => asset.Path).ToArray(), _confirmation.Snapshot.Topics, []);
        Issues = PlatformCatalog.CreateAdapter(_draft.PlatformId).Validate(publishDraft).Select(issue => issue.Message).Distinct().ToArray();
        UpdateCanConfirm();
    }

    private void UpdateCanConfirm()
    {
        CanConfirm = !Busy && !CheckingTarget && !Submitted && Issues.Count == 0 && TargetConfirmed;
        OnPropertyChanged(nameof(CanCheckTarget));
    }
}
