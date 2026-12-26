using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Desktop.ViewModels;

public enum PublishHistoryFilter
{
    All,
    Attention,
    Submitted,
    Incomplete,
}

public sealed partial class PublishHistoryViewModel : ViewModelBase, IDisposable
{
    private readonly IMokoStore _store;
    private readonly PublishService _publish;
    private readonly IUserInteractions _interactions;
    private IReadOnlyList<PublishTaskItem> _allItems = [];
    private Guid? _selectedTaskId;
    private readonly IExternalUrlOpener? _urlOpener;
    private bool _disposed;

    public PublishHistoryViewModel(IMokoStore store, PublishService publish, IUserInteractions interactions, IExternalUrlOpener? urlOpener = null)
    {
        _store = store;
        _publish = publish;
        _interactions = interactions;
        _urlOpener = urlOpener;
        _publish.PublishCompleted += OnPublishCompleted;
        _publish.TaskProgressed += OnTaskProgressed;
        Refresh();
    }

    public ObservableCollection<PublishTaskItem> Tasks { get; } = [];
    public ObservableCollection<PublishCreationGroupViewModel> Groups { get; } = [];
    [ObservableProperty] private bool _groupByWork = true;

    [ObservableProperty] private string _status = "本地发布记录";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private PublishHistoryFilter _selectedFilter = PublishHistoryFilter.All;
    [ObservableProperty] private PublishTaskItem? _selectedTask;
    [ObservableProperty] private PublishTaskDetailItem? _selectedDetail;
    [ObservableProperty] private bool _showTimeline;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _actionError = "";
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _attentionCount;
    [ObservableProperty] private int _submittedCount;
    [ObservableProperty] private int _incompleteCount;

    public bool IsAllFilter => SelectedFilter == PublishHistoryFilter.All;
    public bool IsAttentionFilter => SelectedFilter == PublishHistoryFilter.Attention;
    public bool IsSubmittedFilter => SelectedFilter == PublishHistoryFilter.Submitted;
    public bool IsIncompleteFilter => SelectedFilter == PublishHistoryFilter.Incomplete;
    public bool ShowContent => !ShowTimeline;
    public bool HasFilteredTasks => Tasks.Count > 0;
    public string EmptyText => TotalCount == 0 ? "还没有发布记录\n完成一次发布后，可以在这里查看内容快照与执行过程。" : "没有符合条件的记录\n试试其他状态或搜索词。";

    public Func<Guid, Task>? OpenDraftRequested { get; set; }
    public Func<Guid, Task>? CopyDraftRequested { get; set; }
    public Func<Guid, Task>? RetryPublishRequested { get; set; }
    public Func<Guid, Task>? RetryUnsuccessfulBatchRequested { get; set; }

    [RelayCommand]
    private void Refresh()
    {
        var selectedId = SelectedTask?.Id;
        var overviews = _store.ListPublishTaskOverviews(500);
        var coverIds = overviews.Select(item => item.Confirmation.Snapshot.AssetIds.FirstOrDefault()).Where(id => id != Guid.Empty).ToArray();
        var covers = _store.GetAssets(coverIds).ToDictionary(asset => asset.Id);
        _allItems = overviews.Select(overview => new PublishTaskItem(overview, overview.Confirmation.Snapshot.AssetIds.FirstOrDefault() is { } id && covers.TryGetValue(id, out var cover) ? cover : null)).ToArray();
        TotalCount = _allItems.Count;
        AttentionCount = _allItems.Count(item => IsAttention(item.Task.Status));
        SubmittedCount = _allItems.Count(item => item.Task.Status == PublishRunStatus.Submitted);
        IncompleteCount = _allItems.Count(item => item.Task.Status is PublishRunStatus.Failed or PublishRunStatus.Cancelled);
        Status = TotalCount == 0 ? "发布内容、账号与执行过程都会保存在本机" : $"共 {TotalCount} 条记录 · {AttentionCount} 条需跟进";
        ApplyFilter(selectedId);
    }

    [RelayCommand]
    private void SelectFilter(PublishHistoryFilter filter) => SelectedFilter = filter;

    [RelayCommand]
    private void ShowContentTab() => ShowTimeline = false;

    [RelayCommand]
    private void ShowTimelineTab() => ShowTimeline = true;

    [RelayCommand]
    private async Task OpenDraftAsync() => await RunActionAsync(OpenDraftRequested);

    [RelayCommand]
    private async Task CopyDraftAsync() => await RunActionAsync(CopyDraftRequested);

