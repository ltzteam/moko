using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed partial class PublishBatchItemViewModel : ViewModelBase
{
    private readonly Func<PublishBatchItemViewModel, Task> _checkTarget;
    private readonly Action _onChanged;

    public PublishBatchItemViewModel(
        PublishConfirmation? confirmation,
        CreationDraft? draft,
        IReadOnlyList<string> issues,
        string? excludedReason,
        PlatformRegistry registry,
        Func<PublishBatchItemViewModel, Task> checkTarget,
        Action onChanged)
    {
        _checkTarget = checkTarget;
        _onChanged = onChanged;
        Confirmation = confirmation;
        DraftIdValue = confirmation?.DraftId ?? draft?.Id ?? Guid.Empty;
        var platformId = confirmation?.Snapshot is not null && draft is not null ? draft.PlatformId : draft?.PlatformId ?? "xiaohongshu";
        PlatformId = platformId;
        PlatformShortName = registry.TryGet(platformId, out _) ? registry.GetCapability(platformId).ShortName : PlatformIds.ShortName(platformId);
        var snapshot = confirmation?.Snapshot ?? draft?.Content ?? DraftContent.Empty;
        Title = string.IsNullOrWhiteSpace(snapshot.Title) ? (platformId == PlatformIds.Twitter ? "无标题推文" : "未填写标题") : snapshot.Title;
        BodyPreview = snapshot.Body.Length <= 180 ? snapshot.Body : snapshot.Body[..180] + "…";
        HasBodyPreview = !string.IsNullOrWhiteSpace(BodyPreview);
        FullBodyText = snapshot.Body + (snapshot.Topics.Count > 0 ? "\n\n" + string.Join(" ", snapshot.Topics.Select(t => "#" + t.TrimStart('#'))) : "");
        ImageCount = snapshot.AssetIds.Count;
        TopicsText = snapshot.Topics.Count == 0 ? "无话题" : string.Join(" · ", snapshot.Topics.Select(topic => "#" + topic));
        DraftStatus = draft?.Status ?? DraftStatus.Draft;


        _issues = issues;
        _targetName = confirmation?.Target.DisplayName ?? "当前 Chrome";
        _targetConfirmed = confirmation?.Target.IsConfirmed ?? false;
        _targetStatusText = TargetConfirmed ? $"已核对发布账号：{_targetName}" : $"尚未核对当前 Chrome 实际登录的{PlatformShortName}账号";
        _isSelected = confirmation is not null && excludedReason is null && issues.Count == 0 && DraftStatus == DraftStatus.Draft;
        _itemStatus = excludedReason is not null ? "不可纳入" : "待确认";
        if (excludedReason is not null) _issues = [excludedReason];
        RefreshTargetsAfterState();
    }

    public PublishConfirmation? Confirmation { get; set; }
    public bool HasConfirmation => Confirmation is not null;
    public Guid DraftId => DraftIdValue;
    private Guid DraftIdValue { get; }
    public string PlatformId { get; }
    public string PlatformShortName { get; }
    public DraftStatus DraftStatus { get; set; }
    public string Title { get; private set; }
    public string BodyPreview { get; private set; }
    public bool HasBodyPreview { get; private set; }
    public string FullBodyText { get; private set; } = "";
    public int ImageCount { get; private set; }
    public string TopicsText { get; private set; } = "";
    public Bitmap? Cover { get; set; }
    public bool HasCover => Cover is not null;

    [ObservableProperty] private IReadOnlyList<string> _issues;
    [ObservableProperty] private string _targetName = "当前 Chrome";
    [ObservableProperty] private string _targetStatusText = "";
    [ObservableProperty] private string _targetCheckError = "";
    [ObservableProperty] private bool _targetConfirmed;
    [ObservableProperty] private bool _checkingTarget;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string _itemStatus = "待确认";
    [ObservableProperty] private bool _requiresHumanVerification;
    [ObservableProperty] private bool _humanVerified;
    public string HumanVerificationText => "我已在平台核对发布结果，确认未发布或可以重发";

    public bool HasIssues => Issues.Count > 0;
    public bool CanSelectItem => HasConfirmation && Issues.Count == 0 && DraftStatus == DraftStatus.Draft;
    public string ExpandButtonText => IsExpanded ? "收起全文" : "展开全文";
    public bool HasTargetCheckError => !string.IsNullOrWhiteSpace(TargetCheckError);
    public string CheckTargetButtonText => CheckingTarget ? "正在核对…" : TargetConfirmed ? "重新核对账号" : "核对账号";

    partial void OnIssuesChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(CanSelectItem));
        if (IsSelected && !CanSelectItem) IsSelected = false;
        _onChanged();
    }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && !CanSelectItem)
        {
            IsSelected = false;
            return;
        }
        _onChanged();
    }

    partial void OnTargetConfirmedChanged(bool value) => _onChanged();
    partial void OnCheckingTargetChanged(bool value)
    {
        OnPropertyChanged(nameof(CheckTargetButtonText));
        _onChanged();
    }
    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandButtonText));
    partial void OnHumanVerifiedChanged(bool value) => _onChanged();
    partial void OnTargetCheckErrorChanged(string value) => OnPropertyChanged(nameof(HasTargetCheckError));

    [RelayCommand]
    private async Task CheckTargetAsync()
    {
        if (CheckingTarget || !HasConfirmation) return;
        await _checkTarget(this);
    }

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    public void RefreshFromConfirmation(IMokoStore store)
    {
        if (Confirmation is null) return;
        Title = string.IsNullOrWhiteSpace(Confirmation.Snapshot.Title) ? (PlatformId == PlatformIds.Twitter ? "无标题推文" : "未填写标题") : Confirmation.Snapshot.Title;
        BodyPreview = Confirmation.Snapshot.Body.Length <= 180 ? Confirmation.Snapshot.Body : Confirmation.Snapshot.Body[..180] + "…";
        HasBodyPreview = !string.IsNullOrWhiteSpace(BodyPreview);
        FullBodyText = Confirmation.Snapshot.Body + (Confirmation.Snapshot.Topics.Count > 0 ? "\n\n" + string.Join(" ", Confirmation.Snapshot.Topics.Select(t => "#" + t.TrimStart('#'))) : "");
        ImageCount = Confirmation.Snapshot.AssetIds.Count;
        TopicsText = Confirmation.Snapshot.Topics.Count == 0 ? "无话题" : string.Join(" · ", Confirmation.Snapshot.Topics.Select(t => "#" + t));
        Cover = LoadCover(store, Confirmation.Snapshot.AssetIds);
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(BodyPreview));
        OnPropertyChanged(nameof(HasBodyPreview));
        OnPropertyChanged(nameof(FullBodyText));
        OnPropertyChanged(nameof(ImageCount));
        OnPropertyChanged(nameof(TopicsText));
        DraftStatus = store.GetDraft(Confirmation.DraftId)?.Status ?? DraftStatus.Draft;
        RefreshHumanVerification(store);
        RefreshTargetsAfterState();
        OnPropertyChanged(nameof(CanSelectItem));
        _onChanged();
    }

    public void RefreshHumanVerification(IMokoStore store)
    {
        var latest = store.GetLatestPublishTaskForDraft(DraftId);
        RequiresHumanVerification = HasConfirmation && DraftStatus == DraftStatus.Draft && latest is { CommitAttempted: true };
        if (!RequiresHumanVerification) HumanVerified = false;
        _onChanged();
    }

    public void RefreshTargetsAfterState()
    {
        TargetName = Confirmation?.Target.DisplayName ?? TargetName;
        TargetConfirmed = Confirmation?.Target.IsConfirmed ?? false;
        TargetStatusText = TargetConfirmed
            ? $"已核对发布账号：{Confirmation!.Target.DisplayName}"
            : $"尚未核对当前 Chrome 实际登录的{PlatformShortName}账号";
        OnPropertyChanged(nameof(CheckTargetButtonText));
    }

    public static Bitmap? LoadCover(IMokoStore store, IReadOnlyList<Guid> assetIds)
    {
        var assets = store.GetAssets(assetIds.Take(1));
        if (assets.Count == 0) return null;
        try { return new Bitmap(assets[0].Path); } catch { return null; }
    }
}

