using System;
using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Siua.ViewModels;

namespace Siua.Views.Pages;

/// <summary>展示、搜索、复制和自动滚动跟随运行日志的页面。</summary>
public partial class LogView : UserControl
{
    private LogViewModel? _attachedVm;

    public LogView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        LogScrollViewer.ScrollChanged += OnLogScrollChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_attachedVm is not null)
        {
            _attachedVm.Logs.CollectionChanged -= OnLogsCollectionChanged;
            _attachedVm.ClipboardCopyHandler = null;
        }

        _attachedVm = DataContext as LogViewModel;
        if (_attachedVm is not null)
        {
            _attachedVm.Logs.CollectionChanged += OnLogsCollectionChanged;
            _attachedVm.ClipboardCopyHandler = async text =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null)
                    await clipboard.SetTextAsync(text);
            };
        }
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add)
            return;

        if (IsNearBottom())
            Dispatcher.UIThread.Post(() => LogScrollViewer.ScrollToEnd(), DispatcherPriority.Background);
        else
            UpdateScrollToBottomButton();
    }

    private void OnLogScrollChanged(object? sender, ScrollChangedEventArgs e) =>
        UpdateScrollToBottomButton();

    private bool IsNearBottom() =>
        LogScrollViewer.Extent.Height - LogScrollViewer.Viewport.Height - LogScrollViewer.Offset.Y <= 48;

    private void UpdateScrollToBottomButton() =>
        ScrollToBottomButton.IsVisible = (_attachedVm?.HasLogs ?? false) && !IsNearBottom();

    private void ScrollToBottom_Click(object? sender, RoutedEventArgs e)
    {
        LogScrollViewer.ScrollToEnd();
        ScrollToBottomButton.IsVisible = false;
    }
}
