using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;

namespace Siua.ViewModels;

/// <summary>管理全局设置页面及其子页面导航。</summary>
public partial class SettingsViewModel : PageBase
{
    [ObservableProperty] private ObservableCollection<string> _browsers = new()
    {
        "系统默认", "Edge"
    };
    [ObservableProperty] private string _currentBrowser;
    [ObservableProperty]
    private GlobalSettings _settings;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverview))]
    [NotifyPropertyChangedFor(nameof(IsSubPageOpen))]
    private ObservableObject? _activeSubPage;

    public bool IsOverview => ActiveSubPage is null;
    public bool IsSubPageOpen => ActiveSubPage is not null;

    public bool IsDarkTheme => string.Equals(Settings.ThemeMode, "Dark", StringComparison.OrdinalIgnoreCase);
    public bool IsSystemTheme => string.Equals(Settings.ThemeMode, "System", StringComparison.OrdinalIgnoreCase);
    public bool IsLightTheme => !IsDarkTheme && !IsSystemTheme;

    public bool IsAccentNeutral => !IsAccentBlue && !IsAccentPurple && !IsAccentGreen && !IsAccentOrange && !IsAccentPink && !IsAccentRed;
    public bool IsAccentBlue => string.Equals(Settings.AccentColor, "blue", StringComparison.OrdinalIgnoreCase);
    public bool IsAccentPurple => string.Equals(Settings.AccentColor, "purple", StringComparison.OrdinalIgnoreCase);
    public bool IsAccentGreen => string.Equals(Settings.AccentColor, "green", StringComparison.OrdinalIgnoreCase);
    public bool IsAccentOrange => string.Equals(Settings.AccentColor, "orange", StringComparison.OrdinalIgnoreCase);
    public bool IsAccentPink => string.Equals(Settings.AccentColor, "pink", StringComparison.OrdinalIgnoreCase);
    public bool IsAccentRed => string.Equals(Settings.AccentColor, "red", StringComparison.OrdinalIgnoreCase);

    public string Pix2TextEndpointDescription => Pix2TextEndpoint.TryCreate(
        Settings.Pix2TextHost,
        Settings.Pix2TextPort,
        out _,
        out var serviceUri,
        out var errorMessage)
        ? $"当前连接地址：{serviceUri}"
        : errorMessage;
    public AiSettingsViewModel AiSettings { get; }
    public CourseEditViewModel CourseEditor { get; }
    public AccountEditViewModel AccountEditor { get; }

    public SettingsViewModel(GlobalSettings globalSettings, AiSettingsViewModel aiSettings,
        CourseEditViewModel courseEditor, AccountEditViewModel accountEditor) : base("设置", MaterialIconKind.Settings, 1000)
    {
        _settings = globalSettings;
        AiSettings = aiSettings;
        CourseEditor = courseEditor;
        AccountEditor = accountEditor;
        AccountEditor.RequestClose += CloseSubPage;
        AiSettings.RequestClose += CloseSubPage;
        CourseEditor.RequestClose += CloseSubPage;
        CurrentBrowser = Settings.BrowserCannel;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    partial void OnCurrentBrowserChanged(string value)
    {
        Settings.BrowserCannel = value;
    }

    [RelayCommand]
    private void SetThemeMode(string? mode)
    {
        var normalized = mode?.Trim().ToLowerInvariant() switch
        {
            "dark" => "Dark",
            "system" => "System",
            _ => "Light"
        };
        Settings.ThemeMode = normalized;
        App.ApplyTheme(normalized);
    }

    [RelayCommand]
    private void SetAccentColor(string? accent)
    {
        var normalized = accent?.Trim().ToLowerInvariant();
        if (normalized is not ("blue" or "purple" or "green" or "orange" or "pink" or "red"))
            normalized = "neutral";
        Settings.AccentColor = normalized;
        App.ApplyAccent(normalized);
    }

    [RelayCommand]
    private void ShowAiSetting() => ActiveSubPage = AiSettings;

    [RelayCommand]
    private void ShowCourseList()
    {
        AiSettings.CancelPendingConnectionTest();
        ActiveSubPage = CourseEditor;
    }

    [RelayCommand]
    private void ShowAccountList()
    {
        AiSettings.CancelPendingConnectionTest();
        AccountEditor.ResetEditor();
        ActiveSubPage = AccountEditor;
    }

    private void CloseSubPage()
    {
        AiSettings.CancelPendingConnectionTest();
        ActiveSubPage = null;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(GlobalSettings.Pix2TextHost) or
            nameof(GlobalSettings.Pix2TextPort))
        {
            OnPropertyChanged(nameof(Pix2TextEndpointDescription));
        }

        if (eventArgs.PropertyName == nameof(GlobalSettings.ThemeMode))
        {
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(IsSystemTheme));
            OnPropertyChanged(nameof(IsLightTheme));
        }

        if (eventArgs.PropertyName == nameof(GlobalSettings.AccentColor))
        {
            OnPropertyChanged(nameof(IsAccentNeutral));
            OnPropertyChanged(nameof(IsAccentBlue));
            OnPropertyChanged(nameof(IsAccentPurple));
            OnPropertyChanged(nameof(IsAccentGreen));
            OnPropertyChanged(nameof(IsAccentOrange));
            OnPropertyChanged(nameof(IsAccentPink));
            OnPropertyChanged(nameof(IsAccentRed));
        }
    }
}