public sealed partial class PublishNodeViewModel : ViewModelBase
{
    private readonly PublishService _publish;
    private readonly IMokoStore _store;
    private readonly CreationDraft _draft;
    private readonly DraftValidator _validator;
    private readonly PlatformRegistry _platforms;
    private readonly IUserInteractions? _interactions;
    private CancellationTokenSource? _targetCheckCancellation;
    private readonly HashSet<Guid> _expectedTaskIds = [];
    private readonly HashSet<Guid> _completedTaskIds = [];
    private Guid? _runningBatchId;

    public PublishNodeViewModel(PublishService publish, IMokoStore store, CreationDraft draft, PublishConfirmation confirmation, PlatformRegistry? platforms = null, IUserInteractions? interactions = null)
    {
        _publish = publish;
        _store = store;
        _draft = draft;
        _interactions = interactions;
        _platforms = platforms ?? PlatformCatalog.Shared;
        _validator = new DraftValidator(_platforms.Adapters);
        Items.Add(CreateItem(confirmation));
        InitializeSubscriptions();
        ValidateAllContent();
        TargetStatusText = TargetStatusTextForCurrentState();
        Status = Issues.Count > 0 ? "请先修复以上问题后再确认发布。" : TargetStatusText;
        SyncMirrorProperties();
        UpdateCanConfirm();
    }

