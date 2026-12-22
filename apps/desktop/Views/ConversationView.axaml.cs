using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
        if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            e.Handled = true;
            if (_viewModel is { Busy: false } workspace) workspace.SendCommand.Execute(null);
        }
    }
}