    [RelayCommand]
    private async Task RetryPublishAsync()
    {
        if (SelectedTask is not { CanRetry: true } task || Busy) return;
        Busy = true;
        ActionError = "";
        try
        {
            if (task.CommitAttempted && !await _interactions.ConfirmAsync(
                    "先核对平台发布结果",
                    "这次任务已经尝试过最终提交。请确认对应平台没有发布相同内容；如果已经发布，请勿重复提交。",
                    "已核对，打开发布检查")) return;
            if (RetryPublishRequested is not null) await RetryPublishRequested(task.DraftId);
        }
        catch (Exception error) { ActionError = error.Message; }
        finally { Busy = false; }
    }

    [RelayCommand]
    private async Task RetryUnsuccessfulBatchAsync()
    {
        if (SelectedTask is not { CanRetry: true } task || Busy || RetryUnsuccessfulBatchRequested is null) return;
        Busy = true;
        ActionError = "";
        try { await RetryUnsuccessfulBatchRequested(task.DraftId); }
        catch (Exception error) { ActionError = error.Message; }
        finally { Busy = false; }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter(SelectedTask?.Id);

    partial void OnSelectedFilterChanged(PublishHistoryFilter value)
    {
        OnPropertyChanged(nameof(IsAllFilter));
        OnPropertyChanged(nameof(IsAttentionFilter));
        OnPropertyChanged(nameof(IsSubmittedFilter));
        OnPropertyChanged(nameof(IsIncompleteFilter));
        ApplyFilter(SelectedTask?.Id);
    }

    partial void OnShowTimelineChanged(bool value) => OnPropertyChanged(nameof(ShowContent));

    partial void OnSelectedTaskChanged(PublishTaskItem? value)
    {
        ActionError = "";
        var sameTask = _selectedTaskId == value?.Id;
        _selectedTaskId = value?.Id;
        if (!sameTask) ShowTimeline = false;
        SelectedDetail = value is null ? null : LoadDetail(value.Id);
    }

    private PublishTaskDetailItem LoadDetail(Guid taskId)
    {
        var detail = _store.GetPublishTaskDetail(taskId) ?? throw new InvalidOperationException("发布记录不存在");
        return new PublishTaskDetailItem(detail);
    }

    private async Task RunActionAsync(Func<Guid, Task>? action)
    {
        if (SelectedTask is null || action is null || Busy) return;
        Busy = true;
        ActionError = "";
        try { await action(SelectedTask.DraftId); }
        catch (Exception error) { ActionError = error.Message; }
        finally { Busy = false; }
    }

    private void ApplyFilter(Guid? selectedId)
    {
        var matches = _allItems.Where(MatchesFilter).Where(MatchesSearch).ToArray();
        Tasks.Clear();
        foreach (var item in matches) Tasks.Add(item);
        RebuildGroups(matches);
        OnPropertyChanged(nameof(HasFilteredTasks));
        OnPropertyChanged(nameof(EmptyText));
        SelectedTask = matches.FirstOrDefault(item => item.Id == selectedId) ?? matches.FirstOrDefault();
        if (SelectedTask is null) SelectedDetail = null;
    }

    private bool MatchesFilter(PublishTaskItem item) => SelectedFilter switch
    {
        PublishHistoryFilter.Attention => IsAttention(item.Task.Status),
        PublishHistoryFilter.Submitted => item.Task.Status == PublishRunStatus.Submitted,
        PublishHistoryFilter.Incomplete => item.Task.Status is PublishRunStatus.Failed or PublishRunStatus.Cancelled,
        _ => true,
    };

    private bool MatchesSearch(PublishTaskItem item)
    {
        if (string.IsNullOrWhiteSpace(SearchText)) return true;
        var query = SearchText.Trim();
        return item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.Body.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.TargetName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.Id.ToString().Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAttention(PublishRunStatus status) => status is PublishRunStatus.Queued or PublishRunStatus.Running or PublishRunStatus.NeedsHuman or PublishRunStatus.RecordFailed;

    private void OnPublishCompleted(PublishTask task) => Dispatcher.UIThread.Post(Refresh);
    private void OnTaskProgressed(PublishTask task) => Dispatcher.UIThread.Post(() => { if (!_disposed) Refresh(); });

    [RelayCommand]
    private void ToggleGroupMode() => GroupByWork = !GroupByWork;

    [RelayCommand]
    private async Task OpenPublishedUrlAsync()
    {
        var url = SelectedTask?.Task.PublishedUrl;
        if (!PublishTaskItem.IsSafeHttpUrl(url))
        {
            ActionError = "当前记录没有可安全打开的作品链接（仅支持 http/https 链接）。";
            return;
        }
        ActionError = "";
        try
        {
            await (_urlOpener ?? new ShellExternalUrlOpener()).OpenAsync(url!);
        }
        catch (Exception error) { ActionError = error.Message; }
    }

    private void RebuildGroups(IReadOnlyList<PublishTaskItem> matches)
    {
        Groups.Clear();
        var creationCache = new Dictionary<Guid, Guid>();
        foreach (var group in matches.GroupBy(item =>
        {
            if (creationCache.TryGetValue(item.DraftId, out var cached)) return cached;
            var creationId = _store.GetDraft(item.DraftId)?.CreationId ?? item.DraftId;
            creationCache[item.DraftId] = creationId;
            return creationId;
        }))
        {
            var items = group.ToArray();
            var perPlatform = items.GroupBy(i => i.Task.PlatformId).Select(g => $"{PlatformIds.ShortName(g.Key)} {StatusText(g.First().Task.Status)}（{g.First().TargetName} · {g.First().CreatedAt}）");
            var summary = string.Join(" · ", perPlatform);
            Groups.Add(new PublishCreationGroupViewModel(group.Key, items[0].Title, summary, items));
        }
    }

    public sealed record PublishCreationGroupViewModel(Guid CreationId, string Title, string SummaryText, IReadOnlyList<PublishTaskItem> Items);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _publish.PublishCompleted -= OnPublishCompleted;
        _publish.TaskProgressed -= OnTaskProgressed;
    }

    public static string StatusText(PublishRunStatus status) => status switch
    {
        PublishRunStatus.Queued => "等待执行",
        PublishRunStatus.Running => "执行中",
        PublishRunStatus.NeedsHuman => "需要人工核对",
        PublishRunStatus.Submitted => "已提交",
        PublishRunStatus.Failed => "发布失败",
        PublishRunStatus.Cancelled => "已取消",
        PublishRunStatus.RecordFailed => "已提交 · 本地归档失败",
        _ => status.ToString(),
    };
}

public sealed class PublishTaskItem
{
    public PublishTaskItem(PublishTaskOverview overview, LocalAsset? cover)
    {
        Overview = overview;
        if (cover is not null)
        {
            try { Cover = new Bitmap(cover.Path); } catch { }
        }
    }

