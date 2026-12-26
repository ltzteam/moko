using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Moko.Desktop.ViewModels;

public enum AppPage
{
    Creative,
    Publish,
    Settings,
}

public enum PublishSection
{
    Records,
    Diagnostics,
}

public sealed partial class MainViewModel : ViewModelBase, IDisposable
{
    [ObservableProperty] private AppPage _currentPage = AppPage.Creative;
    [ObservableProperty] private PublishSection _currentPublishSection = PublishSection.Records;
    [ObservableProperty] private bool _isCreative = true;
    [ObservableProperty] private bool _isPublish;
    [ObservableProperty] private bool _isSettings;
    [ObservableProperty] private bool _isPublishRecords = true;
    [ObservableProperty] private bool _isPublishDiagnostics;

    public MainViewModel(CreativeWorkspaceViewModel creative, PublishHistoryViewModel history, SettingsViewModel settings, DiagnosticsViewModel diagnostics)
    {
        Creative = creative;
        History = history;
        Settings = settings;
        Diagnostics = diagnostics;
        History.OpenDraftRequested = OpenCreativeActionAsync(Creative.OpenDraftFromHistoryAsync);
        History.CopyDraftRequested = OpenCreativeActionAsync(Creative.CopyDraftFromHistoryAsync);
        History.RetryPublishRequested = OpenCreativeActionAsync(Creative.RetryPublishFromHistoryAsync);
        History.RetryUnsuccessfulBatchRequested = OpenCreativeActionAsync(Creative.RetryUnsuccessfulFromHistoryAsync);
        Creative.SessionNavigationRequested += () => Navigate(AppPage.Creative);
        Creative.ViewPublishHistoryRequested += () => Navigate(AppPage.Publish);
    }

    public CreativeWorkspaceViewModel Creative { get; }
    public PublishHistoryViewModel History { get; }
    public SettingsViewModel Settings { get; }
    public DiagnosticsViewModel Diagnostics { get; }

    [RelayCommand]
    private void Navigate(AppPage page)
    {
        if (Creative.ManualPublishOpen && page != AppPage.Creative) return;
        _ = Diagnostics.HandleLeftDiagnosticsPageAsync();
        CurrentPage = page;
        IsCreative = page == AppPage.Creative;
        IsPublish = page == AppPage.Publish;
        IsSettings = page == AppPage.Settings;
        if (page == AppPage.Publish)
        {
            CurrentPublishSection = PublishSection.Records;
            IsPublishRecords = true;
            IsPublishDiagnostics = false;
            History.RefreshCommand.Execute(null);
        }
        if (page == AppPage.Settings) Settings.RefreshCommand.Execute(null);
    }

    [RelayCommand]
    private void ShowPublishRecords()
    {
        _ = Diagnostics.HandleLeftDiagnosticsPageAsync();
        CurrentPublishSection = PublishSection.Records;
        IsPublishRecords = true;
        IsPublishDiagnostics = false;
        History.RefreshCommand.Execute(null);
    }

    [RelayCommand]
    private void ShowPublishDiagnostics()
    {
        CurrentPublishSection = PublishSection.Diagnostics;
        IsPublishRecords = false;
        IsPublishDiagnostics = true;
    }

    private Func<Guid, Task> OpenCreativeActionAsync(Func<Guid, Task> action) => async draftId =>
    {
        await action(draftId);
        Navigate(AppPage.Creative);
    };

    public void Dispose()
    {
        _ = Diagnostics.HandleLeftDiagnosticsPageAsync();
        History.Dispose();
    }
}
