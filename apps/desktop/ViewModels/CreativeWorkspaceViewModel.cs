using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Domain;

namespace Moko.Desktop.ViewModels;

public sealed partial class CreativeWorkspaceViewModel : ViewModelBase, IDisposable
{
    private readonly IMokoStore _store;
    private readonly CreationService _creations;
    private readonly IAssetStorage _assetStorage;
    private readonly CreativeAgent _agent;
    private readonly PublishService _publish;
    private readonly IUserInteractions _interactions;
    private readonly List<ReferenceAttachment> _references = [];
    private readonly List<LocalAsset> _pendingAssets = [];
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
        IUserInteractions interactions)
    {
        _store = store;
        _creations = creations;
        _assetStorage = assetStorage;
        _agent = agent;
        _publish = publish;
        _interactions = interactions;
        _publish.PublishCompleted += OnPublishCompleted;
        RefreshSessions();
    }

    public event Action? SettingsRequested;

    public ObservableCollection<SessionItemViewModel> Sessions { get; } = [];
    public ObservableCollection<MessageItemViewModel> Messages { get; } = [];
    public ObservableCollection<AssetItemViewModel> Assets { get; } = [];

    [ObservableProperty] private Guid? _currentSessionId;
    [ObservableProperty] private string _currentTitle = "新对话";
    [ObservableProperty] private bool _isStarting = true;
    [ObservableProperty] private bool _hasDraft;
    [ObservableProperty] private bool _assistantCollapsed;
    [ObservableProperty] private bool _canvasIsPreview;
    [ObservableProperty] private bool _previewIsCover;
    [ObservableProperty] private bool _historyCollapsed;
    [ObservableProperty] private string _composer = "";
    [ObservableProperty] private string _statusMessage = "可以讨论选题，也可以直接让助手写一篇笔记。";
    [ObservableProperty] private string _saveStatus = "";
    [ObservableProperty] private string _editorTitle = "";
    [ObservableProperty] private string _editorBody = "";
    [ObservableProperty] private string _editorTopics = "";
    [ObservableProperty] private string _pendingAttachmentText = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _readOnly;
    [ObservableProperty] private PublishNodeViewModel? _publishNode;
    [ObservableProperty] private bool _manualPublishOpen;
    [ObservableProperty] private bool _hasPublishNode;

    public bool ShowSplit => HasDraft && !AssistantCollapsed;
    public bool ShowConversationOnly => !HasDraft;
    public bool ShowNoteOnly => HasDraft && AssistantCollapsed;
    public bool ShowEdit => HasDraft && !CanvasIsPreview;
    public bool ShowPreview => HasDraft && CanvasIsPreview;
    public bool ShowFullPreview => ShowPreview && !PreviewIsCover;
    public bool ShowCoverPreview => ShowPreview && PreviewIsCover;
    public bool HasAssets => Assets.Count > 0;
    public string DraftStatusText => _draft?.Status switch
    {
        DraftStatus.Submitted => "已提交 · 只读",
        DraftStatus.Publishing => "发布中 · 已锁定",
        DraftStatus.NeedsHuman => "需要人工核对 · 已锁定",
        _ => "小红书草稿",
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

    [RelayCommand]
    private async Task NewConversationAsync()
    {
        if (!await CanLeaveAsync("新建对话")) return;
        ClearWorkspace();
        RefreshSessions();
    }

    [RelayCommand]
    private async Task SelectSessionAsync(Guid sessionId)
    {
        if (sessionId == CurrentSessionId || !await CanLeaveAsync("切换创作")) return;
        ClearPublishNode();
        CurrentSessionId = sessionId;
        IsStarting = false;
        Composer = "";
        _references.Clear();
        _pendingAssets.Clear();
        UpdatePendingAttachments();
        var session = _store.GetSession(sessionId);
        CurrentTitle = session?.Title ?? "未命名对话";
        Messages.Clear();
        foreach (var message in _store.ListMessages(sessionId)) Messages.Add(ToItem(message));
        ApplyDraft(_store.GetDraftBySession(sessionId), true);
        StatusMessage = "已恢复本地创作。";
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (Busy || (string.IsNullOrWhiteSpace(Composer) && _references.Count == 0)) return;
        if (!await SaveNowAsync()) return;
        var text = Composer;
        var request = new AgentRequest(CurrentSessionId, text, _references.ToArray(), _pendingAssets.Select(asset => asset.Id).ToArray());
        Busy = true;
        StatusMessage = "助手正在思考…";
        Composer = "";
        _turnCancellation = new CancellationTokenSource();
        try
        {
            await _agent.SendAsync(request, OnAgentEventAsync, _turnCancellation.Token);
            _references.Clear();
            _pendingAssets.Clear();
            UpdatePendingAttachments();
            StatusMessage = "创作与对话已保存在本机。";
        }
        catch (Exception error)
        {
            if (string.IsNullOrWhiteSpace(Composer)) Composer = text;
            StatusMessage = error.Message;
        }
        finally
        {
            Busy = false;
            _turnCancellation?.Dispose();
            _turnCancellation = null;
            if (CurrentSessionId is { } id) await LoadMessagesAsync(id);
            RefreshSessions();
        }
    }

    [RelayCommand]
    private void Stop() => _turnCancellation?.Cancel();

    [RelayCommand]
    private async Task CreateBlankAsync()
    {
        if (Busy || HasDraft || !await CanLeaveAsync("新建空白创作")) return;
        if (CurrentSessionId is null)
        {
            var session = _store.CreateSession("未命名创作");
            CurrentSessionId = session.Id;
            IsStarting = false;
        }
        ApplyDraft(_creations.CreateBlank(CurrentSessionId.Value), true);
        RefreshSessions();
    }

    [RelayCommand]
    private async Task AddImagesAsync()
    {
        if (!await SaveNowAsync()) return;
        var paths = await _interactions.PickImagesAsync();
        foreach (var path in paths)
        {
            try
            {
                if (_draft is not null)
                {
                    var result = await _creations.ImportAssetAsync(_draft.Id, path, CancellationToken.None);
                    ApplyDraft(result.Draft, true);
                }
                else
                {
                    _pendingAssets.Add(await _assetStorage.ImportAsync(path, CancellationToken.None));
                }
            }
            catch (Exception error) { StatusMessage = error.Message; }
        }
        UpdatePendingAttachments();
    }

    [RelayCommand]
    private async Task AddReferencesAsync()
    {
        var paths = await _interactions.PickDocumentsAsync();
        foreach (var path in paths)
        {
            try
            {
                if (_references.Count >= 3) throw new InvalidOperationException("每条消息最多添加 3 份参考文档");
                var text = await File.ReadAllTextAsync(path, new UTF8Encoding(false, true));
                if (_references.Sum(item => item.Text.Length) + text.Length > 24 * 1024) throw new InvalidOperationException("参考文档合计不能超过 24 KB");
                _references.Add(new ReferenceAttachment(Path.GetFileName(path), text));
            }
            catch (Exception error) { StatusMessage = $"无法读取 {Path.GetFileName(path)}：{error.Message}"; }
        }
        UpdatePendingAttachments();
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
        ApplyDraft(copied, true);
        ClearPublishNode();
        RefreshSessions();
    }

    public async Task RetryPublishFromHistoryAsync(Guid draftId)
    {
        await OpenDraftFromHistoryAsync(draftId);
        if (_draft?.Id == draftId) await OpenPublishAsync();
    }

    [RelayCommand]
    private async Task OpenPublishAsync()
    {
        if (_draft is null || ReadOnly || Busy || !await SaveNowAsync()) return;
        try
        {
            var confirmation = _publish.Prepare(_draft.Id, _draft.Revision);
            SetPublishNode(confirmation, true);
        }
        catch (Exception error) { StatusMessage = error.Message; }
    }

    [RelayCommand] private void ShowEditMode() { CanvasIsPreview = false; OnPropertyChanged(nameof(ShowEdit)); OnPropertyChanged(nameof(ShowPreview)); }
    [RelayCommand] private void ShowPreviewMode() { CanvasIsPreview = true; OnPropertyChanged(nameof(ShowEdit)); OnPropertyChanged(nameof(ShowPreview)); OnPropertyChanged(nameof(ShowFullPreview)); OnPropertyChanged(nameof(ShowCoverPreview)); }
    [RelayCommand] private void ToggleCoverPreview() { PreviewIsCover = !PreviewIsCover; OnPropertyChanged(nameof(ShowFullPreview)); OnPropertyChanged(nameof(ShowCoverPreview)); }
    [RelayCommand] private void ToggleAssistant() { AssistantCollapsed = !AssistantCollapsed; OnPropertyChanged(nameof(ShowSplit)); OnPropertyChanged(nameof(ShowConversationOnly)); OnPropertyChanged(nameof(ShowNoteOnly)); }
    [RelayCommand] private void CloseManualPublish() => ManualPublishOpen = false;

    partial void OnEditorTitleChanged(string value) => ScheduleSave();
    partial void OnEditorBodyChanged(string value) => ScheduleSave();
    partial void OnEditorTopicsChanged(string value) => ScheduleSave();
    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditorEditable));
        OnPropertyChanged(nameof(IsEditorLockedByAgent));
        OnPropertyChanged(nameof(CanUndo));
    }
    partial void OnHasDraftChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSplit));
        OnPropertyChanged(nameof(ShowConversationOnly));
        OnPropertyChanged(nameof(ShowEdit));
        OnPropertyChanged(nameof(ShowPreview));
        OnPropertyChanged(nameof(ShowFullPreview));
        OnPropertyChanged(nameof(ShowCoverPreview));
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
    }
    partial void OnPreviewIsCoverChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFullPreview));
        OnPropertyChanged(nameof(ShowCoverPreview));
    }
    partial void OnReadOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(DraftStatusText));
        OnPropertyChanged(nameof(IsEditorEditable));
        OnPropertyChanged(nameof(EditTabLabel));
        OnPropertyChanged(nameof(CanUndo));
    }
    partial void OnManualPublishOpenChanged(bool value) => OnPropertyChanged(nameof(HasInlinePublishNode));
    partial void OnHasPublishNodeChanged(bool value) => OnPropertyChanged(nameof(HasInlinePublishNode));

    private async Task OnAgentEventAsync(AgentEvent item)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            switch (item.Type)
            {
                case AgentEventType.SessionCreated:
                    CurrentSessionId = item.SessionId;
                    IsStarting = false;
                    RefreshSessions();
                    break;
                case AgentEventType.AssistantUpdated:
                    UpsertStreamingMessage(item.Text ?? "");
                    break;
                case AgentEventType.DraftChanged when item.Draft is not null:
                    ApplyRemoteDraft(item.Draft);
                    break;
                case AgentEventType.PublishPrepared when item.Confirmation is not null && _draft is not null:
                    SetPublishNode(item.Confirmation, false);
                    break;
                case AgentEventType.Completed:
                    if (item.Text is not null) UpsertStreamingMessage(item.Text);
                    break;
            }
        });
    }

    private void SetPublishNode(PublishConfirmation confirmation, bool manual)
    {
        if (_draft is null) return;
        PublishNode?.Closed -= OnPublishNodeClosed;
        PublishNode = new PublishNodeViewModel(_publish, _store, _draft, confirmation);
        PublishNode.SettingsRequested += OpenBrowserSettingsFromPublish;
        HasPublishNode = true;
        PublishNode.Closed += OnPublishNodeClosed;
        ManualPublishOpen = manual;
    }

    private void OpenBrowserSettingsFromPublish()
    {
        PublishNode?.CancelCommand.Execute(null);
        SettingsRequested?.Invoke();
    }

    private void OnPublishNodeClosed()
    {
        if (PublishNode is not null)
        {
            PublishNode.SettingsRequested -= OpenBrowserSettingsFromPublish;
            PublishNode.Closed -= OnPublishNodeClosed;
        }
        ClearPublishNode();
    }
    private void ClearPublishNode()
    {
        if (PublishNode is not null)
        {
            PublishNode.SettingsRequested -= OpenBrowserSettingsFromPublish;
            PublishNode.Closed -= OnPublishNodeClosed;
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
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(IsEditorEditable));
        OnPropertyChanged(nameof(IsEditorLockedByAgent));
        OnPropertyChanged(nameof(EditTabLabel));
        OnPropertyChanged(nameof(CanUndo));
        if (draft is null)
        {
            Assets.Clear();
            OnPropertyChanged(nameof(HasAssets));
            return;
        }
        if (replaceEditor)
        {
            _loadingEditor = true;
            EditorTitle = draft.Content.Title;
            EditorBody = draft.Content.Body;
            EditorTopics = string.Join("，", draft.Content.Topics);
            _loadingEditor = false;
            _editVersion++;
            _savedVersion = _editVersion;
            SaveStatus = "已保存";
        }
        ReconcileAssets(draft);
        OnPropertyChanged(nameof(HasAssets));
        OnPropertyChanged(nameof(CanUndo));
    }

    public void ApplyRemoteDraft(CreationDraft draft) => ApplyDraft(draft, !HasUnsavedLocalEdits);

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
                var content = new DraftContent(EditorTitle, EditorBody, EditorTopics.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries), latest.Content.AssetIds);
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
            StatusMessage = "请等待当前创作完成，或先停止。";
            return false;
        }
        if (!await SaveNowAsync()) return false;
        if (Composer.Length == 0 && _references.Count == 0 && _pendingAssets.Count == 0) return true;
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
        ApplyDraft(null, true);
        Composer = "";
        _references.Clear();
        _pendingAssets.Clear();
        UpdatePendingAttachments();
        StatusMessage = "可以讨论选题，也可以直接让助手写一篇笔记。";
    }

    private void RefreshSessions()
    {
        Sessions.Clear();
        foreach (var summary in _store.ListSessions()) Sessions.Add(new SessionItemViewModel(summary, new AsyncRelayCommand(() => SelectSessionAsync(summary.Id))));
    }

    private Task LoadMessagesAsync(Guid sessionId)
    {
        Messages.Clear();
        foreach (var message in _store.ListMessages(sessionId)) Messages.Add(ToItem(message));
        return Task.CompletedTask;
    }

    private void UpsertStreamingMessage(string text)
    {
        var last = Messages.LastOrDefault();
        if (last is null || last.IsUser) Messages.Add(new MessageItemViewModel(Guid.Empty, text, false, "助手", "生成中"));
        else Messages[^1] = last with { Content = text, Status = "生成中" };
    }

    private static MessageItemViewModel ToItem(ChatMessage message) => new(
        message.Id, message.Content, message.Role == ChatRole.User, message.Role == ChatRole.User ? "你" : "助手",
        message.Status switch { MessageStatus.Failed => "失败", MessageStatus.Stopped => "已停止", MessageStatus.Streaming => "生成中", _ => "" });

    private void UpdatePendingAttachments()
    {
        var parts = _references.Select(item => item.FileName).Concat(_pendingAssets.Select(item => item.OriginalName)).ToArray();
        PendingAttachmentText = parts.Length == 0 ? "" : "待发送：" + string.Join(" · ", parts);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _publish.PublishCompleted -= OnPublishCompleted;
        _turnCancellation?.Cancel();
        _saveGate.Dispose();
    }
}