    public PublishTaskOverview Overview { get; }
    public PublishTask Task => Overview.Task;
    public Guid Id => Task.Id;
    public Guid DraftId => Task.DraftId;
    public string Title => SnapshotTitle(Overview.Confirmation.Snapshot);
    public string Body => Overview.Confirmation.Snapshot.Body;
    public string Platform => PlatformIds.DisplayName(Task.PlatformId);
    public string TargetName => Overview.Confirmation.Target.DisplayName;
    public string Status => PublishHistoryViewModel.StatusText(Task.Status);
    public string CreatedAt => Task.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string UpdatedAt => Task.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");
    public string Message => Task.Message ?? "发布内容快照与执行记录已保存在本机。";
    public bool CommitAttempted => Task.CommitAttempted;
    public bool ShowCommitWarning => Task.CommitAttempted && Task.Status is not (PublishRunStatus.Submitted or PublishRunStatus.RecordFailed);
    public bool CanRetry => Task.Status is PublishRunStatus.Failed or PublishRunStatus.Cancelled or PublishRunStatus.NeedsHuman;
    public string? PublishedUrl => Task.PublishedUrl;
    public bool CanOpenPublishedUrl => IsSafeHttpUrl(PublishedUrl);
    public bool IsSubmitted => Task.Status == PublishRunStatus.Submitted;
    public string PlatformStatusText => FormatPlatformStatus(Task.PlatformStatus);
    public bool ShowPlatformStatus => PlatformStatusText.Length > 0;

    internal static string FormatPlatformStatus(string? status) => status switch
    {
        "published" => "平台状态：已发布",
        "reviewing" => "平台状态：审核中",
        "rejected" => "平台状态：审核未通过",
        "scheduled" => "平台状态：定时中",
        _ => "",
    };

    public static bool IsSafeHttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");
    public bool IsAttention => Task.Status is PublishRunStatus.Queued or PublishRunStatus.Running or PublishRunStatus.NeedsHuman or PublishRunStatus.RecordFailed;
    public bool IsIncomplete => Task.Status is PublishRunStatus.Failed or PublishRunStatus.Cancelled;
    public Bitmap? Cover { get; }

    internal static string SnapshotTitle(DraftContent snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.Title)) return snapshot.Title;
        var singleLine = string.Join(' ', snapshot.Body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (singleLine.Length == 0) return "未命名创作";
        return singleLine.Length <= 32 ? singleLine : singleLine[..32] + "…";
    }
}

