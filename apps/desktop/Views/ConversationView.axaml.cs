using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Desktop.ViewModels;

namespace Moko.Desktop.Views;

public partial class ConversationView : UserControl
{
    private const double NearBottomThreshold = 80;
    private CreativeWorkspaceViewModel? _viewModel;
    private bool _isNearBottom = true;

    public ConversationView()
    {
        InitializeComponent();
        MessagesScroller.ScrollChanged += OnMessagesScrollChanged;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        ComposerDropBorder.AddHandler(DragDrop.DragEnterEvent, OnComposerDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        ComposerDropBorder.AddHandler(DragDrop.DragOverEvent, OnComposerDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        ComposerDropBorder.AddHandler(DragDrop.DragLeaveEvent, OnComposerDragLeave, RoutingStrategies.Bubble, handledEventsToo: true);
        ComposerDropBorder.AddHandler(DragDrop.DropEvent, OnComposerDrop, RoutingStrategies.Bubble, handledEventsToo: true);
        ComposerDropBorder.AddHandler(PointerPressedEvent, OnComposerBorderPointerPressed, RoutingStrategies.Bubble);
    }

    private void OnComposerBorderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Control source)
        {
            if (source is Button || source.GetVisualAncestors().OfType<Button>().Any()) return;
            if (source is TextBox || source.GetVisualAncestors().OfType<TextBox>().Any()) return;
        }
        ComposerBox.Focus();
        ComposerBox.CaretIndex = ComposerBox.Text?.Length ?? 0;
        e.Handled = true;
    }

    private void OnComposerDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            if (!ComposerDropBorder.Classes.Contains("drop-active")) ComposerDropBorder.Classes.Add("drop-active");
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnComposerDragLeave(object? sender, DragEventArgs e)
    {
        ComposerDropBorder.Classes.Remove("drop-active");
        e.Handled = true;
    }

    private async void OnComposerDrop(object? sender, DragEventArgs e)
    {
        ComposerDropBorder.Classes.Remove("drop-active");
        e.Handled = true;
        e.DragEffects = DragDropEffects.Copy;
        if (_viewModel is null) return;
        try
        {
            var files = e.DataTransfer.TryGetFiles();
            var paths = files?.Select(item => item.Path.LocalPath).Where(path => path.Length > 0).ToArray() ?? [];
            if (paths.Length > 0)
            {
                await _viewModel.AttachDroppedPathsAsync(paths);
                return;
            }
            var bitmap = e.DataTransfer.TryGetBitmap();
            if (bitmap is not null)
            {
                await _viewModel.AttachClipboardImageAsync(bitmap);
                bitmap.Dispose();
            }
        }
        catch (Exception error)
        {
            _viewModel.ReportInlineError("拖入附件失败：" + error.Message);
        }
    }

    private async Task HandlePasteAsync()
    {
        if (_viewModel is null) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        try
        {
            var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is not null)
            {
                await _viewModel.AttachClipboardImageAsync(bitmap);
                bitmap.Dispose();
                return;
            }
            var text = await clipboard.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text)) InsertTextIntoComposer(text);
        }
        catch (Exception error)
        {
            _viewModel.ReportInlineError("粘贴失败：" + error.Message);
        }
    }

    private void InsertTextIntoComposer(string text)
    {
        var current = ComposerBox.Text ?? _viewModel?.Composer ?? "";
        var caret = Math.Clamp(ComposerBox.CaretIndex, 0, current.Length);
        if (_viewModel is not null) _viewModel.Composer = current.Insert(caret, text);
        ComposerBox.CaretIndex = caret + text.Length;
        ComposerBox.Focus();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.FocusComposerRequested -= OnFocusComposerRequested;
            _viewModel.Messages.CollectionChanged -= OnMessagesCollectionChanged;
        }
        _viewModel = DataContext as CreativeWorkspaceViewModel;
        if (_viewModel is not null)
        {
            _viewModel.FocusComposerRequested += OnFocusComposerRequested;
            _viewModel.Messages.CollectionChanged += OnMessagesCollectionChanged;
            foreach (var item in _viewModel.Messages) SubscribeItem(item);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ScrollToEnd();
        ScheduleInitialFocus();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsEffectivelyVisible)
        {
            ScheduleInitialFocus();
        }
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems.OfType<MessageItemViewModel>()) SubscribeItem(item);
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_isNearBottom || e.Action == NotifyCollectionChangedAction.Reset) ScrollToEnd();
            else UpdateBackToBottomVisibility();
        }, DispatcherPriority.Background);
    }

    private void SubscribeItem(MessageItemViewModel item)
    {
        item.PropertyChanged -= OnMessageItemPropertyChanged;
        item.PropertyChanged += OnMessageItemPropertyChanged;
    }

    private void OnMessageItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MessageItemViewModel.Content)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isNearBottom) ScrollToEnd();
            else UpdateBackToBottomVisibility();
        }, DispatcherPriority.Background);
    }

    private void OnMessagesScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var distance = MessagesScroller.Extent.Height - MessagesScroller.Viewport.Height - MessagesScroller.Offset.Y;
        _isNearBottom = distance <= NearBottomThreshold;
        UpdateBackToBottomVisibility();
    }

    private void UpdateBackToBottomVisibility() =>
        BackToBottomButton.IsVisible = !_isNearBottom && MessagesScroller.Extent.Height > MessagesScroller.Viewport.Height + 20;

    private void ScrollToEnd()
    {
        _isNearBottom = true;
        MessagesScroller.ScrollToEnd();
        BackToBottomButton.IsVisible = false;
        Dispatcher.UIThread.Post(() =>
        {
            MessagesScroller.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void BackToBottom_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ScrollToEnd();

    private void OnFocusComposerRequested() => FocusComposerIfAppropriate();

    private void ScheduleInitialFocus()
    {
        Dispatcher.UIThread.Post(FocusComposerIfAppropriate, DispatcherPriority.Loaded);
    }

    private void FocusComposerIfAppropriate()
    {
        if (!IsEffectivelyVisible || _viewModel?.ManualPublishOpen == true) return;
        ComposerBox.Focus();
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (!ReferenceEquals(e.Source, ComposerBox)) return;
        if (e.Key == Key.V && (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0)
        {
            e.Handled = true;
            _ = HandlePasteAsync();
            return;
        }
        if (e.Key is Key.ImeProcessed || IsImeComposing()) return;
        if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            e.Handled = true;
            if (_viewModel is { } workspace) workspace.SendCommand.Execute(null);
        }
    }

    private bool IsImeComposing()
    {
        var presenter = ComposerBox.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();
        return presenter is not null && presenter.GetValue(Avalonia.Controls.Presenters.TextPresenter.PreeditTextProperty) is string preedit && preedit.Length > 0;
    }
}