    public PublishNodeViewModel(PublishService publish, IMokoStore store, CreationDraft primaryDraft, PublishBatchResult prepared, PlatformRegistry? platforms = null, IUserInteractions? interactions = null)
    {
        _publish = publish;
        _store = store;
        _draft = primaryDraft;
        _interactions = interactions;
        _platforms = platforms ?? PlatformCatalog.Shared;
        _validator = new DraftValidator(_platforms.Adapters);
        foreach (var confirmation in prepared.Confirmations)
        {
            Items.Add(CreateItem(confirmation));
        }
        foreach (var excluded in prepared.Excluded)
        {
            var excludedDraft = store.GetDraft(excluded.DraftId);
            Items.Add(new PublishBatchItemViewModel(null, excludedDraft, [excluded.Reason], excluded.Reason, _platforms, CheckItemTargetAsync, OnItemStateChanged));
        }
        InitializeSubscriptions();
        ValidateAllContent();
        Status = TargetStatusTextForCurrentState();
        SyncMirrorProperties();
        UpdateCanConfirm();
    }

    private PublishConfirmation _confirmation => Items.Count > 0 && Items[0].Confirmation is { } first ? first : throw new InvalidOperationException("没有发布确认单");

    public ObservableCollection<PublishBatchItemViewModel> Items { get; } = [];
    public bool IsBatchItems => Items.Count > 1;
    public string BatchSummaryText => $"将发布 {Items.Count(i => i.IsSelected && i.HasConfirmation)} 个平台（当前作品共 {Items.Count} 个平台版本）";

    [ObservableProperty] private string _batchProgressText = "";
    public bool ShowBatchProgress => !string.IsNullOrWhiteSpace(BatchProgressText) && IsBatchItems;

    private void InitializeSubscriptions()
    {
        foreach (var item in Items) AttachItem(item);
        _publish.BatchProgressChanged += OnBatchProgressChanged;
        _publish.TargetChecked += OnTargetChecked;
        _publish.TaskProgressed += OnTaskProgressedLive;
    }

