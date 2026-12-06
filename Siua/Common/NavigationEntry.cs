using CommunityToolkit.Mvvm.ComponentModel;
using Material.Icons;

namespace Siua.Common;

/// <summary>表示侧边栏中的一项导航入口。</summary>
public partial class NavigationEntry(string key, string title, MaterialIconKind icon) : ObservableObject
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    public MaterialIconKind Icon { get; } = icon;
    [ObservableProperty] private bool _isSelected;
}
