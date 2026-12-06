using System;
using System.Collections.ObjectModel;
using Avalonia.Collections;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.ViewModels;

/// <summary>管理运行日志的展示与筛选状态。</summary>
public partial class LogViewModel : PageBase
{
    private const int MaxLogs = 3000;
    private bool _syncingLevelFilter;

    [ObservableProperty] private bool _showInfo = true;
    [ObservableProperty] private bool _showError = true;
    [ObservableProperty] private bool _showBrowser = false;

    public ObservableCollection<string> TaskFilters { get; } = ["全部任务"];
    [ObservableProperty] private string _selectedTaskFilter = "全部任务";
    partial void OnSelectedTaskFilterChanged(string value) => RefreshFilter();

    public ObservableCollection<string> SourceFilters { get; } = ["全部来源"];
    [ObservableProperty] private string _selectedSourceFilter = "全部来源";
    partial void OnSelectedSourceFilterChanged(string value) => RefreshFilter();

    public string[] LevelFilters { get; } = ["Info + Error", "全部", "Info", "Error", "Browser"];
    [ObservableProperty] private string _selectedLevelFilter = "Info + Error";

    partial void OnSelectedLevelFilterChanged(string value)
    {
        _syncingLevelFilter = true;
        try
        {
            switch (value)
            {
                case "全部":
                    ShowInfo = true;
                    ShowError = true;
                    ShowBrowser = true;
                    break;
                case "Info":
                    ShowInfo = true;
                    ShowError = false;
                    ShowBrowser = false;
                    break;
                case "Error":
                    ShowInfo = false;
                    ShowError = true;
                    ShowBrowser = false;
                    break;
                case "Browser":
                    ShowInfo = false;
                    ShowError = false;
                    ShowBrowser = true;
                    break;
                default:
                    ShowInfo = true;
                    ShowError = true;
                    ShowBrowser = false;
                    break;
            }
        }
        finally
        {
            _syncingLevelFilter = false;
        }
        RefreshFilter();
    }

    public AvaloniaList<LogEntry> AllLogs { get; } = new();
    public ObservableCollection<LogEntry> Logs { get; } = new();
    public bool HasLogs => Logs.Count > 0;
    public int VisibleLogCount => Logs.Count;

    private readonly ILogService _logService;

    public LogViewModel(ILogService logService) : base("日志", MaterialIconKind.TextBox, 1)
    {
        _logService = logService;
        Logs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasLogs));
            OnPropertyChanged(nameof(VisibleLogCount));
        };
        _logService.OnLogAdded += entry =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                AllLogs.Add(entry);
                if (!string.IsNullOrWhiteSpace(entry.Source) && !SourceFilters.Contains(entry.Source))
                    SourceFilters.Add(entry.Source);
                if (entry.TaskLabel is not null)
                {
                    if (!SourceFilters.Contains(entry.TaskLabel))
                        SourceFilters.Add(entry.TaskLabel);
                    if (!TaskFilters.Contains(entry.TaskLabel))
                        TaskFilters.Add(entry.TaskLabel);
                }
                if (AllLogs.Count > MaxLogs) AllLogs.RemoveAt(0);
                if (MatchesFilter(entry))
                {
                    Logs.Add(entry);
                    if (Logs.Count > MaxLogs) Logs.RemoveAt(0);
                }
            });
        };
        _logService.OnLogCleared += () =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                AllLogs.Clear();
                Logs.Clear();
                SourceFilters.Clear();
                SourceFilters.Add("全部来源");
                SelectedSourceFilter = "全部来源";
                TaskFilters.Clear();
                TaskFilters.Add("全部任务");
                SelectedTaskFilter = "全部任务";
            });
        };
    }

    partial void OnShowInfoChanged(bool value)
    {
        if (!_syncingLevelFilter) RefreshFilter();
    }

    partial void OnShowErrorChanged(bool value)
    {
        if (!_syncingLevelFilter) RefreshFilter();
    }

    partial void OnShowBrowserChanged(bool value)
    {
        if (!_syncingLevelFilter) RefreshFilter();
    }

    private void RefreshFilter()
    {
        Logs.Clear();
        foreach (var e in AllLogs)
            if (MatchesFilter(e)) Logs.Add(e);
    }

    private bool MatchesFilter(LogEntry e)
    {
        bool levelOk = e.Level switch
        {
            LogLevel.Info => ShowInfo,
            LogLevel.Error => ShowError,
            LogLevel.Browser => ShowBrowser,
            _ => true
        };
        if (!levelOk) return false;

        bool sourceOk = SelectedSourceFilter == "全部来源" ||
                        string.Equals(e.Source, SelectedSourceFilter, StringComparison.Ordinal) ||
                        string.Equals(e.TaskLabel, SelectedSourceFilter, StringComparison.Ordinal);
        if (!sourceOk) return false;

        return SelectedTaskFilter == "全部任务" || e.TaskLabel == SelectedTaskFilter;
    }

    [RelayCommand]
    private void ClearLogs() => _logService.Clear();
}