    private void OnTaskProgressedLive(PublishTask task)
    {
        void Apply()
        {
            if (!Busy || task.Status != PublishRunStatus.Running) return;
            var item = Items.FirstOrDefault(i => i.Confirmation?.Id == task.ConfirmationId) ?? Items.FirstOrDefault(i => i.DraftId == task.DraftId);
            if (item is null) return;
            item.ItemStatus = string.IsNullOrWhiteSpace(task.Message) ? "发布中" : $"发布中：{task.Message}";
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    private void OnTargetChecked(PublishConfirmation updated)
    {
        void Apply()
        {
            var item = Items.FirstOrDefault(i => i.Confirmation?.Id == updated.Id);
            if (item is null) return;
            item.Confirmation = updated;
            item.RefreshTargetsAfterState();
            SyncMirrorProperties();
            UpdateCanConfirm();
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    private void AttachItem(PublishBatchItemViewModel item) => item.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName is nameof(PublishBatchItemViewModel.IsSelected))
            OnPropertyChanged(nameof(BatchSummaryText));
        SyncMirrorProperties();
        UpdateCanConfirm();
    };

    private void OnItemStateChanged()
    {
        ValidateIfNeededAfterRefresh();
        SyncMirrorProperties();
        UpdateCanConfirm();
    }

    private void ValidateIfNeededAfterRefresh() { }

    private PublishBatchItemViewModel CreateItem(PublishConfirmation confirmation)
    {
        var draft = _store.GetDraft(confirmation.DraftId) ?? _draft;
        var item = new PublishBatchItemViewModel(confirmation, draft, [], null, _platforms, CheckItemTargetAsync, OnItemStateChanged)
        {
            Cover = PublishBatchItemViewModel.LoadCover(_store, confirmation.Snapshot.AssetIds),
        };
        item.RefreshFromConfirmation(_store);
        item.RefreshTargetsAfterState();
        return item;
    }

    public string PlatformShortName { get; private set; } = "小红书";
    public bool IsTwitter { get; private set; }
    public string DialogTitle => IsBatchItems ? $"一次发布到 {Items.Count(i => i.IsSelected)} 个平台？" : (IsTwitter ? "发布到 Twitter？" : "发布到小红书？");
    public string BodyPreview { get; private set; } = "";
    public bool HasBodyPreview { get; private set; }
    public bool HasCover { get; private set; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _topicsText = "";
    [ObservableProperty] private string _targetName = "当前 Chrome";
    [ObservableProperty] private string _targetStatusText = "";
    [ObservableProperty] private string _status = "确认后将使用当前 Chrome 中已登录的账号发布。";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _targetCheckError = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _submitted;
    [ObservableProperty] private bool _checkingTarget;
    [ObservableProperty] private bool _targetConfirmed;
    [ObservableProperty] private Bitmap? _cover;
    [ObservableProperty] private IReadOnlyList<string> _issues = [];
    [ObservableProperty] private bool _canConfirm;

    public int ImageCount { get; private set; }
    public Guid ConfirmationId => _confirmation.Id;
    public string TargetHintText => TargetConfirmed
        ? "账号已与当前草稿快照绑定；如更换了浏览器账号，请重新核对。"
        : IsTwitter
            ? "核对时会激活 Chrome 并打开 Twitter 首页，只读取当前登录账号，不会写入帖子内容。"
            : "核对时会激活 Chrome 并打开小红书创作页，不会写入草稿内容。";
    public bool CanClose => !Busy;
    public bool CanCheckTarget => !Busy && !CheckingTarget && !Submitted;
    public bool HasIssues => Issues.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool HasStandaloneError => HasError && !HasIssues && !Submitted;
    public bool HasPreflightError => !string.IsNullOrWhiteSpace(TargetCheckError);
    public string CheckTargetButtonText => CheckingTarget ? "正在核对…" : TargetConfirmed ? "重新核对账号" : "连接 Chrome 并核对账号";

    public event Action? Closed;
    public event Action? SettingsRequested;
    public event Action? ViewHistoryRequested;

    partial void OnBusyChanged(bool value) { OnPropertyChanged(nameof(CanClose)); OnPropertyChanged(nameof(CanCancelRemaining)); UpdateCanConfirm(); }
    partial void OnCheckingTargetChanged(bool value) { OnPropertyChanged(nameof(CanCheckTarget)); OnPropertyChanged(nameof(CheckTargetButtonText)); UpdateCanConfirm(); }
    partial void OnTargetConfirmedChanged(bool value) { OnPropertyChanged(nameof(TargetStatusText)); OnPropertyChanged(nameof(TargetHintText)); OnPropertyChanged(nameof(CheckTargetButtonText)); UpdateCanConfirm(); }
    partial void OnIssuesChanged(IReadOnlyList<string> value) { OnPropertyChanged(nameof(HasIssues)); UpdateCanConfirm(); }
    partial void OnErrorChanged(string value) { OnPropertyChanged(nameof(HasError)); OnPropertyChanged(nameof(HasStandaloneError)); }
    partial void OnTargetCheckErrorChanged(string value) => OnPropertyChanged(nameof(HasPreflightError));

    private void SyncMirrorProperties()
    {
        if (Items.Count == 0) return;
        var first = Items[0];
        PlatformShortName = first.PlatformShortName;
        IsTwitter = first.PlatformId == PlatformIds.Twitter;
        Title = first.Title;
        BodyPreview = first.BodyPreview;
        HasBodyPreview = first.HasBodyPreview;
        Cover = first.Cover;
        HasCover = first.Cover is not null;
        ImageCount = first.ImageCount;
        TopicsText = first.TopicsText;
        TargetName = first.TargetName;

        if (IsBatchItems)
        {
            var selected = Items.Where(i => i.IsSelected).ToArray();
            Issues = selected.SelectMany(i => i.Issues).Distinct().ToArray();
            TargetConfirmed = selected.Length > 0 && selected.All(i => i.TargetConfirmed);
            TargetCheckError = selected.Select(i => i.TargetCheckError).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)) ?? "";
        }
        else
        {
            Issues = first.Issues;
            TargetConfirmed = first.TargetConfirmed;
            TargetCheckError = first.TargetCheckError;
            TargetStatusText = first.TargetStatusText;
        }
        OnPropertyChanged(nameof(TargetName));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(BodyPreview));
        OnPropertyChanged(nameof(HasBodyPreview));
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
        OnPropertyChanged(nameof(ImageCount));
        OnPropertyChanged(nameof(TopicsText));
        OnPropertyChanged(nameof(DialogTitle));
        OnPropertyChanged(nameof(TargetStatusText));
        OnPropertyChanged(nameof(TargetHintText));
        OnPropertyChanged(nameof(CheckTargetButtonText));
        OnPropertyChanged(nameof(ShowBatchProgress));
        BatchSummaryNotify();
    }

