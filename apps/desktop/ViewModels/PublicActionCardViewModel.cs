using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Application;

namespace Moko.Desktop.ViewModels;

public sealed partial class PublicActionCardViewModel : ViewModelBase
{
    private readonly Func<string, string?, CancellationToken, Task<CommentActionResult>> _executeAsync;
    private readonly Action<string> _cancelAsync;

    public PublicActionCardViewModel(
        PublicActionCardInfo info,
        Func<string, string?, CancellationToken, Task<CommentActionResult>> executeAsync,
        Action<string> cancelAsync)
    {
        Token = info.Token;
        Title = info.Title;
        TargetSummary = info.TargetSummary;
        ExpiresText = $"确认票据有效至 {info.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm}（超时自动失效）";
        _inputText = info.InitialText;
        EditableText = info.EditableText;
        _executeAsync = executeAsync;
        _cancelAsync = cancelAsync;
    }

    public string Token { get; }
    public string Title { get; }
    public string TargetSummary { get; }
    public string ExpiresText { get; }
    public bool EditableText { get; }
    public bool CanConfirm => !Busy && !IsTerminal;
    public string CancelButtonText => IsTerminal ? "关闭" : "取消";
    public bool HasStatusText => !string.IsNullOrWhiteSpace(StatusText);

    [ObservableProperty] private string _inputText;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isTerminal;
    [ObservableProperty] private bool _isSuccess;

    public event EventHandler? Closed;

    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(CanConfirm));

    partial void OnIsTerminalChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(CancelButtonText));
    }

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(HasStatusText));

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (!CanConfirm) return;
        var text = EditableText ? InputText.Trim() : null;
        if (EditableText && string.IsNullOrWhiteSpace(text))
        {
            StatusText = "文本不能为空。";
            return;
        }

        Busy = true;
        StatusText = "正在执行，请勿切换浏览器标签页…";
        try
        {
            var result = await _executeAsync(Token, text, CancellationToken.None);
            IsTerminal = true;
            IsSuccess = result.Ok;
            StatusText = result.Message;
        }
        catch (Exception ex)
        {
            IsTerminal = true;
            IsSuccess = false;
            StatusText = $"执行失败：{ex.Message}";
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (Busy) return;
        if (!IsTerminal)
        {
            _cancelAsync(Token);
            IsTerminal = true;
        }
        Closed?.Invoke(this, EventArgs.Empty);
    }
}
