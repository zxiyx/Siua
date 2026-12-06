using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Siua.ViewModels;

namespace Siua.Views.Pages;

/// <summary>展示数据目录、代理镜像源与故障排除的高级设置页面。</summary>
public partial class AdvancedSettingsView : UserControl
{
    public AdvancedSettingsView()
    {
        InitializeComponent();
    }

    private async void ChangeDataDirectory_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AdvancedSettingsViewModel vm)
            return;

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is not { CanPickFolder: true } provider)
            return;

        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择数据目录",
            AllowMultiple = false
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } localPath)
            vm.ApplyDataDirectory(localPath);
    }
}