    private void BatchSummaryNotify() => OnPropertyChanged(nameof(BatchSummaryText));

    private string TargetStatusTextForCurrentState() => TargetConfirmed
        ? $"已核对发布账号：{TargetName}"
        : IsTwitter ? "尚未核对当前 Chrome 实际登录的 Twitter 账号" : "尚未核对当前 Chrome 实际登录的小红书账号";

    private void ValidateAllContent()
    {
        foreach (var item in Items.Where(i => i.HasConfirmation))
        {
            ValidateItem(item);
        }
    }

    private void ValidateItem(PublishBatchItemViewModel item)
    {
        if (item.Confirmation is null) return;
        var assets = _store.GetAssets(item.Confirmation.Snapshot.AssetIds);
        var issues = _validator.Validate(item.PlatformId, item.Confirmation.Snapshot, assets.Select(asset => asset.Path).ToArray(), _draft.CreationRevision, item.Confirmation.DraftRevision)
            .Select(issue => issue.Message).Distinct().ToArray();
        item.Issues = issues;
        if (!item.CanSelectItem && item.IsSelected) item.IsSelected = false;
    }

    [RelayCommand]
    private async Task CheckTargetAsync()
    {
        if (!CanCheckTarget) return;
        var targets = Items.Where(i => i.HasConfirmation && (!IsBatchItems || i.IsSelected)).ToArray();
        foreach (var item in targets)
        {
            await CheckItemTargetAsync(item);
            if (IsBatchItems && item.TargetCheckError.Length > 0 && Items.Count > 1)
            {
                // 单个平台核对失败不阻断其余平台账号核对
            }
        }
    }

    [RelayCommand]
    private async Task CheckAllTargetsAsync()
    {
        if (!CanCheckTarget) return;
        CheckingTarget = true;
        TargetCheckError = "";
        Status = "正在按顺序核对各平台发布账号…";
        try
        {
            var ids = Items.Where(i => i.HasConfirmation).Select(i => i.Confirmation!.Id).ToArray();
            await _publish.CheckBatchTargetsAsync(ids);
            foreach (var item in Items.Where(i => i.HasConfirmation && i.IsSelected && !i.TargetConfirmed))
            {
                item.IsSelected = false;
            }
            var confirmedCount = Items.Count(i => i.IsSelected && i.TargetConfirmed);
            Status = $"已完成账号核对：{confirmedCount} 个平台已就绪可确认发布。";
        }
        catch (Exception error)
        {
            TargetCheckError = error.Message;
        }
        finally
        {
            CheckingTarget = false;
            SyncMirrorProperties();
            UpdateCanConfirm();
        }
    }

    public bool CanCancelRemaining => Busy;

    [RelayCommand]
    private async Task CancelRemainingAsync()
    {
        if (!Busy) return;
        if (_interactions is not null)
        {
            var ok = await _interactions.ConfirmAsync(
                "取消剩余发布任务？",
                "尚未开始的平台将不再执行；如果当前平台已进入最终提交动作，中断只会进入「需人工核对」而绝不会自动重试。",
                "确认取消剩余任务");
            if (!ok) return;
        }

        var batchId = _runningBatchId ?? Items.Select(i => i.Confirmation?.BatchId).FirstOrDefault(id => id is not null);
        if (batchId is { } id) await _publish.CancelBatchAsync(id);
        else _publish.CancelActiveRuns();
        Status = "已请求取消剩余任务，等待当前平台安全收尾…";
    }

