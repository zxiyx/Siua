using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>管理运行日志的展示、去重折叠、搜索筛选与导出复制。</summary>
public partial class LogViewModel : PageBase
{
    private const int MaxLogs = 3000;
    private bool _syncingLevelFilter;

    [ObservableProperty] private bool _showInfo = true;
    [ObservableProperty] private bool _showError = true;
    [ObservableProperty] private bool _showBrowser = false;
    [ObservableProperty] private string _searchText = string.Empty;
    partial void OnSearchTextChanged(string value) => RefreshFilter();

    public ObservableCollection<string> TaskFilters { get; } = ["全部任务"];
    [ObservableProperty] private string _selectedTaskFilter = "全部任务";
    partial void OnSelectedTaskFilterChanged(string value) => RefreshFilter();

    public ObservableCollection<string> SourceFilters { get; } = ["全部来源"];
    [ObservableProperty] private string _selectedSourceFilter = "全部来源";
    partial void OnSelectedSourceFilterChanged(string value) => RefreshFilter();

    public string[] LevelFilters { get; } = ["信息 + 错误", "全部", "仅信息", "仅错误", "仅页面"];
    [ObservableProperty] private string _selectedLevelFilter = "信息 + 错误";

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
                case "仅信息":
                case "Info":
                    ShowInfo = true;
                    ShowError = false;
                    ShowBrowser = false;
                    break;
                case "仅错误":
                case "Error":
                    ShowInfo = false;
                    ShowError = true;
                    ShowBrowser = false;
                    break;
                case "仅页面":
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
    public Func<string, Task>? ClipboardCopyHandler { get; set; }

    private readonly ILogService _logService;
    private readonly ToastService? _toastService;

    public LogViewModel(ILogService logService, ToastService? toastService = null) : base("日志", MaterialIconKind.TextBox, 1)
    {
        _logService = logService;
        _toastService = toastService;
        Logs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasLogs));
            OnPropertyChanged(nameof(VisibleLogCount));
            CopyVisibleLogsCommand.NotifyCanExecuteChanged();
        };
        _logService.OnLogAdded += entry =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (FindCollapsiblePrevious(entry) is { } previous)
                {
                    previous.IncrementRepeat(entry.Time);
                    return;
                }

                AllLogs.Add(entry);
                if (!string.IsNullOrWhiteSpace(entry.DisplaySource) && !SourceFilters.Contains(entry.DisplaySource))
                    SourceFilters.Add(entry.DisplaySource);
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

    private LogEntry? FindCollapsiblePrevious(LogEntry current)
    {
        for (var i = AllLogs.Count - 1; i >= 0; i--)
        {
            var candidate = AllLogs[i];
            if (current.Level != LogLevel.Browser && candidate.Level == LogLevel.Browser)
                continue;
            return IsSameLog(candidate, current) ? candidate : null;
        }
        return null;
    }

    private static bool IsSameLog(LogEntry previous, LogEntry current) =>
        previous.Level == current.Level &&
        string.Equals(previous.Source, current.Source, StringComparison.Ordinal) &&
        string.Equals(previous.TaskLabel, current.TaskLabel, StringComparison.Ordinal) &&
        string.Equals(previous.Message, current.Message, StringComparison.Ordinal);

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
                        string.Equals(e.DisplaySource, SelectedSourceFilter, StringComparison.Ordinal) ||
                        string.Equals(e.Source, SelectedSourceFilter, StringComparison.Ordinal) ||
                        string.Equals(e.TaskLabel, SelectedSourceFilter, StringComparison.Ordinal);
        if (!sourceOk) return false;

        if (SelectedTaskFilter != "全部任务" && e.TaskLabel != SelectedTaskFilter)
            return false;

        var keyword = SearchText.Trim();
        if (string.IsNullOrEmpty(keyword))
            return true;

        return e.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
               e.DisplaySource.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
               (e.TaskLabel?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private bool CanCopyLogs() => HasLogs;

    [RelayCommand(CanExecute = nameof(CanCopyLogs))]
    private async Task CopyVisibleLogsAsync()
    {
        if (Logs.Count == 0 || ClipboardCopyHandler is null)
            return;

        var sb = new StringBuilder();
        foreach (var item in Logs)
            sb.AppendLine($"{item.FullTimestamp} [{item.ConsoleLevelTag}] [{item.SourceTag}] {item.Message}{item.RepeatBadge}");

        try
        {
            await ClipboardCopyHandler(sb.ToString().TrimEnd());
            _toastService?.Success($"已复制 {Logs.Count} 条运行日志");
        }
        catch (Exception ex)
        {
            _toastService?.Error($"复制日志失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenLogDirectory()
    {
        var dir = (_logService as LogService)?.LogDirectory ?? Path.Combine(AppContext.BaseDirectory, "Log");
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toastService?.Error($"无法打开日志目录：{ex.Message}");
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _logService.Clear();
        _toastService?.Info("已清空日志列表");
    }
}