public sealed class PublishTaskDetailItem
{
    public PublishTaskDetailItem(PublishTaskDetail detail)
    {
        Detail = detail;
        Assets = detail.Assets.Select((asset, index) => new PublishAssetItem(asset, index)).ToArray();
        Events = detail.Events.Select(PublishTimelineItem.FromRecord).ToArray();
        var task = detail.Overview.Task;
        var duration = task.UpdatedAt - task.CreatedAt;
        Duration = duration.TotalMinutes >= 1 ? $"{duration.TotalMinutes:F0} 分钟" : $"{Math.Max(0, duration.TotalSeconds):F0} 秒";
    }

    public PublishTaskDetail Detail { get; }
    public IReadOnlyList<PublishAssetItem> Assets { get; }
    public IReadOnlyList<PublishTimelineItem> Events { get; }
    public string Duration { get; }
    public string Title => PublishTaskItem.SnapshotTitle(Detail.Overview.Confirmation.Snapshot);
    public string Body => Detail.Overview.Confirmation.Snapshot.Body;
    public string TopicsText => Detail.Overview.Confirmation.Snapshot.Topics.Count == 0 ? "无话题" : string.Join("  ", Detail.Overview.Confirmation.Snapshot.Topics.Select(topic => "#" + topic));
    public string TargetName => Detail.Overview.Confirmation.Target.DisplayName;
    public string TaskId => Detail.Overview.Task.Id.ToString();
    public string CreatedAt => Detail.Overview.Task.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string UpdatedAt => Detail.Overview.Task.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string Message => Detail.Overview.Task.Message ?? "没有附加消息。";
    public string AdapterStateJson => Detail.Overview.Task.AdapterStateJson;
    public string PlatformStatusText => PublishTaskItem.FormatPlatformStatus(Detail.Overview.Task.PlatformStatus);
    public bool ShowPlatformStatus => PlatformStatusText.Length > 0;
    public bool HasAssets => Assets.Count > 0;
    public bool HasEvents => Events.Count > 0;
}

public sealed class PublishAssetItem
{
    public PublishAssetItem(LocalAsset asset, int index)
    {
        Asset = asset;
        PositionText = $"图片 {index + 1}";
        try { Image = new Bitmap(asset.Path); } catch { }
    }

    public LocalAsset Asset { get; }
    public string Name => Asset.OriginalName;
    public string Path => Asset.Path;
    public string PositionText { get; }
    public Bitmap? Image { get; }
    public bool HasImage => Image is not null;
}

public sealed record PublishTimelineItem(string Time, string Title, string Description, string TechnicalDetails, bool IsError, bool IsSuccess)
{
    public static PublishTimelineItem FromRecord(AuditEventRecord record)
    {
        var time = record.Timestamp.ToLocalTime().ToString("HH:mm:ss");
        try
        {
            var detail = JsonNode.Parse(record.DetailJson)?.AsObject() ?? [];
            return record.Kind switch
            {
                "observation" => new(time, "读取页面状态", "已获取最新只读页面观察", record.DetailJson, false, false),
                "action_started" => new(time, ActionTitle(detail, false), ActionDescription(detail), record.DetailJson, false, false),
                "action_succeeded" => new(time, ActionTitle(detail, true), "动作已完成", record.DetailJson, false, true),
                "action_failed" => new(time, "动作执行失败", detail["message"]?.GetValue<string>() ?? "请查看任务消息", record.DetailJson, true, false),
                "cancelled" => new(time, "任务已取消", detail["committing"]?.GetValue<bool>() == true ? "最终提交可能已发生，请先人工核对" : "未执行最终提交", record.DetailJson, true, false),
                _ => new(time, record.Kind, "发布执行事件", record.DetailJson, false, false),
            };
        }
        catch (JsonException)
        {
            return new PublishTimelineItem(time, record.Kind, "技术详情无法解析", record.DetailJson, true, false);
        }
    }

    private static string ActionTitle(JsonObject detail, bool completed)
    {
        var action = detail.Deserialize<BrowserAction>(MokoJson.Options);
        var title = action?.Kind switch
        {
            ActionType.Navigate => "打开发布页面",
            ActionType.Click when action.Committing => "最终提交",
            ActionType.Click => "点击页面控件",
            ActionType.TypeText or ActionType.PasteText or ActionType.InsertText => "填写发布内容",
            ActionType.KeyPress => "键盘操作",
            ActionType.Hover => "移动指针",
            ActionType.Scroll => "滚动页面",
            ActionType.UploadFiles => "上传配图",
            ActionType.Wait => "等待页面响应",
            _ => "执行浏览器动作",
        };
        return completed ? title + "完成" : title;
    }

    private static string ActionDescription(JsonObject detail)
    {
        var action = detail.Deserialize<BrowserAction>(MokoJson.Options);
        if (action?.Committing == true) return "正在尝试最终提交；结果不明时不要重复发布";
        return action?.Target is { Length: > 0 } target ? $"页面目标：{target}" : "由发布运行时执行";
    }
}
