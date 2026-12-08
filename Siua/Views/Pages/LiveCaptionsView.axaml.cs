using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Siua.ViewModels;

namespace Siua.Views.Pages;

/// <summary>展示 Windows 11 Live Captions 运行环境、捕获设置与实时测试预览的页面。</summary>
public partial class LiveCaptionsView : UserControl
{
    public LiveCaptionsView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is LiveCaptionsViewModel vm)
            vm.EnsureInitialized();
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is LiveCaptionsViewModel vm)
        {
            vm.ClipboardCopyHandler = async text =>
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null)
                    await clipboard.SetTextAsync(text);
            };
        }
    }
}
