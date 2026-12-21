using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Moko.Desktop.ViewModels;

public enum AppPage
{
    Creative,
    History,
    Settings,
    Diagnostics,
}

public sealed partial class MainViewModel : ViewModelBase
{
    [ObservableProperty] private AppPage _currentPage = AppPage.Creative;
    [ObservableProperty] private bool _isCreative = true;
    [ObservableProperty] private bool _isHistory;
    [ObservableProperty] private bool _isSettings;
    [ObservableProperty] private bool _isDiagnostics;

    public MainViewModel(CreativeWorkspaceViewModel creative, PublishHistoryViewModel history, SettingsViewModel settings, DiagnosticsViewModel diagnostics)
    {
        Creative = creative;
        History = history;
        Settings = settings;
        Diagnostics = diagnostics;
    }

    public CreativeWorkspaceViewModel Creative { get; }
    public PublishHistoryViewModel History { get; }
    public SettingsViewModel Settings { get; }
    public DiagnosticsViewModel Diagnostics { get; }

    [RelayCommand]
    private void Navigate(AppPage page)
    {
        CurrentPage = page;
        IsCreative = page == AppPage.Creative;
        IsHistory = page == AppPage.History;
        IsSettings = page == AppPage.Settings;
        IsDiagnostics = page == AppPage.Diagnostics;
        if (page == AppPage.History) History.RefreshCommand.Execute(null);
        if (page == AppPage.Settings) Settings.RefreshCommand.Execute(null);
    }
}