    private async Task CheckItemTargetAsync(PublishBatchItemViewModel item)
    {
        if (item.Confirmation is null || item.CheckingTarget || Busy || Submitted) return;
        if (!IsBatchItems) EnsureCurrentConfirmationBeforeCheck();
        if (item.Confirmation is null) return;
        _targetCheckCancellation ??= new CancellationTokenSource();
        var token = _targetCheckCancellation.Token;
        item.CheckingTarget = true;
        item.TargetCheckError = "";
        item.TargetStatusText = $"正在连接 Chrome 并读取已登录的{item.PlatformShortName}账号…";
        try
        {
            var updated = await _publish.CheckTargetAsync(item.Confirmation.Id, token);
            item.Confirmation = updated;
            item.RefreshTargetsAfterState();
            item.TargetCheckError = updated.Target.IsConfirmed ? "" : $"未能识别当前登录的{item.PlatformShortName}账号，请确认已登录后重试。";
            if (!IsBatchItems)
            {
                Status = updated.Target.IsConfirmed ? $"发布目标已锁定为账号 {updated.Target.DisplayName}，确认后将以此账号发布。" : "预检返回了未确认的目标，请重试。";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            item.Confirmation = _store.GetPublishConfirmation(item.Confirmation.Id) ?? item.Confirmation;
            item.TargetConfirmed = item.Confirmation.Target.IsConfirmed;
            item.TargetCheckError = error.Message;
            if (!IsBatchItems) RecoverStaleConfirmationIfNeeded(error);
        }
        finally
        {
            item.CheckingTarget = false;
            item.RefreshTargetsAfterState();
            SyncMirrorProperties();
            UpdateCanConfirm();
        }
    }

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke();

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (!CanConfirm || Busy) return;
        Busy = true;
        Error = "";
        try
        {
            var selected = Items.Where(i => i.IsSelected && i.Confirmation is not null).ToArray();
            var verifiedIds = selected.Where(i => i.HumanVerified).Select(i => i.Confirmation!.Id).ToArray();
            if (!IsBatchItems)
            {
                if (selected[0].Confirmation!.BatchId is { } singleBatchId)
                    await _publish.ConfirmBatchAsync(singleBatchId, [selected[0].Confirmation!.Id], verifiedIds);
                else
                    await _publish.ConfirmAsync(selected[0].Confirmation!.Id);
                Status = "已确认，正在激活 Chrome 并准备内容…";
                selected[0].ItemStatus = "发布中";
            }
            else
            {
                _expectedTaskIds.Clear();
                _completedTaskIds.Clear();
                var tasks = await _publish.ConfirmBatchAsync(selected[0].Confirmation!.BatchId ?? throw new InvalidOperationException("批次确认缺少批次标识"), selected.Select(i => i.Confirmation!.Id).ToArray(), verifiedIds);
                foreach (var t in tasks) _expectedTaskIds.Add(t.Id);
                _runningBatchId = tasks[0].BatchId;
                foreach (var item in selected) item.ItemStatus = "排队中";
                BatchProgressText = $"正在发布第 1/{tasks.Count} 个平台";
                Status = $"已确认，开始按顺序发布 {tasks.Count} 个平台…";
                OnPropertyChanged(nameof(ShowBatchProgress));
            }
        }
        catch (Exception error)
        {
            Error = error.Message;
            Busy = false;
            RecoverStaleConfirmationIfNeeded(error);
        }
        UpdateCanConfirm();
    }

