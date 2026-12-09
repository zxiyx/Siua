using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>管理定时刷课任务卡片列表、筛选查找、复制、确认删除与立即执行。</summary>
public partial class ScheduledTasksViewModel : PageBase, IDisposable
{
    private readonly GlobalSettings _settings;
    private readonly ScheduledTaskService _schedulerService;
    private readonly ScheduledTaskEditorViewModel _editorViewModel;
    private readonly PageNavigationService _navigationService;
    private readonly ILogService _logService;
    private readonly ToastService? _toastService;
    private readonly DispatcherTimer _refreshTimer;
    private bool _disposed;

    public GlobalSettings Settings => _settings;
    public ObservableCollection<ScheduledTaskItem> FilteredTasks { get; } = [];
    public bool HasTasks => FilteredTasks.Count > 0;
    public bool HasAnyConfiguredTasks => _settings.ScheduledTasks.Count > 0;

    public string[] FilterOptions { get; } =
    [
        "全部任务",
        "已启用",
        "已停用",
        LearningPlatformCatalog.XueXiTong,
        LearningPlatformCatalog.ZhiHuiShu
    ];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedFilterOption = "全部任务";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDeleteTask))]
    [NotifyPropertyChangedFor(nameof(DeleteConfirmMessage))]
    private ScheduledTaskItem? _pendingDeleteTask;

    public bool HasPendingDeleteTask => PendingDeleteTask is not null;
    public string DeleteConfirmMessage => PendingDeleteTask is { } t
        ? $"确定要删除定时任务「{t.Name}」吗？{(t.IsRunningNow ? "该任务正在运行，删除将先停止当前执行。" : "删除后将不再按计划自动触发。")}"
        : string.Empty;

    partial void OnSearchQueryChanged(string value) => RefreshFilteredList();
    partial void OnSelectedFilterOptionChanged(string value) => RefreshFilteredList();

    public ScheduledTasksViewModel(
        GlobalSettings settings,
        ScheduledTaskService schedulerService,
        ScheduledTaskEditorViewModel editorViewModel,
        PageNavigationService navigationService,
        ILogService logService,
        ToastService? toastService = null)
        : base("定时任务", MaterialIconKind.ClockOutline, 2)
    {
        _settings = settings;
        _schedulerService = schedulerService;
        _editorViewModel = editorViewModel;
        _navigationService = navigationService;
        _logService = logService;
        _toastService = toastService;

        _settings.ScheduledTasks.CollectionChanged += OnScheduledTasksChanged;
        foreach (var item in _settings.ScheduledTasks)
            item.PropertyChanged += OnTaskItemPropertyChanged;

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _refreshTimer.Tick += (_, _) =>
        {
            foreach (var item in _settings.ScheduledTasks)
                item.NotifyDisplayProperties();
        };
        _refreshTimer.Start();

        RefreshFilteredList();
    }

    [RelayCommand]
    private void RefreshTasks()
    {
        foreach (var item in _settings.ScheduledTasks)
            item.NotifyDisplayProperties();
        RefreshFilteredList();
        _toastService?.Info("已刷新定时任务状态");
    }

    [RelayCommand]
    private void CreateTask()
    {
        _editorViewModel.BeginNewTask();
        _navigationService.RequestNavigation<ScheduledTaskEditorViewModel>();
    }

    [RelayCommand]
    private void EditTask(ScheduledTaskItem? item)
    {
        if (item is null)
            return;
        _editorViewModel.BeginEditTask(item);
        _navigationService.RequestNavigation<ScheduledTaskEditorViewModel>();
    }

    [RelayCommand]
    private void DuplicateTask(ScheduledTaskItem? item)
    {
        if (item is null)
            return;
        var clone = item.Clone();
        clone.Id = Guid.NewGuid().ToString("N");
        clone.Name = $"{item.Name}（副本）";
        clone.LastRunAt = null;
        clone.LastRunSummary = string.Empty;

        var idx = _settings.ScheduledTasks.IndexOf(item);
        if (idx >= 0 && idx < _settings.ScheduledTasks.Count - 1)
            _settings.ScheduledTasks.Insert(idx + 1, clone);
        else
            _settings.ScheduledTasks.Add(clone);

        _ = _settings.SaveToJson();
        _logService.AddLog(LogLevel.Info, "Schedule", $"已复制定时任务「{clone.Name}」");
        _toastService?.Success($"已复制任务「{clone.Name}」");
    }

    [RelayCommand]
    private void RunTaskNow(ScheduledTaskItem? item)
    {
        if (item is null)
            return;
        _toastService?.Info($"正在启动定时任务「{item.Name}」");
        _ = _schedulerService.RunTaskNowAsync(item);
    }

    [RelayCommand]
    private void RequestDeleteTask(ScheduledTaskItem? item)
    {
        if (item is not null)
            PendingDeleteTask = item;
    }

    [RelayCommand]
    private void CancelDeleteTask() => PendingDeleteTask = null;

    [RelayCommand]
    private void ConfirmDeleteTask()
    {
        var item = PendingDeleteTask;
        PendingDeleteTask = null;
        if (item is null)
            return;

        if (item.IsRunningNow)
            _schedulerService.CancelRunningTask();

        _settings.ScheduledTasks.Remove(item);
        _ = _settings.SaveToJson();
        _logService.AddLog(LogLevel.Info, "Schedule", $"已删除定时任务「{item.Name}」");
        _toastService?.Success($"已删除「{item.Name}」");
    }

    private void OnScheduledTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (ScheduledTaskItem item in e.NewItems)
                item.PropertyChanged += OnTaskItemPropertyChanged;
        }
        if (e.OldItems is not null)
        {
            foreach (ScheduledTaskItem item in e.OldItems)
                item.PropertyChanged -= OnTaskItemPropertyChanged;
        }

        OnPropertyChanged(nameof(HasAnyConfiguredTasks));
        RefreshFilteredList();
    }

    private void OnTaskItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ScheduledTaskItem.IsEnabled) or nameof(ScheduledTaskItem.Platform)
            or nameof(ScheduledTaskItem.Name) or nameof(ScheduledTaskItem.Description))
        {
            RefreshFilteredList();
        }
    }

    private void RefreshFilteredList()
    {
        var query = SearchQuery.Trim();
        var items = _settings.ScheduledTasks.Where(task =>
        {
            var filterOk = SelectedFilterOption switch
            {
                "已启用" => task.IsEnabled,
                "已停用" => !task.IsEnabled,
                LearningPlatformCatalog.XueXiTong => string.Equals(task.Platform, LearningPlatformCatalog.XueXiTong, StringComparison.Ordinal),
                LearningPlatformCatalog.ZhiHuiShu => string.Equals(task.Platform, LearningPlatformCatalog.ZhiHuiShu, StringComparison.Ordinal),
                _ => true
            };
            if (!filterOk)
                return false;

            if (string.IsNullOrEmpty(query))
                return true;

            return task.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   task.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   task.AccountDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   task.Platform.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   task.Courses.Any(c =>
                       c.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                       (_settings.GetCourseAlias(c)?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
        }).ToArray();

        FilteredTasks.Clear();
        foreach (var item in items)
            FilteredTasks.Add(item);

        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(HasAnyConfiguredTasks));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _refreshTimer.Stop();
        _settings.ScheduledTasks.CollectionChanged -= OnScheduledTasksChanged;
        foreach (var item in _settings.ScheduledTasks)
            item.PropertyChanged -= OnTaskItemPropertyChanged;
    }
}
