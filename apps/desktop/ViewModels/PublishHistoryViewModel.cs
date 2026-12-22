using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Domain;

namespace Moko.Desktop.ViewModels;

public sealed partial class PublishHistoryViewModel(IMokoStore store) : ViewModelBase
{
    [ObservableProperty] private string _status = "本地发布记录";

    public IReadOnlyList<PublishTaskItem> Tasks { get; private set; } = [];

    [RelayCommand]
    private void Refresh()
    {
        Tasks = store.ListPublishTasks(100).Select(task => new PublishTaskItem(
            task.Id,
            task.PlatformId == PlatformIds.Xiaohongshu ? "小红书图文" : task.PlatformId,
            StatusText(task.Status),
            task.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            task.Message ?? "—",
            task.CommitAttempted)).ToArray();
        OnPropertyChanged(nameof(Tasks));
        Status = Tasks.Count == 0 ? "还没有发布记录" : $"共 {Tasks.Count} 条本地记录";
    }

    private static string StatusText(PublishRunStatus status) => status switch
    {
        PublishRunStatus.Queued => "等待执行",
        PublishRunStatus.Running => "执行中",
        PublishRunStatus.NeedsHuman => "需要人工核对",
        PublishRunStatus.Submitted => "已提交",
        PublishRunStatus.Failed => "失败",
        PublishRunStatus.Cancelled => "已取消",
        PublishRunStatus.RecordFailed => "已提交 · 本地归档失败",
        _ => status.ToString(),
    };
}

public sealed record PublishTaskItem(Guid Id, string Platform, string Status, string UpdatedAt, string Message, bool CommitAttempted);
