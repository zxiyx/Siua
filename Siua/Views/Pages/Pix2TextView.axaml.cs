using Avalonia;
using Avalonia.Controls;
using Siua.ViewModels;

namespace Siua.Views.Pages;

/// <summary>展示 Pix2Text 运行环境、已下载版本与可下载版本列表。</summary>
public partial class Pix2TextView : UserControl
{
    public Pix2TextView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is Pix2TextViewModel vm)
            vm.EnsureInitialized();
    }
}