    private void OnBatchProgressChanged(PublishBatch batch)
    {
        if (_runningBatchId is not { } running || batch.Id != running) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var finished = _completedTaskIds.Count;
            BatchProgressText = batch.Status is PublishBatchStatus.Running or PublishBatchStatus.Queued
                ? $"正在发布第 {Math.Min(finished + 1, batch.TotalCount)}/{batch.TotalCount} 个平台"
                : $"批次结束：成功 {batch.SucceededCount}/{batch.TotalCount} 个平台";
            OnPropertyChanged(nameof(BatchProgressText));
            OnPropertyChanged(nameof(ShowBatchProgress));
        });
    }

    [RelayCommand]
    private void ViewHistory() => ViewHistoryRequested?.Invoke();

    public bool SingleRequiresHumanVerification => Items.Count > 0 && Items[0].RequiresHumanVerification;
    public bool SingleHumanVerified
    {
        get => Items.Count > 0 && Items[0].HumanVerified;
        set
        {
            if (Items.Count == 0) return;
            Items[0].HumanVerified = value;
            OnPropertyChanged();
            UpdateCanConfirm();
        }
    }

    [RelayCommand]
    private async Task RefreshBatchSnapshotsAsync()
    {
        if (Busy || _draft is null) return;
        if (!IsBatchItems)
        {
            if (TryRefreshConfirmationSnapshot()) Status = "已按最新内容刷新核对快照，请重新核对账号。";
            return;
        }
        RefreshBatchConfirmationItems();
    }

    private void RefreshBatchConfirmationItems()
    {
        try
        {
            var draftIds = _store.ListDraftsByCreation(_draft.CreationId).Where(d => d.Status == DraftStatus.Draft).Select(d => d.Id).ToArray();
            if (draftIds.Length == 0)
            {
                Status = "当前作品没有处于可编辑状态的平台版本可刷新。";
                return;
            }
            var prepared = _publish.PrepareBatch(_draft.CreationId, draftIds);
            Items.Clear();
            _batchItemSubscriptionsClearPlaceholder();
            foreach (var confirmation in prepared.Confirmations)
            {
                var item = CreateItem(confirmation);
                Items.Add(item);
                AttachItem(item);
            }
            foreach (var excluded in prepared.Excluded)
            {
                Items.Add(new PublishBatchItemViewModel(null, _store.GetDraft(excluded.DraftId), [excluded.Reason], excluded.Reason, _platforms, CheckItemTargetAsync, OnItemStateChanged));
            }
            Submitted = false;
            Error = "";
            TargetCheckError = "";
            Status = "已按最新草稿内容刷新核对，请重新核对账号并确认。";
            SyncMirrorProperties();
            UpdateCanConfirm();
        }
        catch (Exception error)
        {
            Status = "刷新核对快照失败：" + error.Message;
            UpdateCanConfirm();
        }
    }

    private void _batchItemSubscriptionsClearPlaceholder() { }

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
        _publish.BatchProgressChanged -= OnBatchProgressChanged;
        _publish.TargetChecked -= OnTargetChecked;
        _publish.TaskProgressed -= OnTaskProgressedLive;
        _targetCheckCancellation?.Cancel();
        _targetCheckCancellation?.Dispose();
        _targetCheckCancellation = null;
    }

    public void DiscardPendingConfirmation()
    {
        if (Busy || Submitted) return;
        foreach (var item in Items)
        {
            if (item.Confirmation is { Status: PublishConfirmationStatus.Pending } c)
            {
                try { _publish.Cancel(c.Id); } catch (PublishConfirmationException) { }
            }
        }
    }

    public void OnPublishCompleted(PublishTask task)
    {
        if (Items.All(i => i.Confirmation?.Id != task.ConfirmationId && i.DraftId != task.DraftId)) return;
        var item = Items.FirstOrDefault(i => i.Confirmation?.Id == task.ConfirmationId) ?? Items.FirstOrDefault(i => i.DraftId == task.DraftId)!;

        if (!IsBatchItems)
        {
            Busy = false;
            Submitted = task.Status is PublishRunStatus.Submitted or PublishRunStatus.RecordFailed;
            item.ItemStatus = task.Status switch
            {
                PublishRunStatus.Submitted => "已提交",
                PublishRunStatus.RecordFailed => "需人工核对",
                PublishRunStatus.NeedsHuman => "需人工核对",
                PublishRunStatus.Cancelled => "已取消",
                _ => "发布失败",
            };
            Status = task.Status switch
            {
                PublishRunStatus.Submitted => item.PlatformId == PlatformIds.Twitter ? "已发布到 Twitter。" : "已提交到小红书，审核结果以平台为准。",
                PublishRunStatus.RecordFailed => "平台已确认发布，但本地归档失败，请勿重复发布。",
                PublishRunStatus.NeedsHuman => "本次发布未完成，可核对当前页面后继续发布。",
                PublishRunStatus.Cancelled => "本次发布已取消，可以继续编辑或重新发布。",
                _ => "发布未完成，可以检查原因后继续发布。",
            };
            Error = task.Message ?? "";
            if (!Submitted)
            {
                item.Confirmation = _publish.Prepare(_draft.Id, _draft.Revision);
                item.RefreshFromConfirmation(_store);
                ValidateItem(item);
            }
            item.RefreshTargetsAfterState();
            SyncMirrorProperties();
            UpdateCanConfirm();
            return;
        }

        item.ItemStatus = task.Status switch
        {
            PublishRunStatus.Submitted => "已提交",
            PublishRunStatus.RecordFailed => "需人工核对（本地归档失败）",
            PublishRunStatus.NeedsHuman => "需人工核对",
            PublishRunStatus.Cancelled => "已取消",
            _ => "发布失败：" + (task.Message ?? "未完成"),
        };
        item.TargetCheckError = task.Message is { Length: > 0 } msg && task.Status is not PublishRunStatus.Submitted ? msg : "";
        item.TargetConfirmed = false;
        item.Confirmation = _store.GetPublishConfirmation(task.ConfirmationId) ?? item.Confirmation;
        _completedTaskIds.Add(task.Id);
        var doneSuccessCount = Items.Count(i => i.ItemStatus == "已提交");
        BatchProgressText = $"批次进行中：成功 {doneSuccessCount} / {_expectedTaskIds.Count} 个平台（已完成 {_completedTaskIds.Count} 个）";
        OnPropertyChanged(nameof(BatchProgressText));
        OnPropertyChanged(nameof(ShowBatchProgress));

        if (_expectedTaskIds.Count > 0 && _expectedTaskIds.All(_completedTaskIds.Contains))
        {
            Busy = false;
            var successCount = Items.Count(i => i.ItemStatus == "已提交");
            BatchProgressText = $"批次完成：成功 {successCount}/{_expectedTaskIds.Count} 个平台";
            OnPropertyChanged(nameof(BatchProgressText));
            OnPropertyChanged(nameof(ShowBatchProgress));
            Submitted = successCount == _expectedTaskIds.Count;
            Status = successCount == _expectedTaskIds.Count
                ? "所有选中平台均已发布。"
                : $"部分平台发布完成：成功 {successCount} / {_expectedTaskIds.Count} 个平台，其余平台可在编辑后重试。";
        }
        UpdateCanConfirm();
    }

    private void EnsureCurrentConfirmationBeforeCheck()
    {
        if (Items.Count == 0 || Items[0].Confirmation is null) return;
        var currentDraft = _store.GetDraft(_draft.Id);
        var item = Items[0];
        var latestConfirmation = item.Confirmation;
        if (currentDraft is not null && latestConfirmation is not null && currentDraft.Status == DraftStatus.Draft
            && latestConfirmation.Status == PublishConfirmationStatus.Pending
            && latestConfirmation.DraftRevision == currentDraft.Revision) return;

        if (!TryRefreshConfirmationSnapshot())
            item.TargetCheckError = "当前草稿已锁定或不存在，请关闭弹窗查看最新状态。";
        else
            item.TargetCheckError = "草稿已更新，已加载最新快照继续核对。";
        SyncMirrorProperties();
    }

    private void RecoverStaleConfirmationIfNeeded(Exception error)
    {
        if (Items.Count == 0) return;
        if (IsBatchItems)
        {
            RefreshBatchConfirmationItems();
            Error = error.Message;
            Status = "部分草稿已变化，已加载最新快照，请重新核对账号并确认。";
            return;
        }

        var currentDraft = _store.GetDraft(_draft.Id);
        var item0 = Items[0];
        var latestConfirmation = item0.Confirmation;
        var isStale = currentDraft is null || latestConfirmation is null
            || latestConfirmation.DraftRevision != currentDraft.Revision
            || latestConfirmation.Status != PublishConfirmationStatus.Pending;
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
        if (currentDraft is not { Status: DraftStatus.Draft })
        {
            TargetConfirmed = false;
            UpdateCanConfirm();
            return false;
        }
        try
        {
            var item = Items[0];
            item.Confirmation = _publish.Prepare(_draft.Id, currentDraft.Revision);
            item.RefreshFromConfirmation(_store);
            ValidateItem(item);
            item.TargetConfirmed = item.Confirmation.Target.IsConfirmed;
            item.RefreshTargetsAfterState();
            SyncMirrorProperties();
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

    private void UpdateCanConfirm()
    {
        var selected = Items.Where(i => i.IsSelected).ToArray();
        CanConfirm = !Busy && !CheckingTarget && !Submitted && selected.Length >= 1
            && selected.All(i => i.HasConfirmation && i.Issues.Count == 0 && i.TargetConfirmed && (!i.RequiresHumanVerification || i.HumanVerified));
        OnPropertyChanged(nameof(CanCheckTarget));
        OnPropertyChanged(nameof(BatchSummaryText));
        OnPropertyChanged(nameof(DialogTitle));
        OnPropertyChanged(nameof(SingleRequiresHumanVerification));
        OnPropertyChanged(nameof(SingleHumanVerified));
    }
}
