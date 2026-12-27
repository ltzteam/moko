using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Avalonia;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Domain;
using Moko.Desktop.Services;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public sealed record VisibilityChoice(string Value, string Label);
public sealed record CoverAssetChoice(Guid AssetId, string Label);

public sealed partial class CreativeWorkspaceViewModel : ViewModelBase, IDisposable
{
    private readonly IMokoStore _store;
    private readonly CreationService _creations;
    private readonly IAssetStorage _assetStorage;
    private readonly CreativeAgent _agent;
    private readonly PublishService _publish;
    private readonly IUserInteractions _interactions;
    private readonly Action<double>? _saveSidebarWidth;
    private double _sidebarPixelWidth;
    private readonly Moko.Desktop.Services.IBitmapFileSaver _bitmapSaver;
    private readonly PlatformRegistry _platforms;
    private readonly DraftValidator _validator;
    private sealed record PendingChatEntry(Guid Key, ReferenceAttachment? Reference, LocalAsset? Asset, string? DisplayName = null);
    private readonly List<PendingChatEntry> _pendingEntries = [];
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _turnCancellation;
    private CreationDraft? _draft;
    private bool _loadingEditor;
    private int _editVersion;
    private int _savedVersion;
    private bool _disposed;

    public CreativeWorkspaceViewModel(
        IMokoStore store,
        CreationService creations,
        IAssetStorage assetStorage,
        CreativeAgent agent,
        PublishService publish,
        IUserInteractions interactions,
        Moko.Desktop.Services.IBitmapFileSaver? bitmapSaver = null,
        PlatformRegistry? platforms = null,
        double initialSidebarWidth = 232,
        Action<double>? saveSidebarWidth = null,
        Func<string, string?, CancellationToken, Task<CommentActionResult>>? executePublicActionTicket = null,
        Action<string>? cancelPublicActionTicket = null)
    {
        _bitmapSaver = bitmapSaver ?? new Moko.Desktop.Services.SkiaBitmapFileSaver();
        _platforms = platforms ?? PlatformCatalog.Shared;
        _validator = new DraftValidator(_platforms.Adapters);
        _store = store;
        _creations = creations;
        _assetStorage = assetStorage;
        _agent = agent;
        _publish = publish;
        _interactions = interactions;
        _saveSidebarWidth = saveSidebarWidth;
        _executePublicActionTicket = executePublicActionTicket ?? ((_, _, _) => Task.FromResult(new CommentActionResult(false, "executor_unavailable", "当前未配置公域互动执行器。")));
        _cancelPublicActionTicket = cancelPublicActionTicket ?? (_ => { });
        PublicActionCards.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasPublicActionCards));
        _sidebarPixelWidth = Math.Clamp(initialSidebarWidth, 200, 420);
        _publish.PublishCompleted += OnPublishCompleted;
        Messages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowEmptyDraftConversationHint));
        Sessions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(VisibleSessions));
        ArchivedSessions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(VisibleSessions));
            OnPropertyChanged(nameof(ShowArchivedEmptyHint));
        };
        RefreshSessions();
    }

    public event Action? FocusComposerRequested;
    public event Action? SessionNavigationRequested;
    public event Action? ViewPublishHistoryRequested;

    public void RequestComposerFocus() => FocusComposerRequested?.Invoke();

    public bool HasPendingAttachments => PendingAttachments.Count > 0;
    public bool ShowEmptyDraftConversationHint => HasDraft && Messages.Count == 0;
    public IReadOnlyList<Guid> PendingImageIds => _pendingEntries.Where(item => item.Asset is not null).Select(item => item.Asset!.Id).ToArray();
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool IsStatusBannerVisible => HasStatusMessage && StatusKind != "info";
    public bool IsStatusInfoVisible => HasStatusMessage && StatusKind == "info";
    public bool IsStatusError => StatusKind == "error";
    public bool IsStatusWarning => StatusKind == "warning";

    partial void OnStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatusMessage));
        OnPropertyChanged(nameof(IsStatusBannerVisible));
        OnPropertyChanged(nameof(IsStatusInfoVisible));
    }

    partial void OnStatusKindChanged(string value)
    {
        OnPropertyChanged(nameof(IsStatusBannerVisible));
        OnPropertyChanged(nameof(IsStatusInfoVisible));
        OnPropertyChanged(nameof(IsStatusError));
        OnPropertyChanged(nameof(IsStatusWarning));
    }

    public void ReportInlineError(string text) => SetStatus(text, "error");

    private void SetStatus(string text, string kind = "info")
    {
        StatusKind = kind;
        StatusMessage = text;
    }

    public ObservableCollection<SessionItemViewModel> Sessions { get; } = [];
    public ObservableCollection<SessionItemViewModel> ArchivedSessions { get; } = [];
    public ObservableCollection<MessageItemViewModel> Messages { get; } = [];
    public ObservableCollection<AssetItemViewModel> Assets { get; } = [];
    public ObservableCollection<VariantTabItemViewModel> VariantTabs { get; } = [];
    public ObservableCollection<SyncTargetItemViewModel> SyncTargets { get; } = [];
    public IReadOnlyList<string> SyncChoiceOptions { get; } = ["跳过", "覆盖同步", "AI 融合改写"];
    public ObservableCollection<PendingAttachmentItemViewModel> PendingAttachments { get; } = [];

    [ObservableProperty] private Guid? _currentSessionId;
    [ObservableProperty] private string _currentTitle = "新对话";
    [ObservableProperty] private bool _isStarting = true;
    [ObservableProperty] private bool _hasDraft;
    [ObservableProperty] private bool _assistantCollapsed;
    [ObservableProperty] private bool _canvasIsPreview;
    [ObservableProperty] private bool _previewIsCover;
    [ObservableProperty] private bool _historyCollapsed;
    [ObservableProperty] private bool _showArchived;
    [ObservableProperty] private string _composer = "";
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _statusKind = "info";
    [ObservableProperty] private string _saveStatus = "";
    [ObservableProperty] private string _editorTitle = "";
    [ObservableProperty] private string _editorBody = "";
    [ObservableProperty] private string _editorTopics = "";
    [ObservableProperty] private bool _editorScheduleEnabled;
    [ObservableProperty] private string _editorScheduleTimeText = "";
    [ObservableProperty] private VisibilityChoice _selectedVisibility = VisibilityChoicesList[0];
    [ObservableProperty] private bool _editorOriginalDeclaration;
    [ObservableProperty] private bool _editorAiContentDeclaration;
    [ObservableProperty] private string _editorRepostSource = "";
    [ObservableProperty] private CoverAssetChoice? _selectedCoverAsset;
    [ObservableProperty] private string _editorCoverRatio = "";
    [ObservableProperty] private string _editorLocation = "";
    [ObservableProperty] private string _editorMentions = "";
    [ObservableProperty] private string _editorCollectionName = "";
    [ObservableProperty] private bool _editorCreateNewCollection;
    [ObservableProperty] private PlatformAccountProfile? _selectedTargetAccount;
    public ObservableCollection<PlatformAccountProfile> AccountProfiles { get; } = [];
    public ObservableCollection<CoverAssetChoice> CoverAssetChoices { get; } = [];
    private static readonly VisibilityChoice[] VisibilityChoicesList =
        [new("", "沿用页面默认（未指定）"), new("public", "公开（所有人可见）"), new("private", "仅自己可见"), new("friends", "好友可见")];
    public IReadOnlyList<VisibilityChoice> VisibilityChoices => VisibilityChoicesList;
    [ObservableProperty] private string _pendingAttachmentText = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _readOnly;
    [ObservableProperty] private PublishNodeViewModel? _publishNode;
    [ObservableProperty] private bool _manualPublishOpen;
    [ObservableProperty] private bool _hasPublishNode;
    [ObservableProperty] private bool _inlinePublishExpanded = true;
    [ObservableProperty] private bool _syncPanelOpen;

    public Guid? CurrentCreationId => _draft?.CreationId;
    public Guid? SelectedVariantDraftId => _draft?.Id;
    public string? CurrentPlatformId => _draft?.PlatformId;
    public bool ShowVariantTabs => HasDraft;

    public bool ShowSplit => HasDraft && !AssistantCollapsed;
    public bool ShowConversationOnly => !HasDraft;
    public bool ShowNoteOnly => HasDraft && AssistantCollapsed;
    public bool ShowEdit => HasDraft && !CanvasIsPreview;
    public bool ShowPreview => HasDraft && CanvasIsPreview;
    public bool ShowFullPreview => ShowPreview && !PreviewIsCover;
    public bool ShowCoverPreview => ShowPreview && PreviewIsCover;
    public bool ShowCoverToggle => CanvasIsPreview && !IsTwitterDraft;
    public bool IsTwitterDraft => _draft?.PlatformId == PlatformIds.Twitter;
    public static bool IsVideoAsset(LocalAsset asset) =>
        asset.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(asset.Path).ToLowerInvariant() is ".mp4" or ".mov";

    public bool HasVideoAsset => Assets.Any(a => a.IsVideo);
    public bool CanAddVideo => IsEditorEditable && CurrentCapability is { AllowedVideoExtensions.Count: > 0 };
    public string VideoEntryTooltip => !IsEditorEditable ? "当前状态不可编辑"
        : CurrentCapability is { AllowedVideoExtensions.Count: > 0 } ? "选择 1 个本地 MP4/MOV 视频（单视频笔记，不能与图片混传）"
        : "当前平台不支持视频笔记发布";

    public PlatformCapability? CurrentCapability => _draft is not null && _platforms.TryGet(_draft.PlatformId, out var adapter) ? adapter.Capability : null;
    public bool ShowTitleField => CurrentCapability?.SupportsTitle ?? true;
    public bool ShowScheduleField => CurrentCapability?.SupportsSchedule ?? false;
    public bool ShowVisibilityField => CurrentCapability?.SupportsVisibility ?? false;
    public bool ShowDeclarationFields => CurrentCapability?.SupportsDeclarations ?? false;
    public bool ShowCoverField => CurrentCapability?.SupportsCover ?? false;
    public bool ShowLocationField => CurrentCapability?.SupportsLocation ?? false;
    public bool ShowMentionsField => CurrentCapability?.SupportsMentions ?? false;
    public bool ShowCollectionField => CurrentCapability?.SupportsCollection ?? false;
    public bool ShowAccountBindingField => ShowScheduleField;
    public string TargetAccountHint => SelectedTargetAccount is { } acc
        ? $"目标账号：{acc.Remark ?? acc.DisplayName}（小红书号 {acc.RedId}）· 发布核对会校验当前页面登录账号；如需切换账号请先在 Chrome 手动切换，应用不会自动退出或切换账号"
        : "目标账号：未绑定（使用当前页面登录账号）";
    public bool ShowCoverLabel => !IsTwitterDraft;
    public bool ShowXhsFullPreview => ShowFullPreview && !IsTwitterDraft;
    public bool ShowTwitterPreview => ShowFullPreview && IsTwitterDraft;
    public string CoverPreviewFooter => IsTwitterDraft ? "实际展示以 Twitter 为准" : "实际展示以小红书为准";
    public string AssetHintText => HasVideoAsset ? "已添加 1 个视频。视频笔记需要且仅需要 1 个视频，不能与图片混传。" : CurrentCapability is { } cap
        ? cap.MinMediaCount == 0
            ? $"还没有配图。{cap.ShortName} 图片可选（最多 {cap.MaxMediaCount} 张），也可以纯文字发布。"
            : $"还没有配图。{cap.ShortName}图文发布需要 {cap.MinMediaCount}–{cap.MaxMediaCount} 张图片。"
        : "";
    public string AssetCoverHint => HasVideoAsset ? "单视频笔记（不可混传图片）" : CurrentCapability is { } cap ? (cap.MinMediaCount == 0 ? $"最多 {cap.MaxMediaCount} 张图片" : "首图作为封面") : "";
    public string TopicsHintText => CurrentCapability is { } cap
        ? cap.UsesWeightedBodyLength
            ? $"发布时自动拼为 #话题 接在正文末尾，并计入 {cap.MaxWeightedBodyLength} 字符限制。"
            : "发布时按结构化话题处理，并计入正文长度。"
        : "";
    public bool ShowTitleLengthHint => CurrentCapability?.MaxTitleUtf16Length is not null;
    public string TitleLengthHint => CurrentCapability?.MaxTitleUtf16Length is { } maxTitle ? $"{EditorTitle.Trim().Length} / {maxTitle}" : "";
    public bool TitleLengthIsError => CurrentCapability?.MaxTitleUtf16Length is { } maxTitle && EditorTitle.Trim().Length > maxTitle;
    public bool ShowTopicsCountHint => CurrentCapability?.MaxTopicCount is not null;
    public string TopicsCountHint => CurrentCapability?.MaxTopicCount is { } maxTopics ? $"话题数：{EditorTopicList.Length} / {maxTopics}" : "";
    public bool TopicsCountIsError => CurrentCapability?.MaxTopicCount is { } maxTopics && EditorTopicList.Length > maxTopics;
    public bool ShowContentLengthHint => HasDraft && ContentMaxLength is not null;
    public string ContentLengthHint => CurrentCapability is { } cap && ContentMaxLength is { } maxLength
        ? cap.UsesWeightedBodyLength
            ? $"Twitter 长度：{CurrentBodyLength()} / {maxLength}（含话题）"
            : $"正文含话题：{CurrentBodyLength()} / {maxLength} 字"
        : "";
    public bool ContentLengthIsError => ContentMaxLength is { } max && CurrentBodyLength() > max;
    public string PreviewTopicsText => string.Join(' ', EditorTopicList.Select(t => "#" + t.TrimStart('#')));

    private string[] EditorTopicList => EditorTopics.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private int? ContentMaxLength => CurrentCapability is { } cap
        ? cap.UsesWeightedBodyLength ? cap.MaxWeightedBodyLength : cap.MaxBodyWithTopicsLength
        : null;
    private int CurrentBodyLength() => CurrentCapability?.MeasureBodyLength(EditorBody, EditorTopicList) ?? 0;

    private IReadOnlyList<string> _liveValidationIssues = [];
    public IReadOnlyList<string> LiveValidationIssues
    {
        get => _liveValidationIssues;
        private set
        {
            if (SetProperty(ref _liveValidationIssues, value))
            {
                OnPropertyChanged(nameof(HasLiveValidationIssues));
            }
        }
    }
    public bool HasLiveValidationIssues => LiveValidationIssues.Count > 0;
    public bool HasAssets => Assets.Count > 0;
    public string DraftStatusText => _draft?.Status switch
    {
        DraftStatus.Submitted => "已提交 · 只读",
        DraftStatus.Publishing => "发布中 · 已锁定",
        DraftStatus.NeedsHuman => "需要人工核对 · 已锁定",
        _ => IsTwitterDraft ? "Twitter 草稿" : "小红书草稿",
    };
    public bool CanCopy => _draft?.Status is DraftStatus.Submitted or DraftStatus.NeedsHuman;
    public bool HasInlinePublishNode => HasPublishNode && !ManualPublishOpen;
    public bool IsEditorEditable => HasDraft && !ReadOnly && !Busy;
    public bool IsEditorLockedByAgent => HasDraft && Busy;
    public string EditTabLabel => ReadOnly ? "查看" : "编辑";
    public bool CanUndo => HasDraft && !ReadOnly && !Busy && _draft is not null && CanUndoCurrentDraft();
    public bool HasUnsavedLocalEdits => _savedVersion != _editVersion;

    private bool CanUndoCurrentDraft()
    {
        if (_draft is null) return false;
        var latest = _store.GetLatestTrackedRevision(_draft.Id);
        return latest is { Kind: DraftChangeKind.Ai } && latest.ResultRevision == _draft.Revision;
    }

    public IEnumerable<SessionItemViewModel> VisibleSessions => ShowArchived ? ArchivedSessions : Sessions;
    public GridLength SidebarColumnWidth
    {
        get => HistoryCollapsed ? new GridLength(0) : new GridLength(_sidebarPixelWidth);
        set
        {
            if (!HistoryCollapsed && value.IsAbsolute && value.Value >= 1) SidebarPixelWidth = value.Value;
        }
    }

    public double SidebarPixelWidth
    {
        get => _sidebarPixelWidth;
        set
        {
            var clamped = Math.Clamp(value, 200, 420);
            if (Math.Abs(clamped - _sidebarPixelWidth) < 0.01) return;
            _sidebarPixelWidth = clamped;
            OnPropertyChanged(nameof(SidebarPixelWidth));
            OnPropertyChanged(nameof(SidebarColumnWidth));
        }
    }

    public double SidebarMinWidth => HistoryCollapsed ? 0 : 200;
    public double SidebarMaxWidth => HistoryCollapsed ? 0 : 420;

    public void SaveSidebarWidthPreference() => _saveSidebarWidth?.Invoke(_sidebarPixelWidth);

    public void SyncSidebarWidthFromColumn(double width)
    {
        SidebarPixelWidth = width;
        OnPropertyChanged(nameof(SidebarColumnWidth));
        SaveSidebarWidthPreference();
    }
    public string SidebarHeaderText => ShowArchived ? "已归档会话" : "最近创作";
    public string ArchivedToggleText => ShowArchived ? "返回" : "归档";
    public bool ShowArchivedEmptyHint => ShowArchived && ArchivedSessions.Count == 0;

    partial void OnHistoryCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarColumnWidth));
        OnPropertyChanged(nameof(SidebarMinWidth));
        OnPropertyChanged(nameof(SidebarMaxWidth));
    }

    partial void OnShowArchivedChanged(bool value)
    {
        OnPropertyChanged(nameof(VisibleSessions));
        OnPropertyChanged(nameof(SidebarHeaderText));
        OnPropertyChanged(nameof(ArchivedToggleText));
        OnPropertyChanged(nameof(ShowArchivedEmptyHint));
    }

    partial void OnCurrentSessionIdChanged(Guid? value) => UpdateSessionSelection();

    [RelayCommand]
    private void ToggleSidebar() => HistoryCollapsed = !HistoryCollapsed;

    [RelayCommand]
    private void ToggleArchived() => ShowArchived = !ShowArchived;

    [RelayCommand]
    private async Task NewConversationAsync()
    {
        if (!await CanLeaveAsync("新建对话")) return;
        ClearWorkspace();
        RefreshSessions();
        SetStatus("");
        RequestComposerFocus();
    }

    [RelayCommand]
    private async Task SelectSessionAsync(Guid sessionId)
    {
        if (sessionId == CurrentSessionId || !await CanLeaveAsync("切换创作")) return;
        ClearPublishNode();
        PublicActionCards.Clear();
        CurrentSessionId = sessionId;
        IsStarting = false;
        Composer = "";
        ClearPendingChatEntries();
        var session = _store.GetSession(sessionId);
        CurrentTitle = session?.Title ?? "未命名对话";
        Messages.Clear();
        ResetMessageTracking();
        await LoadMessagesAsync(sessionId);
        ApplyDraft(_store.GetDraftBySession(sessionId), true);
        SetStatus("");
        RequestComposerFocus();
        SessionNavigationRequested?.Invoke();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SendAsync()
    {
        if (string.IsNullOrWhiteSpace(Composer) && _pendingEntries.Count == 0) return;

        var text = Composer;
        var sentEntries = _pendingEntries.ToList();
        var request = new AgentRequest(CurrentSessionId, text,
            _pendingEntries.Where(item => item.Reference is not null).Select(item => item.Reference!).ToArray(),
            _pendingEntries.Where(item => item.Asset is not null).Select(item => item.Asset!.Id).ToArray());
        var displayText = string.IsNullOrWhiteSpace(text)
            ? string.Join(" · ", _pendingEntries.Select(e => e.Asset?.OriginalName ?? "参考附件").Take(3))
            : text;

        // 乐观即时上屏：不等本地草稿保存或模型响应就展示用户气泡并清空输入框（参考 Paseo 提交流程）
        var optimistic = new MessageItemViewModel(Guid.NewGuid(), displayText, true, "你", "", null)
        {
            AttachmentText = SummarizeSentAttachments(sentEntries),
        };
        _optimisticUserItems.Add(optimistic);
        Messages.Add(optimistic);
        Composer = "";
        ClearPendingChatEntries();
        SetStatus("");

        // 立即打断当前轮与尚未执行的排队轮次，避免在 SaveNowAsync 期间旧流继续追加文本
        CancelActiveAndQueuedTurns();

        if (!await SaveNowAsync())
        {
            RemoveOptimisticUserItem(optimistic);
            if (string.IsNullOrWhiteSpace(Composer)) Composer = text;
            RestorePendingEntries(sentEntries);
            return;
        }

        await RunTurnSerializedAsync(ct => _agent.SendAsync(request, OnAgentEventAsync, ct), restoreComposerOnError: text, clearComposerEntries: false, optimisticUser: optimistic, restoreEntries: sentEntries);
    }

    private Task RunAgentTurnAsync(AgentRequest request, string? restoreComposerOnError = null, bool clearComposerEntries = true) =>
        RunTurnSerializedAsync(ct => _agent.SendAsync(request, OnAgentEventAsync, ct), restoreComposerOnError, clearComposerEntries);

    private readonly SemaphoreSlim _turnExecutionGate = new(1, 1);
    private readonly List<CancellationTokenSource> _queuedTurnCts = new();
    private int _activeOrQueuedTurns;

    private void CancelActiveAndQueuedTurns()
    {
        _turnCancellation?.Cancel();
        foreach (var queued in _queuedTurnCts) queued.Cancel();
    }

    private async Task RunTurnSerializedAsync(Func<CancellationToken, Task> turnBody, string? restoreComposerOnError, bool clearComposerEntries, MessageItemViewModel? optimisticUser = null, IReadOnlyList<PendingChatEntry>? restoreEntries = null)
    {
        var turnCts = new CancellationTokenSource();
        _queuedTurnCts.Add(turnCts);
        _activeOrQueuedTurns++;
        Busy = true;

        await _turnExecutionGate.WaitAsync();
        _queuedTurnCts.Remove(turnCts);
        CancellationTokenSource? completedCts = null;
        var startedTurnBody = false;
        try
        {
            _turnCancellation = turnCts;
            if (!turnCts.IsCancellationRequested)
            {
                try
                {
                    startedTurnBody = true;
                    await turnBody(turnCts.Token);
                    if (!turnCts.IsCancellationRequested)
                    {
                        if (clearComposerEntries) ClearPendingChatEntries();
                        SetStatus("创作与对话已保存在本机。");
                    }
                }
                catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
                {
                    // 主动停止或被新输入打断：保留已输出部分，不恢复已发送文本、不报红色错误。
                }
                catch (Exception error)
                {
                    // 若本轮尚未把用户消息写入 store，失败回滚：移除未落库乐观气泡并还原输入与附件 chip
                    if (optimisticUser is not null && _optimisticUserItems.Contains(optimisticUser))
                    {
                        RemoveOptimisticUserItem(optimisticUser);
                        RestorePendingEntries(restoreEntries);
                    }
                    if (restoreComposerOnError is not null && string.IsNullOrWhiteSpace(Composer)) Composer = restoreComposerOnError;
                    SetStatus(error.Message, "error");
                }
            }
        }
        finally
        {
            completedCts = turnCts;
            if (ReferenceEquals(_turnCancellation, completedCts)) _turnCancellation = null;
            _turnExecutionGate.Release();
            _activeOrQueuedTurns--;
            if (_activeOrQueuedTurns == 0) Busy = false;

            completedCts.Dispose();
            // 排队期间就被取消、从未进入 agent 的轮次不会写入用户消息，移除其乐观气泡避免幽灵气泡
            if (!startedTurnBody && optimisticUser is not null) RemoveOptimisticUserItem(optimisticUser);
            if (CurrentSessionId is { } id) await LoadMessagesAsync(id);
            RefreshSessions();
            RebuildVariantTabs();
        }
    }

    public bool ShowAdaptCurrentVariant => HasDraft && FindAdaptSource() is not null;
    public bool HasMultipleVariantTabs => VariantTabs.Count > 1;
    public string SyncSourceSummary
    {
        get
        {
            if (_draft is null) return "";
            var primaryId = _store.GetPrimaryDraftId(_draft.CreationId);
            var primary = primaryId is { } pid ? _store.GetDraft(pid) : null;
            return primary is null ? "" : $"同步源（主稿）：{PlatformIds.ShortName(primary.PlatformId)} · {primary.Content.Title}";
        }
    }

    [RelayCommand]
    private async Task OpenSyncPanelAsync()
    {
        if (_draft is null || Busy || VariantTabs.Count < 2) return;
        if (!await SaveNowAsync()) return;
        var primaryId = _store.GetPrimaryDraftId(_draft.CreationId);
        var source = primaryId is { } pid ? _store.GetDraft(pid) : _draft;
        if (source is null) return;

        SyncTargets.Clear();
        foreach (var target in _store.ListDraftsByCreation(_draft.CreationId))
        {
            if (target.Id == source.Id) continue;
            var preview = _creations.PreviewSync(source.Id, target.Id);
            var summary = preview.Changes.Count == 0
                ? "与主稿内容一致"
                : "将更新：" + string.Join("、", preview.Changes.Select(change => change.Label));
            var defaultChoice = preview.HasSourceUpdates && !preview.TargetHasIndependentEdits ? "覆盖同步" : "跳过";
            SyncTargets.Add(new SyncTargetItemViewModel(target.Id, target.PlatformId, PlatformIds.ShortName(target.PlatformId), summary, preview.TargetHasIndependentEdits, defaultChoice));
        }
        OnPropertyChanged(nameof(SyncSourceSummary));
        SyncPanelOpen = true;
    }

    [RelayCommand]
    private void CloseSyncPanel() => SyncPanelOpen = false;

    [RelayCommand]
    private async Task ApplySyncPanelAsync()
    {
        if (_draft is null || Busy) return;
        if (!await SaveNowAsync()) return;
        var primaryId = _store.GetPrimaryDraftId(_draft.CreationId);
        var source = primaryId is { } pid ? _store.GetDraft(pid) : null;
        if (source is null) return;

        var overwritten = 0;
        var errors = new List<string>();
        var adaptTargets = new List<SyncTargetItemViewModel>();
        foreach (var item in SyncTargets.ToArray())
        {
            if (item.SelectedChoice == "跳过") continue;
            var target = _store.GetDraft(item.DraftId);
            if (target is null || target.Status != DraftStatus.Draft)
            {
                errors.Add($"{item.PlatformLabel}版本已锁定或不存在");
                continue;
            }
            if (item.SelectedChoice == "AI 融合改写")
            {
                adaptTargets.Add(item);
                continue;
            }
            try
            {
                _creations.ApplySync(source.Id, target.Id, target.Revision, VariantSyncMode.Overwrite);
                overwritten++;
            }
            catch (Exception error)
            {
                errors.Add($"{item.PlatformLabel}：{error.Message}");
            }
        }

        ApplyDraft(_store.GetDraft(_draft.Id), true);
        RefreshSessions();
        if (adaptTargets.Count == 0 && errors.Count == 0) SyncPanelOpen = false;
        var message = $"已同步覆盖 {overwritten} 个平台版本。";
        if (errors.Count > 0) message += " 未同步：" + string.Join("；", errors);
        SetStatus(message, errors.Count > 0 ? "warning" : "info");

        if (adaptTargets.Count > 0)
        {
            var freshSource = _store.GetDraft(source.Id)!;
            var lines = adaptTargets.Select(t => $"- target_platform=\"{t.PlatformId}\"（draft_id={t.DraftId}）");
            var targetLines = string.Join("\n", lines);
            var prompt = $"""
                请把主稿融合同步到以下平台版本：保留各版本上有价值的独立润色点，同时满足目标平台的字数、话题和配图限制。
                请对每个目标分别调用 upsert_platform_variant（传 target_platform、source_draft_id="{freshSource.Id}" 及改写后的完整字段），不要改动其他版本：
                {targetLines}

                主稿标题：{freshSource.Content.Title}
                主稿正文：
                {freshSource.Content.Body}
                主稿话题：{string.Join("，", freshSource.Content.Topics)}
                """;
            Busy = true;
            await RunAgentTurnAsync(new AgentRequest(CurrentSessionId, prompt, [], freshSource.Content.AssetIds), clearComposerEntries: false);
        }
    }

    [RelayCommand]
    private async Task AdaptCurrentVariantAsync()
    {
        if (_draft is null || Busy || !IsEditorEditable) return;
        if (!await SaveNowAsync()) return;
        var source = FindAdaptSource();
        if (source is null)
        {
            SetStatus("未找到可作为参考的主稿来源版本。", "warning");
            return;
        }
        var target = _draft;
        var cap = CurrentCapability;
        var rules = target.PlatformId == PlatformIds.Twitter
            ? $"正文与 #话题 合计不超过 {cap?.MaxWeightedBodyLength ?? 280} 个加权字符（中文等宽按 2 计），图片最多 {cap?.MaxMediaCount ?? 4} 张，无需标题。"
            : $"标题最多 {cap?.MaxTitleUtf16Length ?? 20} 个 UTF-16 码元，正文与话题合计不超过 {cap?.MaxBodyWithTopicsLength ?? 1000} 字，话题最多 {cap?.MaxTopicCount ?? 10} 个，图片 {cap?.MinMediaCount ?? 1}–{cap?.MaxMediaCount ?? 18} 张。";
        var prompt = $"""
            请将以下源版本改写适配为适合 {target.PlatformId}（{PlatformIds.ShortName(target.PlatformId)}）的版本：{rules}
            请直接调用 upsert_platform_variant（target_platform="{target.PlatformId}", source_draft_id="{source.Id}"）写入改写后的完整内容，不要改动源版本。

            源标题：{source.Content.Title}
            源正文：
            {source.Content.Body}
            源话题：{string.Join("，", source.Content.Topics)}
            """;
        Busy = true;
        await RunAgentTurnAsync(new AgentRequest(CurrentSessionId, prompt, [], source.Content.AssetIds), clearComposerEntries: false);
    }


    private CreationDraft? FindAdaptSource()
    {
        if (_draft is null) return null;
        var primaryId = _store.GetPrimaryDraftId(_draft.CreationId);
        if (primaryId is { } pid && pid != _draft.Id) return _store.GetDraft(pid);
        return _draft.DerivedFromDraftId is { } derivedId ? _store.GetDraft(derivedId) : null;
    }

    private async Task RetryMessageAsync()
    {
        if (Busy || CurrentSessionId is not { } sessionId) return;
        if (!await SaveNowAsync()) return;
        SetStatus("");
        await RunTurnSerializedAsync(ct => _agent.RetryAsync(sessionId, OnAgentEventAsync, ct), restoreComposerOnError: null, clearComposerEntries: false);
    }

    [RelayCommand]
    private void Stop() => CancelActiveAndQueuedTurns();

    [RelayCommand]
    private async Task CreateBlankAsync() => await CreateBlankForPlatformAsync(ResolveDefaultNewDraftPlatform());

    private string ResolveDefaultNewDraftPlatform()
    {
        if (_draft is not null)
        {
            var primaryId = _store.GetPrimaryDraftId(_draft.CreationId);
            var primary = primaryId is { } id ? _store.GetDraft(id) : null;
            return (primary ?? _draft).PlatformId;
        }
        if (CurrentSessionId is { } sid && _store.GetActiveCreationId(sid) is { } creationId)
        {
            var primaryId = _store.GetPrimaryDraftId(creationId);
            var primary = primaryId is { } id ? _store.GetDraft(id) : null;
            if (primary is not null) return primary.PlatformId;
        }
        return PlatformIds.Xiaohongshu;
    }

    private async Task CreateBlankForPlatformAsync(string platformId)
    {
        if (Busy || !await CanLeaveAsync("新建空白创作")) return;
        if (CurrentSessionId is null)
        {
            var session = _store.CreateSession(platformId == PlatformIds.Twitter ? "Twitter 创作" : "未命名创作");
            CurrentSessionId = session.Id;
            IsStarting = false;
        }

        var draft = _creations.CreateBlank(CurrentSessionId.Value, platformId);
        ApplyDraft(draft, true);
        RefreshSessions();
    }

    [RelayCommand]
    private async Task SelectVariantAsync(Guid draftId)
    {
        if (_draft is null || Busy || draftId == _draft.Id) return;
        if (!await SaveNowAsync()) return;
        var target = _store.GetDraft(draftId);
        if (target is null || target.CreationId != _draft.CreationId) return;
        ClearPublishNode();
        ApplyDraft(target, true);
        RefreshSessions();
    }

    public Task<bool> FlushPendingSaveAsync() => SaveNowAsync();

    [RelayCommand]
    private async Task AddChatImagesAsync()
    {
        var paths = await _interactions.PickChatMediaAsync();
        await AttachImageFilesAsync(paths);
    }

    public async Task AttachImageFilesAsync(IEnumerable<string> paths)
    {
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var asset = await _assetStorage.ImportAsync(path, CancellationToken.None);
                _pendingEntries.Add(new PendingChatEntry(Guid.NewGuid(), null, asset));
            }
            catch (Exception error) { errors.Add($"{Path.GetFileName(path)}：{error.Message}"); }
        }
        RebuildPendingChips();
        if (errors.Count > 0) SetStatus("部分附件未能添加：" + string.Join("；", errors), "error");
    }

    [RelayCommand]
    private async Task AddDraftImagesAsync()
    {
        if (_draft is null || !await SaveNowAsync()) return;
        if (Assets.Any(a => a.IsVideo))
        {
            SetStatus("当前草稿包含视频，不能混传图片；请先移除视频后再添加图片。", "warning");
            return;
        }
        var paths = (await _interactions.PickImagesAsync())
            .Where(p => Path.GetExtension(p).ToLowerInvariant() is not ".mp4" and not ".mov").ToArray();
        if (paths.Length == 0) return;
        string? limitMessage = null;
        if (CurrentCapability is { } cap && cap.MaxMediaCount > 0)
        {
            var imageCount = Assets.Count(a => !a.IsVideo);
            var remaining = cap.MaxMediaCount - imageCount;
            if (remaining <= 0)
            {
                SetStatus($"{cap.ShortName} 最多 {cap.MaxMediaCount} 张图片。", "warning");
                return;
            }
            if (paths.Length > remaining)
            {
                paths = paths.Take(remaining).ToArray();
                limitMessage = $"{cap.ShortName} 每条帖子最多 {cap.MaxMediaCount} 张图片，已仅添加可容纳的部分。";
            }
        }
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var result = await _creations.ImportAssetAsync(_draft.Id, path, CancellationToken.None);
                ApplyDraft(result.Draft, true);
            }
            catch (Exception error) { errors.Add($"{Path.GetFileName(path)}：{error.Message}"); }
        }
        NotifyMediaProperties();
        if (errors.Count > 0) SetStatus("笔记配图添加失败：" + string.Join("；", errors), "error");
        else if (limitMessage is not null) SetStatus(limitMessage, "warning");
    }

    [RelayCommand]
    private async Task AddDraftVideosAsync()
    {
        if (_draft is null) return;
        if (!CanAddVideo)
        {
            SetStatus(VideoEntryTooltip, "warning");
            return;
        }
        if (Assets.Any(a => a.IsVideo))
        {
            SetStatus("视频笔记仅支持 1 个视频，当前草稿已有视频；请先移除现有视频后再添加。", "warning");
            return;
        }
        if (Assets.Any(a => !a.IsVideo))
        {
            SetStatus("小红书图片笔记与视频笔记不能混传：请先移除草稿中的全部图片，再添加视频。", "warning");
            return;
        }
        if (!await SaveNowAsync()) return;
        var cap = CurrentCapability!;
        var allowedExts = new HashSet<string>(cap.AllowedVideoExtensions, StringComparer.OrdinalIgnoreCase);
        var maxBytes = cap.MaxVideoBytes > 0 ? cap.MaxVideoBytes : 500L * 1024 * 1024;
        var candidates = (await _interactions.PickVideosAsync()).ToList();
        if (candidates.Count == 0) return;

        var errors = new List<string>();
        var validPaths = new List<string>();
        foreach (var path in candidates)
        {
            if (!allowedExts.Contains(Path.GetExtension(path))) { errors.Add($"{Path.GetFileName(path)}：仅支持 MP4/MOV 视频"); continue; }
            try
            {
                if (new FileInfo(path).Length > maxBytes) { errors.Add($"{Path.GetFileName(path)}：单个视频不能超过 {maxBytes / (1024 * 1024)} MiB"); continue; }
                if (cap.MaxVideoDurationSeconds > 0 || cap.MinVideoDurationSeconds > 0)
                {
                    if (Moko.Publishing.Xiaohongshu.Mp4DurationReader.TryReadSeconds(path) is { } seconds &&
                        (seconds < cap.MinVideoDurationSeconds || seconds > cap.MaxVideoDurationSeconds))
                    {
                        errors.Add($"{Path.GetFileName(path)}：视频时长需在 {cap.MinVideoDurationSeconds:0}-{cap.MaxVideoDurationSeconds:0} 秒之间");
                        continue;
                    }
                }
            }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(path)}：{ex.Message}"); continue; }
            validPaths.Add(path);
        }

        string? limitMessage = null;
        if (validPaths.Count > 1)
        {
            validPaths = validPaths.Take(1).ToList();
            limitMessage = "视频笔记需要且仅需要 1 个视频，已仅导入第一个。";
        }

        foreach (var path in validPaths)
        {
            try
            {
                var result = await _creations.ImportAssetAsync(_draft.Id, path, CancellationToken.None);
                ApplyDraft(result.Draft, true);
            }
            catch (Exception error) { errors.Add($"{Path.GetFileName(path)}：{error.Message}"); }
        }
        NotifyMediaProperties();
        if (errors.Count > 0) SetStatus("视频添加失败：" + string.Join("；", errors), "error");
        else if (limitMessage is not null) SetStatus(limitMessage, "warning");
    }

    [RelayCommand]
    private async Task AddReferencesAsync()
    {
        var paths = await _interactions.PickDocumentsAsync();
        await AttachReferenceFilesAsync(paths);
    }

    public async Task AttachReferenceFilesAsync(IEnumerable<string> paths)
    {
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var currentReferences = _pendingEntries.Where(item => item.Reference is not null).Select(item => item.Reference!).ToList();
                if (currentReferences.Count >= 3) throw new InvalidOperationException("每条消息最多添加 3 份参考文档");
                var text = await File.ReadAllTextAsync(path, new UTF8Encoding(false, true));
                if (currentReferences.Sum(item => item.Text.Length) + text.Length > 24 * 1024) throw new InvalidOperationException("参考文档合计不能超过 24 KB");
                _pendingEntries.Add(new PendingChatEntry(Guid.NewGuid(), new ReferenceAttachment(Path.GetFileName(path), text), null));
            }
            catch (Exception error) { errors.Add($"{Path.GetFileName(path)}：{error.Message}"); }
        }
        RebuildPendingChips();
        if (errors.Count > 0) SetStatus("参考文档添加失败：" + string.Join("；", errors), "error");
    }

    public async Task AttachDroppedPathsAsync(IEnumerable<string> paths)
    {
        var imagePaths = new List<string>();
        var docPaths = new List<string>();
        var errors = new List<string>();
        foreach (var path in paths)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".mp4" or ".mov") imagePaths.Add(path);
            else if (ext is ".md" or ".txt") docPaths.Add(path);
            else errors.Add($"{Path.GetFileName(path)}：仅支持图片、MP4/MOV 视频或 md/txt 参考文档");
        }
        if (imagePaths.Count > 0) await AttachImageFilesAsync(imagePaths);
        if (docPaths.Count > 0) await AttachReferenceFilesAsync(docPaths);
        if (errors.Count > 0) SetStatus("部分拖入文件未添加：" + string.Join("；", errors), "error");
    }

    public async Task AttachClipboardImageAsync(Avalonia.Media.Imaging.Bitmap bitmap)
    {
        var directory = Path.Combine(Path.GetTempPath(), "moko-paste-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "paste-image.png");
        try
        {
            _bitmapSaver.Save(bitmap, path);
            if (!File.Exists(path)) throw new InvalidOperationException("图片写入临时文件失败");
            var asset = await _assetStorage.ImportAsync(path, CancellationToken.None);
            _pendingEntries.Add(new PendingChatEntry(Guid.NewGuid(), null, asset, "粘贴的图片.png"));
            RebuildPendingChips();
        }
        catch (Exception error)
        {
            SetStatus("粘贴图片失败：" + error.Message, "error");
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }

    private void ClearPendingChatEntries()
    {
        _pendingEntries.Clear();
        RebuildPendingChips();
    }

    private void RemovePendingEntry(PendingAttachmentItemViewModel chip)
    {
        _pendingEntries.RemoveAll(entry => entry.Key == chip.Key);
        RebuildPendingChips();
    }

    private void RebuildPendingChips()
    {
        var existing = PendingAttachments.ToDictionary(item => item.Key);
        var target = _pendingEntries.Select(entry =>
        {
            if (existing.TryGetValue(entry.Key, out var chip)) return chip;
            if (entry.Asset is not null)
            {
                var isVideo = IsVideoAsset(entry.Asset);
                Avalonia.Media.Imaging.Bitmap? thumbnail = null;
                if (!isVideo) { try { thumbnail = new Avalonia.Media.Imaging.Bitmap(entry.Asset.Path); } catch { } }
                return new PendingAttachmentItemViewModel(entry.Key, entry.DisplayName ?? entry.Asset.OriginalName, thumbnail, !isVideo, RemovePendingEntry, isVideo);
            }
            return new PendingAttachmentItemViewModel(entry.Key, entry.Reference!.FileName, null, false, RemovePendingEntry);
        }).ToList();

        for (var i = PendingAttachments.Count - 1; i >= 0; i--)
        {
            if (!target.Contains(PendingAttachments[i])) PendingAttachments.RemoveAt(i);
        }
        for (var i = 0; i < target.Count; i++)
        {
            if (i < PendingAttachments.Count && ReferenceEquals(PendingAttachments[i], target[i])) continue;
            var current = PendingAttachments.IndexOf(target[i]);
            if (current >= 0) PendingAttachments.Move(current, i);
            else PendingAttachments.Insert(i, target[i]);
        }

        OnPropertyChanged(nameof(HasPendingAttachments));
        PendingAttachmentText = string.Join(" · ", target.Select(item => item.Name));
    }

    private async Task MoveAssetAsync(Guid assetId, int position)
    {
        if (_draft is null) return;
        await SafeEditAsync(() => Task.FromResult(_creations.MoveAsset(_draft.Id, assetId, position)));
    }

    [RelayCommand]
    private async Task RemoveAssetAsync(Guid assetId)
    {
        if (_draft is null) return;
        await SafeEditAsync(() => Task.FromResult(_creations.RemoveAsset(_draft.Id, assetId)));
    }

    [RelayCommand]
    private async Task UndoAsync()
    {
        if (_draft is null) return;
        await SafeEditAsync(() => Task.FromResult(_creations.UndoLatestAi(_draft.Id)));
    }

    [RelayCommand]
    private async Task CopyDraftAsync()
    {
        if (_draft is null) return;
        try { await CopyDraftFromHistoryAsync(_draft.Id); }
        catch (Exception error) { StatusMessage = error.Message; }
    }

    public async Task OpenDraftFromHistoryAsync(Guid draftId)
    {
        var draft = _store.GetDraft(draftId) ?? throw new InvalidOperationException("原创作不存在或已被移除");
        await SelectSessionAsync(draft.SessionId);
    }

    public async Task CopyDraftFromHistoryAsync(Guid draftId)
    {
        if (Busy || !await CanLeaveAsync("复制为新创作")) return;
        var copied = _creations.Copy(draftId);
        CurrentSessionId = copied.SessionId;
        IsStarting = false;
        Messages.Clear();
        ResetMessageTracking();
        ApplyDraft(copied, true);
        ClearPublishNode();
        PublicActionCards.Clear();
        RefreshSessions();
    }

    public async Task RetryUnsuccessfulFromHistoryAsync(Guid draftId)
    {
        if (Busy) return;
        await OpenDraftFromHistoryAsync(draftId);
        if (_draft is null || Busy) return;
        var creationId = _draft.CreationId;
        var retryDraftIds = _store.ListDraftsByCreation(creationId)
            .Where(d => d.Status == DraftStatus.Draft)
            .Where(d => _store.GetLatestPublishTaskForDraft(d.Id)?.Status is PublishRunStatus.Failed or PublishRunStatus.Cancelled or PublishRunStatus.NeedsHuman)
            .Select(d => d.Id).ToArray();
        if (retryDraftIds.Length == 0)
        {
            SetStatus("当前作品没有处于可编辑状态且未成功发布的平台版本。", "warning");
            return;
        }
        var prepared = _publish.PrepareBatch(creationId, retryDraftIds);
        SetBatchPublishNode(prepared, true);
    }

    public async Task RetryPublishFromHistoryAsync(Guid draftId)
    {
        await OpenDraftFromHistoryAsync(draftId);
        if (_draft?.Id == draftId) await OpenPublishAsync();
    }

    public bool ShowSaveToPlatformDraftButton => ShowScheduleField && !ReadOnly && HasDraft;

    [RelayCommand]
    private async Task SaveToPlatformDraftAsync()
    {
        if (_draft is null || Busy || !await SaveNowAsync()) return;
        SetStatus("正在保存草稿到小红书平台草稿箱（不会发布）…", "info");
        try
        {
            var latest = _store.GetDraft(_draft.Id) ?? _draft;
            var result = await _publish.SaveDraftToPlatformAsync(latest.Id, latest.Revision, CancellationToken.None);
            SetStatus(result.Message ?? "草稿保存流程已结束", result.Status == PublishTaskStatus.Succeeded ? "success" : "warning");
        }
        catch (Exception error)
        {
            SetStatus("保存到平台草稿箱未完成：" + error.Message, "warning");
        }
        OnPropertyChanged(nameof(ShowSaveToPlatformDraftButton));
    }

    [RelayCommand]
    private async Task OpenPublishAsync()
    {
        if (_draft is null || Busy || !await SaveNowAsync()) return;
        try
        {
            var allDraftIds = _store.ListDraftsByCreation(_draft.CreationId).Select(d => d.Id).ToArray();
            var prepared = _publish.PrepareBatch(_draft.CreationId, allDraftIds);
            SetBatchPublishNode(prepared, true);
        }
        catch (Exception error) { StatusMessage = error.Message; }
    }

    private void SetBatchPublishNode(PublishBatchResult prepared, bool manual)
    {
        if (_draft is null) return;
        PublishNode?.Closed -= OnPublishNodeClosed;
        PublishNode?.ViewHistoryRequested -= OnNodeViewHistoryRequested;
        PublishNode?.DisposeNodeResources();
        PublishNode = new PublishNodeViewModel(_publish, _store, _draft, prepared, _platforms, _interactions);
        PublishNode.ViewHistoryRequested += OnNodeViewHistoryRequested;
        HasPublishNode = true;
        PublishNode.Closed += OnPublishNodeClosed;
        InlinePublishExpanded = true;
        ManualPublishOpen = manual;
    }

    [RelayCommand] private void ShowEditMode() { CanvasIsPreview = false; OnPropertyChanged(nameof(ShowEdit)); OnPropertyChanged(nameof(ShowPreview)); }
    [RelayCommand] private void ShowPreviewMode() { CanvasIsPreview = true; OnPropertyChanged(nameof(ShowEdit)); OnPropertyChanged(nameof(ShowPreview)); OnPropertyChanged(nameof(ShowFullPreview)); OnPropertyChanged(nameof(ShowCoverPreview)); }
    [RelayCommand] private void ToggleCoverPreview() { if (IsTwitterDraft) return; PreviewIsCover = !PreviewIsCover; OnPropertyChanged(nameof(ShowFullPreview)); OnPropertyChanged(nameof(ShowCoverPreview)); }
    [RelayCommand] private void ToggleAssistant() { AssistantCollapsed = !AssistantCollapsed; OnPropertyChanged(nameof(ShowSplit)); OnPropertyChanged(nameof(ShowConversationOnly)); OnPropertyChanged(nameof(ShowNoteOnly)); }
    [RelayCommand] private void CloseManualPublish() => ManualPublishOpen = false;
    [RelayCommand] private void ToggleInlinePublishExpanded() => InlinePublishExpanded = !InlinePublishExpanded;

    private void NotifyValidationProperties()
    {
        OnPropertyChanged(nameof(TitleLengthHint));
        OnPropertyChanged(nameof(TitleLengthIsError));
        OnPropertyChanged(nameof(ShowTitleLengthHint));
        OnPropertyChanged(nameof(TopicsCountHint));
        OnPropertyChanged(nameof(TopicsCountIsError));
        OnPropertyChanged(nameof(ShowTopicsCountHint));
        OnPropertyChanged(nameof(ShowContentLengthHint));
        OnPropertyChanged(nameof(ContentLengthHint));
        OnPropertyChanged(nameof(ContentLengthIsError));
    }

    private void RefreshLiveValidation()
    {
        if (_draft is null || _loadingEditor)
        {
            LiveValidationIssues = [];
            NotifyValidationProperties();
            return;
        }
        if (!_platforms.TryGet(_draft.PlatformId, out _))
        {
            LiveValidationIssues = [];
            NotifyValidationProperties();
            return;
        }
        var content = new DraftContent(EditorTitle, EditorBody, EditorTopicList, _draft.Content.AssetIds, CurrentEditorOptions());
        var paths = Assets.Select(item => item.Asset.Path).ToArray();
        LiveValidationIssues = _validator.Validate(_draft.PlatformId, content, paths, _draft.CreationRevision, _draft.Revision)
            .Select(issue => issue.Message).Distinct().ToArray();
        NotifyValidationProperties();
        RefreshCurrentTabValidationBadge();
    }

    private void NotifyMediaProperties()
    {
        OnPropertyChanged(nameof(HasVideoAsset));
        OnPropertyChanged(nameof(CanAddVideo));
        OnPropertyChanged(nameof(VideoEntryTooltip));
        OnPropertyChanged(nameof(AssetHintText));
        OnPropertyChanged(nameof(AssetCoverHint));
    }

    private void NotifyPlatformProperties()
    {
        OnPropertyChanged(nameof(IsTwitterDraft));
        OnPropertyChanged(nameof(ShowTitleField));
        OnPropertyChanged(nameof(ShowCoverLabel));
        OnPropertyChanged(nameof(ShowCoverToggle));
        OnPropertyChanged(nameof(ShowXhsFullPreview));
        OnPropertyChanged(nameof(ShowTwitterPreview));
        OnPropertyChanged(nameof(CoverPreviewFooter));
        OnPropertyChanged(nameof(AssetHintText));
        OnPropertyChanged(nameof(AssetCoverHint));
        OnPropertyChanged(nameof(HasVideoAsset));
        OnPropertyChanged(nameof(CanAddVideo));
        OnPropertyChanged(nameof(VideoEntryTooltip));
        OnPropertyChanged(nameof(TopicsHintText));
        OnPropertyChanged(nameof(ShowScheduleField));
        OnPropertyChanged(nameof(ShowSaveToPlatformDraftButton));
        OnPropertyChanged(nameof(ShowVisibilityField));
        OnPropertyChanged(nameof(ShowDeclarationFields));
        OnPropertyChanged(nameof(ShowCoverField));
        OnPropertyChanged(nameof(ShowLocationField));
        OnPropertyChanged(nameof(ShowMentionsField));
        OnPropertyChanged(nameof(ShowCollectionField));
        OnPropertyChanged(nameof(ShowAccountBindingField));
        NotifyValidationProperties();
    }

    partial void OnEditorTitleChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorBodyChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorTopicsChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
        OnPropertyChanged(nameof(PreviewTopicsText));
    }
    partial void OnEditorScheduleEnabledChanged(bool value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorScheduleTimeTextChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }

    partial void OnSelectedVisibilityChanged(VisibilityChoice value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorOriginalDeclarationChanged(bool value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorAiContentDeclarationChanged(bool value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorRepostSourceChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }

    partial void OnSelectedCoverAssetChanged(CoverAssetChoice? value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorCoverRatioChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorLocationChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorMentionsChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorCollectionNameChanged(string value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }
    partial void OnEditorCreateNewCollectionChanged(bool value)
    {
        ScheduleSave();
        RefreshLiveValidation();
    }

    partial void OnSelectedTargetAccountChanged(PlatformAccountProfile? value)
    {
        if (!_loadingEditor && value?.DefaultOptions is { } defaults)
        {
            if (defaults.Visibility is { } v) SelectedVisibility = VisibilityChoicesList.FirstOrDefault(c => c.Value == v) ?? SelectedVisibility;
            if (defaults.OriginalDeclaration) EditorOriginalDeclaration = true;
            if (defaults.AiContentDeclaration) EditorAiContentDeclaration = true;
            if (defaults.CollectionName is { Length: > 0 } col)
            {
                EditorCollectionName = col;
                EditorCreateNewCollection = defaults.CreateNewCollection;
            }
        }
        OnPropertyChanged(nameof(TargetAccountHint));
        ScheduleSave();
        RefreshLiveValidation();
    }

    public void SaveAccountProfile(PlatformAccountProfile profile)
    {
        var keepId = SelectedTargetAccount?.AccountId;
        _store.SaveAccountProfile(profile);
        RefreshAccountProfiles(keepId);
    }

    private void RefreshAccountProfiles(string? selectAccountId)
    {
        AccountProfiles.Clear();
        foreach (var profile in _store.ListAccountProfiles("xiaohongshu")) AccountProfiles.Add(profile);
        SelectedTargetAccount = selectAccountId is { Length: > 0 } id ? AccountProfiles.FirstOrDefault(p => p.AccountId == id) : null;
    }

    private PlatformDraftOptions? CurrentEditorOptions()
    {
        if (!ShowScheduleField && !ShowVisibilityField && !ShowDeclarationFields && !ShowCoverField && !ShowLocationField && !ShowMentionsField && !ShowCollectionField) return _draft?.Content.Options;
        DateTimeOffset? when = null;
        if (EditorScheduleEnabled && PlatformScheduleTime.TryParseShanghai(EditorScheduleTimeText, out var parsed)) when = parsed;
        return new PlatformDraftOptions(
            ScheduleEnabled: EditorScheduleEnabled,
            ScheduleTime: when,
            Visibility: string.IsNullOrWhiteSpace(SelectedVisibility.Value) ? null : SelectedVisibility.Value,
            OriginalDeclaration: EditorOriginalDeclaration,
            AiContentDeclaration: EditorAiContentDeclaration,
            RepostSource: string.IsNullOrWhiteSpace(EditorRepostSource) ? null : EditorRepostSource.Trim(),
            CoverAssetId: SelectedCoverAsset?.AssetId,
            CoverCropRatio: string.IsNullOrWhiteSpace(EditorCoverRatio) ? null : EditorCoverRatio.Trim(),
            Location: string.IsNullOrWhiteSpace(EditorLocation) ? null : EditorLocation.Trim(),
            Mentions: EditorMentions.Split(new[] { (char)44, (char)65292 }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            CollectionName: string.IsNullOrWhiteSpace(EditorCollectionName) ? null : EditorCollectionName.Trim(),
            CreateNewCollection: EditorCreateNewCollection,
            TargetAccountId: SelectedTargetAccount?.AccountId);
    }
    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditorEditable));
        OnPropertyChanged(nameof(CanAddVideo));
        OnPropertyChanged(nameof(VideoEntryTooltip));
        OnPropertyChanged(nameof(IsEditorLockedByAgent));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(ShowEmptyDraftConversationHint));
    }
    partial void OnHasDraftChanged(bool value)
    {
        NotifyPlatformProperties();
        OnPropertyChanged(nameof(ShowSplit));
        OnPropertyChanged(nameof(ShowConversationOnly));
        OnPropertyChanged(nameof(ShowEdit));
        OnPropertyChanged(nameof(ShowPreview));
        OnPropertyChanged(nameof(ShowFullPreview));
        OnPropertyChanged(nameof(ShowCoverPreview));
        OnPropertyChanged(nameof(ShowEmptyDraftConversationHint));
        OnPropertyChanged(nameof(IsEditorEditable));
        OnPropertyChanged(nameof(IsEditorLockedByAgent));
        OnPropertyChanged(nameof(CanUndo));
    }
    partial void OnCanvasIsPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEdit));
        OnPropertyChanged(nameof(ShowPreview));
        OnPropertyChanged(nameof(ShowFullPreview));
        OnPropertyChanged(nameof(ShowCoverPreview));
        OnPropertyChanged(nameof(ShowCoverToggle));
        OnPropertyChanged(nameof(ShowXhsFullPreview));
        OnPropertyChanged(nameof(ShowTwitterPreview));
    }
    partial void OnPreviewIsCoverChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFullPreview));
        OnPropertyChanged(nameof(ShowCoverPreview));
        OnPropertyChanged(nameof(ShowXhsFullPreview));
        OnPropertyChanged(nameof(ShowTwitterPreview));
    }
    partial void OnReadOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSaveToPlatformDraftButton));
        OnPropertyChanged(nameof(DraftStatusText));
        OnPropertyChanged(nameof(IsEditorEditable));
        OnPropertyChanged(nameof(EditTabLabel));
        OnPropertyChanged(nameof(CanUndo));
    }
    partial void OnManualPublishOpenChanged(bool value) => OnPropertyChanged(nameof(HasInlinePublishNode));
    partial void OnHasPublishNodeChanged(bool value) => OnPropertyChanged(nameof(HasInlinePublishNode));

    public ObservableCollection<PublicActionCardViewModel> PublicActionCards { get; } = new();
    public bool HasPublicActionCards => PublicActionCards.Count > 0;

    private Func<string, string?, CancellationToken, Task<CommentActionResult>> _executePublicActionTicket = null!;
    private Action<string> _cancelPublicActionTicket = null!;

    private void AddPublicActionCard(PublicActionCardInfo info)
    {
        if (PublicActionCards.Any(c => c.Token == info.Token)) return;
        var vm = new PublicActionCardViewModel(info, _executePublicActionTicket, _cancelPublicActionTicket);
        vm.Closed += (_, _) =>
        {
            PublicActionCards.Remove(vm);
        };
        PublicActionCards.Add(vm);
    }

    private async Task OnAgentEventAsync(AgentEvent item)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (item.Type is AgentEventType.UserMessageAppended or AgentEventType.AssistantUpdated or AgentEventType.Completed
                && CurrentSessionId is { } currentId && item.SessionId != currentId)
                return;
            switch (item.Type)
            {
                case AgentEventType.SessionCreated:
                    CurrentSessionId = item.SessionId;
                    IsStarting = false;
                    RefreshSessions();
                    break;
                case AgentEventType.UserMessageAppended:
                    HandleUserMessageAppended(item);
                    break;
                case AgentEventType.AssistantUpdated:
                    UpsertStreamingMessage(item.Text ?? "", item.MessageId, false);
                    break;
                case AgentEventType.DraftChanged when item.Draft is not null:
                    ApplyAgentDraft(item.Draft);
                    break;
                case AgentEventType.PublishPrepared when item.Confirmation is not null && _draft is not null:
                    SetPublishNode(item.Confirmation, false);
                    break;
                case AgentEventType.PublicActionPrepared when item.PublicCard is not null && item.SessionId == CurrentSessionId:
                    AddPublicActionCard(item.PublicCard);
                    break;
                case AgentEventType.Completed:
                    if (item.Text is not null) UpsertStreamingMessage(item.Text, item.MessageId, true);
                    break;
            }
        });
    }

    private void SetPublishNode(PublishConfirmation confirmation, bool manual)
    {
        if (_draft is null) return;
        if (confirmation.BatchId is { } batchId)
        {
            var confirmations = _store.ListPublishConfirmationsByBatch(batchId);
            if (confirmations.Count > 0)
            {
                var confDraftIds = confirmations.Select(c => c.DraftId).ToHashSet();
                var otherDrafts = _store.ListDraftsByCreation(ConfirmationCreationIdOf(confirmations[0]))
                    .Where(d => !confDraftIds.Contains(d.Id))
                    .Select(d => new ExcludedBatchVariant(d.Id, "不在本次 AI 核对范围或已锁定"))
                    .ToList();
                SetBatchPublishNode(new PublishBatchResult(batchId, _store.GetPublishBatch(batchId)!, confirmations, otherDrafts), manual);
                return;
            }
        }
        PublishNode?.Closed -= OnPublishNodeClosed;
        PublishNode?.ViewHistoryRequested -= OnNodeViewHistoryRequested;
        PublishNode?.DisposeNodeResources();
        PublishNode = new PublishNodeViewModel(_publish, _store, _draft, confirmation, _platforms, _interactions);
        PublishNode.ViewHistoryRequested += OnNodeViewHistoryRequested;
        HasPublishNode = true;
        PublishNode.Closed += OnPublishNodeClosed;
        InlinePublishExpanded = true;
        ManualPublishOpen = manual;
    }

    private Guid ConfirmationCreationIdOf(PublishConfirmation confirmation) => _store.GetDraft(confirmation.DraftId)?.CreationId ?? _draft!.CreationId;

    private void OnNodeViewHistoryRequested()
    {
        if (PublishNode is not null)
        {
            PublishNode.ViewHistoryRequested -= OnNodeViewHistoryRequested;
            PublishNode.DisposeNodeResources();
        }
        ClearPublishNode();
        ViewPublishHistoryRequested?.Invoke();
    }

    private void OnPublishNodeClosed()
    {
        if (PublishNode is not null)
        {
            PublishNode.Closed -= OnPublishNodeClosed;
        }
        ClearPublishNode();
    }
    private void ClearPublishNode()
    {
        if (PublishNode is not null)
        {
            PublishNode.Closed -= OnPublishNodeClosed;
            PublishNode.DiscardPendingConfirmation();
            PublishNode.DisposeNodeResources();
        }
        PublishNode = null;
        HasPublishNode = false;
        ManualPublishOpen = false;
    }

    private void OnPublishCompleted(PublishTask task) => Dispatcher.UIThread.Post(() =>
    {
        PublishNode?.OnPublishCompleted(task);
        if (_draft?.Id == task.DraftId) ApplyDraft(_store.GetDraft(task.DraftId), true);
        RefreshSessions();
    });

    private void ApplyDraft(CreationDraft? draft, bool replaceEditor)
    {
        _draft = draft;
        HasDraft = draft is not null;
        ReadOnly = draft?.Status != DraftStatus.Draft && draft is not null;
        OnPropertyChanged(nameof(DraftStatusText));
        OnPropertyChanged(nameof(CurrentCreationId));
        OnPropertyChanged(nameof(SelectedVariantDraftId));
        OnPropertyChanged(nameof(CurrentPlatformId));
        OnPropertyChanged(nameof(ShowVariantTabs));
        OnPropertyChanged(nameof(HasMultipleVariantTabs));
        OnPropertyChanged(nameof(ShowAdaptCurrentVariant));
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(IsEditorEditable));
        OnPropertyChanged(nameof(IsEditorLockedByAgent));
        OnPropertyChanged(nameof(EditTabLabel));
        OnPropertyChanged(nameof(CanUndo));
        if (draft is null)
        {
            Assets.Clear();
            VariantTabs.Clear();
            OnPropertyChanged(nameof(HasAssets));
            RefreshLiveValidation();
            return;
        }
        if (replaceEditor)
        {
            _loadingEditor = true;
            EditorTitle = draft.Content.Title;
            EditorBody = draft.Content.Body;
            EditorTopics = string.Join("，", draft.Content.Topics);
            EditorScheduleEnabled = draft.Content.Options?.ScheduleEnabled ?? false;
            EditorScheduleTimeText = draft.Content.Options?.ScheduleTime is { } scheduleAt ? PlatformScheduleTime.FormatShanghai(scheduleAt) : "";
            SelectedVisibility = VisibilityChoicesList.FirstOrDefault(c => c.Value == (draft.Content.Options?.Visibility ?? "")) ?? VisibilityChoicesList[0];
            EditorOriginalDeclaration = draft.Content.Options?.OriginalDeclaration ?? false;
            EditorAiContentDeclaration = draft.Content.Options?.AiContentDeclaration ?? false;
            EditorRepostSource = draft.Content.Options?.RepostSource ?? "";
            CoverAssetChoices.Clear();
            foreach (var asset in _store.GetAssets(draft.Content.AssetIds))
                if (!IsVideoAsset(asset))
                    CoverAssetChoices.Add(new CoverAssetChoice(asset.Id, $"{Path.GetFileName(asset.OriginalName)}"));
            var wantedCover = draft.Content.Options?.CoverAssetId;
            SelectedCoverAsset = wantedCover is { } cid ? CoverAssetChoices.FirstOrDefault(c => c.AssetId == cid) : null;
            EditorCoverRatio = draft.Content.Options?.CoverCropRatio ?? "";
            EditorLocation = draft.Content.Options?.Location ?? "";
            EditorMentions = string.Join("，", draft.Content.Options?.Mentions ?? []);
            EditorCollectionName = draft.Content.Options?.CollectionName ?? "";
            EditorCreateNewCollection = draft.Content.Options?.CreateNewCollection ?? false;
            RefreshAccountProfiles(draft.Content.Options?.TargetAccountId);
            _loadingEditor = false;
            _editVersion++;
            _savedVersion = _editVersion;
            SaveStatus = "已保存";
        }
        ReconcileAssets(draft);
        OnPropertyChanged(nameof(HasAssets));
        OnPropertyChanged(nameof(CanUndo));
        NotifyPlatformProperties();
        RefreshLiveValidation();
        RebuildVariantTabs();
    }

    private void RefreshCurrentTabValidationBadge()
    {
        foreach (var tab in VariantTabs)
        {
            if (tab.DraftId != _draft?.Id) continue;
            var draft = _store.GetDraft(tab.DraftId);
            var baseStatus = draft?.Status switch
            {
                DraftStatus.Submitted => "已提交",
                DraftStatus.Publishing => "发布中",
                DraftStatus.NeedsHuman => "待核对",
                _ => "草稿",
            };
            tab.StatusText = LiveValidationIssues.Count > 0 ? $"{baseStatus} · 待完善" : baseStatus;
        }
    }

    private void RebuildVariantTabs()
    {
        VariantTabs.Clear();
        OnPropertyChanged(nameof(HasMultipleVariantTabs));
        if (_draft is null) return;
        foreach (var variant in _store.ListDraftsByCreation(_draft.CreationId))
        {
            var baseStatus = variant.Status switch
            {
                DraftStatus.Submitted => "已提交",
                DraftStatus.Publishing => "发布中",
                DraftStatus.NeedsHuman => "待核对",
                _ => "草稿",
            };
            var status = variant.Id == _draft.Id && LiveValidationIssues.Count > 0 ? $"{baseStatus} · 待完善" : baseStatus;
            VariantTabs.Add(new VariantTabItemViewModel(variant.Id, variant.PlatformId, PlatformIds.ShortName(variant.PlatformId), status, variant.Id == _draft.Id));
        }
        OnPropertyChanged(nameof(HasMultipleVariantTabs));
    }

    public void ApplyRemoteDraft(CreationDraft draft) => ApplyDraft(draft, !HasUnsavedLocalEdits);

    private void ApplyAgentDraft(CreationDraft draft)
    {
        if (_draft is not null && draft.SessionId != _draft.SessionId) return;
        if (_draft is null || draft.Id == _draft.Id)
        {
            ApplyRemoteDraft(draft);
            return;
        }
        // AI 改了另一个平台版本：先保存当前编辑，再切换画布到 AI 修改的版本展示结果
        _ = SaveNowAsync().ContinueWith(_ => Dispatcher.UIThread.Post(() => ApplyDraft(_store.GetDraft(draft.Id) ?? draft, true)));
    }

    private void ReconcileAssets(CreationDraft draft)
    {
        var assets = _store.GetAssets(draft.Content.AssetIds);
        var existing = Assets.ToDictionary(item => item.Asset.Id);
        var target = assets.Select((asset, index) =>
        {
            if (existing.TryGetValue(asset.Id, out var item))
            {
                item.Position = index;
                return item;
            }
            return new AssetItemViewModel(asset, index, MoveAssetAsync, RemoveAssetAsync);
        }).ToList();

        for (var index = Assets.Count - 1; index >= 0; index--)
        {
            if (!target.Contains(Assets[index])) Assets.RemoveAt(index);
        }
        for (var index = 0; index < target.Count; index++)
        {
            if (index < Assets.Count && ReferenceEquals(Assets[index], target[index])) continue;
            var currentIndex = Assets.IndexOf(target[index]);
            if (currentIndex >= 0) Assets.Move(currentIndex, index);
            else Assets.Insert(index, target[index]);
        }
    }

    private void ScheduleSave()
    {
        if (_loadingEditor || _draft is null || ReadOnly) return;
        _editVersion++;
        SaveStatus = "保存中…";
        var version = _editVersion;
        _ = SaveAfterDelayAsync(version);
    }

    private async Task SaveAfterDelayAsync(int version)
    {
        try
        {
            await Task.Delay(650);
            if (version == _editVersion) await SaveNowAsync();
        }
        catch (Exception error) { SaveStatus = "保存失败：" + error.Message; OnPropertyChanged(nameof(CanUndo)); }
    }

    private async Task<bool> SaveNowAsync()
    {
        if (_draft is null || ReadOnly || _savedVersion == _editVersion) return true;
        await _saveGate.WaitAsync();
        try
        {
            while (_savedVersion != _editVersion)
            {
                var version = _editVersion;
                var latest = _store.GetDraft(_draft.Id) ?? throw new InvalidOperationException("创作不存在");
                var content = new DraftContent(EditorTitle, EditorBody, EditorTopics.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries), latest.Content.AssetIds, CurrentEditorOptions());
                var updated = _creations.UpdateManually(latest.Id, latest.Revision, content);
                _draft = updated;
                _savedVersion = version;
                SaveStatus = "已保存";
                OnPropertyChanged(nameof(CanUndo));
            }
            RefreshSessions();
            return true;
        }
        catch (Exception error)
        {
            SaveStatus = "保存失败：" + error.Message;
            return false;
        }
        finally { _saveGate.Release(); }
    }

    public Task<bool> PrepareToLeaveAsync() => CanLeaveAsync("退出应用");

    private async Task<bool> CanLeaveAsync(string action)
    {
        if (Busy)
        {
            SetStatus("请等待当前创作完成，或先按 Esc / 点击停止。", "warning");
            return false;
        }
        if (!await SaveNowAsync()) return false;
        if (Composer.Length == 0 && _pendingEntries.Count == 0) return true;
        return await _interactions.ConfirmAsync($"放弃当前输入并{action}？", "未发送的文字、参考文档和待使用图片会被清空；已保存的对话与创作不受影响。", $"放弃并{action}");
    }

    private async Task SafeEditAsync(Func<Task<CreationDraft>> edit)
    {
        try { ApplyDraft(await edit(), true); }
        catch (Exception error) { StatusMessage = error.Message; OnPropertyChanged(nameof(CanUndo)); }
    }

    private void ClearWorkspace()
    {
        ClearPublishNode();
        CurrentSessionId = null;
        CurrentTitle = "新对话";
        IsStarting = true;
        Messages.Clear();
        ResetMessageTracking();
        ApplyDraft(null, true);
        Composer = "";
        ClearPendingChatEntries();
        SetStatus("");
    }

    private void RefreshSessions()
    {
        SyncSessionList(Sessions, _store.ListSessions());
        SyncSessionList(ArchivedSessions, _store.ListArchivedSessions());
        UpdateSessionSelection();
    }

    private void SyncSessionList(ObservableCollection<SessionItemViewModel> target, IReadOnlyList<CreativeSessionSummary> summaries)
    {
        var existing = target.ToDictionary(item => item.Id);
        var next = summaries.Select(summary =>
        {
            if (existing.TryGetValue(summary.Id, out var item))
            {
                item.UpdateSummary(summary);
                return item;
            }
            return new SessionItemViewModel(summary, new AsyncRelayCommand(() => SelectSessionAsync(summary.Id)), RenameSessionItem, ArchiveSessionItemAsync, RestoreSessionItemAsync, DeleteSessionItemAsync);
        }).ToList();

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!next.Contains(target[i])) target.RemoveAt(i);
        }
        for (var i = 0; i < next.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], next[i])) continue;
            var current = target.IndexOf(next[i]);
            if (current >= 0) target.Move(current, i);
            else target.Insert(i, next[i]);
        }
    }

    private void UpdateSessionSelection()
    {
        foreach (var item in Sessions) item.IsSelected = item.Id == CurrentSessionId;
        foreach (var item in ArchivedSessions) item.IsSelected = item.Id == CurrentSessionId;
    }

    private void RenameSessionItem(SessionItemViewModel item, string newTitle)
    {
        if (!string.IsNullOrWhiteSpace(newTitle)) _store.RenameSession(item.Id, newTitle);
        item.IsEditing = false;
        RefreshSessions();
        if (item.Id == CurrentSessionId && _store.GetSession(item.Id) is { } session) CurrentTitle = session.Title;
    }

    private async Task ArchiveSessionItemAsync(SessionItemViewModel item)
    {
        if (item.Id == CurrentSessionId)
        {
            if (!await CanLeaveAsync("归档当前会话")) return;
            _store.SetSessionArchived(item.Id, true);
            ClearWorkspace();
            RefreshSessions();
            RequestComposerFocus();
            return;
        }
        _store.SetSessionArchived(item.Id, true);
        RefreshSessions();
    }

    private async Task DeleteSessionItemAsync(SessionItemViewModel item)
    {
        if (Busy)
        {
            SetStatus("助手正在生成回复，请稍候或先停止后再删除作品。", "warning");
            return;
        }
        if (!await CanLeaveAsync("删除当前作品")) return;
        var confirmed = await _interactions.ConfirmAsync(
            "删除这篇创作？",
            $"将从本机永久删除「{item.Title}」及其全部对话、平台版本、修订快照与本地发布记录，删除后不可恢复。此操作不会撤回或删除已发布到外部平台的内容。",
            "永久删除");
        if (!confirmed) return;
        try
        {
            var wasCurrent = item.Id == CurrentSessionId;
            _store.DeleteSession(item.Id);
            if (wasCurrent) ClearWorkspace();
            RefreshSessions();
            SetStatus("已删除本地创作与相关记录（外部平台已发布内容不受影响）。", "info");
            RequestComposerFocus();
        }
        catch (Exception error)
        {
            SetStatus("删除失败：" + error.Message, "error");
        }
    }

    private Task RestoreSessionItemAsync(SessionItemViewModel item)
    {
        _store.SetSessionArchived(item.Id, false);
        RefreshSessions();
        return Task.CompletedTask;
    }

    private readonly List<MessageItemViewModel> _optimisticUserItems = new();
    private readonly Dictionary<Guid, MessageItemViewModel> _streamingAssistantBubbles = new();
    private MessageItemViewModel? _lastStreamUserBubble;

    private void ResetMessageTracking()
    {
        _optimisticUserItems.Clear();
        _streamingAssistantBubbles.Clear();
        _lastStreamUserBubble = null;
    }

    private static string SummarizeSentAttachments(IReadOnlyList<PendingChatEntry> entries)
    {
        var names = entries.Select(e => e.DisplayName ?? e.Asset?.OriginalName ?? e.Reference?.FileName)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Take(4).ToArray();
        return names.Length == 0 ? "" : string.Join(" · ", names);
    }

    private void RestorePendingEntries(IReadOnlyList<PendingChatEntry>? entries)
    {
        if (entries is null || entries.Count == 0) return;
        var missing = entries.Where(e => _pendingEntries.All(x => x.Key != e.Key)).ToList();
        if (missing.Count == 0) return;
        _pendingEntries.InsertRange(0, missing);
        RebuildPendingChips();
    }

    private string ExtractStoredAttachmentSummary(string? contentJson)
    {
        if (string.IsNullOrWhiteSpace(contentJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            var names = new List<string>();
            if (doc.RootElement.TryGetProperty("references", out var refs) && refs.ValueKind == JsonValueKind.Array)
                foreach (var r in refs.EnumerateArray())
                    if (r.GetString() is { Length: > 0 } rf) names.Add(rf);

            if (doc.RootElement.TryGetProperty("asset_ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
            {
                var guids = ids.EnumerateArray().Select(x => x.GetString()).Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray();
                if (guids.Length > 0)
                    names.AddRange(_store.GetAssets(guids).Select(a => a.OriginalName));
            }
            return names.Count == 0 ? "" : string.Join(" · ", names.Take(4));
        }
        catch (JsonException) { return ""; }
        catch (InvalidOperationException) { return ""; }
    }

    private void RemoveOptimisticUserItem(MessageItemViewModel optimistic)
    {
        _optimisticUserItems.Remove(optimistic);
        Messages.Remove(optimistic);
    }

    private void HandleUserMessageAppended(AgentEvent item)
    {
        var messageId = item.MessageId ?? Guid.NewGuid();
        var text = item.Text ?? "";
        // FIFO 匹配最早的未对账乐观用户气泡：轮次串行执行，事件按同序到达
        var optimistic = _optimisticUserItems.FirstOrDefault(o => Messages.Contains(o));
        if (optimistic is not null)
        {
            _optimisticUserItems.Remove(optimistic);
            var index = Messages.IndexOf(optimistic);
            var official = new MessageItemViewModel(messageId, string.IsNullOrEmpty(text) ? optimistic.Content : text, true, "你", "", null)
            {
                AttachmentText = optimistic.AttachmentText,
            };
            Messages[index] = official;
            _lastStreamUserBubble = official;
            return;
        }

        if (!Messages.Any(m => m.Id == messageId && m.IsUser))
        {
            var official = new MessageItemViewModel(messageId, text, true, "你", "", null);
            Messages.Add(official);
            _lastStreamUserBubble = official;
        }
    }

    private Task LoadMessagesAsync(Guid sessionId)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            LoadMessagesCore(sessionId);
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            try { LoadMessagesCore(sessionId); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private void LoadMessagesCore(Guid sessionId)
    {
        var items = _store.ListMessages(sessionId).Where(m => m.Role != ChatRole.Tool).Select(ToItem).ToList();
        // 保留尚未对账落库的乐观用户气泡（例如旧回合收尾重载时，新一轮用户输入已在排队/刚打断上屏），并放在已持久化消息之后
        var pendingOptimistic = _optimisticUserItems.Where(Messages.Contains).ToList();
        var target = new List<MessageItemViewModel>(items);
        target.AddRange(pendingOptimistic);

        for (var index = 0; index < target.Count; index++)
        {
            var next = target[index];
            if (index < Messages.Count)
            {
                var current = Messages[index];
                if (ReferenceEquals(current, next)) continue;
                if (current.Id == next.Id && current.IsUser == next.IsUser)
                {
                    current.Content = next.Content;
                    current.Status = next.Status;
                    current.AttachmentText = next.AttachmentText;
                }
                else
                {
                    Messages[index] = next;
                }
            }
            else
            {
                Messages.Add(next);
            }
        }
        while (Messages.Count > target.Count) Messages.RemoveAt(Messages.Count - 1);

        for (var i = _optimisticUserItems.Count - 1; i >= 0; i--)
            if (!Messages.Contains(_optimisticUserItems[i])) _optimisticUserItems.RemoveAt(i);
        foreach (var kv in _streamingAssistantBubbles.ToList())
        {
            if (!Messages.Contains(kv.Value) || kv.Value.Id != kv.Key)
                _streamingAssistantBubbles.Remove(kv.Key);
        }
        if (_lastStreamUserBubble is not null && !Messages.Contains(_lastStreamUserBubble))
            _lastStreamUserBubble = null;
    }

    private void UpsertStreamingMessage(string text, Guid? messageId, bool completed)
    {
        if (messageId is { } mid)
        {
            MessageItemViewModel? bubble = null;
            if (_streamingAssistantBubbles.TryGetValue(mid, out var cached) && Messages.Contains(cached) && !cached.IsUser)
                bubble = cached;
            else
            {
                bubble = Messages.FirstOrDefault(m => m.Id == mid && !m.IsUser);
                if (bubble is not null) _streamingAssistantBubbles[mid] = bubble;
            }

            if (bubble is not null)
            {
                bubble.Content = text;
                if (completed)
                {
                    ApplyStoredAssistantStatus(bubble, mid);
                }
                else
                {
                    bubble.Status = "生成中";
                }
                return;
            }

            if (!completed && string.IsNullOrEmpty(text)) return;
            var vm = new MessageItemViewModel(mid, text, false, "Moko", completed ? "" : "生成中", RetryMessageAsync);
            if (completed) ApplyStoredAssistantStatus(vm, mid);

            // 插在当前流对应的用户消息之后，避免打断场景下插到更晚的用户气泡之后或覆盖别人内容
            var insertAfter = _lastStreamUserBubble is not null && Messages.Contains(_lastStreamUserBubble)
                ? Messages.IndexOf(_lastStreamUserBubble)
                : Messages.ToList().FindLastIndex(m => m.IsUser);
            if (insertAfter >= 0) Messages.Insert(insertAfter + 1, vm);
            else Messages.Add(vm);
            _streamingAssistantBubbles[mid] = vm;
            return;
        }

        var last = Messages.LastOrDefault();
        if (last is null || last.IsUser)
        {
            Messages.Add(new MessageItemViewModel(Guid.Empty, text, false, "Moko", "生成中", RetryMessageAsync));
        }
        else
        {
            last.Content = text;
            if (!completed) last.Status = "生成中";
            else last.Status = "";
        }
    }

    private void ApplyStoredAssistantStatus(MessageItemViewModel bubble, Guid messageId)
    {
        var stored = _store.ListMessages(CurrentSessionId ?? Guid.Empty).FirstOrDefault(m => m.Id == messageId);
        bubble.Status = stored?.Status switch
        {
            MessageStatus.Failed => "失败",
            MessageStatus.Stopped => "已停止",
            MessageStatus.Streaming => "生成中",
            _ => "",
        };
    }

    private MessageItemViewModel ToItem(ChatMessage message)
    {
        var status = message.Status switch { MessageStatus.Failed => "失败", MessageStatus.Stopped => "已停止", MessageStatus.Streaming => "生成中", _ => "" };
        var canRetry = message.Role == ChatRole.Assistant && message.Status is MessageStatus.Failed or MessageStatus.Stopped;
        var item = new MessageItemViewModel(message.Id, message.Content, message.Role == ChatRole.User, message.Role == ChatRole.User ? "你" : "Moko", status, canRetry ? RetryMessageAsync : null);
        if (message.Role == ChatRole.User) item.AttachmentText = ExtractStoredAttachmentSummary(message.ContentJson);
        return item;
    }


    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _publish.PublishCompleted -= OnPublishCompleted;
        CancelActiveAndQueuedTurns();
        _saveGate.Dispose();
    }
}
