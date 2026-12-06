using System;
using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Threading;
using Siua.ViewModels;

namespace Siua.Views.Pages;

/// <summary>展示和筛选应用运行日志的页面。</summary>
public partial class LogView : UserControl
{
    private LogViewModel? _attachedVm;

    public LogView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_attachedVm is not null)
            _attachedVm.Logs.CollectionChanged -= OnLogsCollectionChanged;

        _attachedVm = DataContext as LogViewModel;
        if (_attachedVm is not null)
            _attachedVm.Logs.CollectionChanged += OnLogsCollectionChanged;
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add)
            return;

        double distanceToBottom = LogScrollViewer.Extent.Height
                                  - LogScrollViewer.Viewport.Height
                                  - LogScrollViewer.Offset.Y;
        if (distanceToBottom <= 48)
        {
            Dispatcher.UIThread.Post(() => LogScrollViewer.ScrollToEnd(), DispatcherPriority.Background);
        }
    }
}
