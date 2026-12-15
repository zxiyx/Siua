using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>集中展示正在运行和本次运行已结束的课程任务，以及即将触发的定时任务。</summary>
public partial class BackgroundTasksViewModel : PageBase, IDisposable
{
    private readonly CourseTaskScheduler _scheduler;
    private readonly ScheduledTaskService _scheduledTaskService;
    private readonly PageNavigationService _navigationService;
    private readonly DispatcherTimer _refreshTimer;
    private bool _disposed;

    public GlobalSettings Settings { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecentTab))]
    private bool _isRunningTab = true;

    public bool IsRecentTab => !IsRunningTab;

    public IEnumerable<CourseTask> ActiveCourseTasks =>
        _scheduler.Tasks.Where(task => !task.IsFinished);

    public IEnumerable<CourseTask> RecentCourseTasks =>
        _scheduler.Tasks.Where(task => task.IsFinished).Reverse();

    public IEnumerable<ScheduledTaskItem> UpcomingScheduledTasks =>
        Settings.ScheduledTasks.Where(task => task.IsEnabled && !ReferenceEquals(task, _scheduledTaskService.ActiveTask));

    public ScheduledTaskItem? ActiveScheduledTask =>
        _scheduledTaskService.IsTaskRunning ? _scheduledTaskService.ActiveTask : null;

    public string ActiveScheduledProgress =>
        _scheduledTaskService.ActiveProgressText is { Length: > 0 } progress
            ? progress
            : "正在执行";

    public bool HasActiveScheduledTask => ActiveScheduledTask is not null;
    public bool HasActiveCourseTasks => ActiveCourseTasks.Any();
    public bool HasRecentCourseTasks => RecentCourseTasks.Any();
    public bool HasUpcomingScheduledTasks => UpcomingScheduledTasks.Any();
    public bool HasRunningContent => HasActiveScheduledTask || HasActiveCourseTasks || HasUpcomingScheduledTasks;
    public bool CanStopCourses => HasActiveCourseTasks;
    public int RunningCourseTaskCount => ActiveCourseTasks.Count(task => task.Status != "排队中");
    public int QueuedCourseTaskCount => ActiveCourseTasks.Count(task => task.Status == "排队中");
    public int RecentCourseTaskCount => RecentCourseTasks.Count();

    public string SummaryText
    {
        get
        {
            var scheduled = HasActiveScheduledTask ? 1 : 0;
            return $"运行中 {RunningCourseTaskCount + scheduled} · 排队中 {QueuedCourseTaskCount}";
        }
    }

    public BackgroundTasksViewModel(
        GlobalSettings settings,
        CourseTaskScheduler scheduler,
        ScheduledTaskService scheduledTaskService,
        PageNavigationService navigationService)
        : base("后台任务", MaterialIconKind.PlayCircleOutline, 1)
    {
        Settings = settings;
        _scheduler = scheduler;
        _scheduledTaskService = scheduledTaskService;
        _navigationService = navigationService;

        _scheduler.Tasks.CollectionChanged += OnTasksChanged;
        foreach (var task in _scheduler.Tasks)
            task.PropertyChanged += OnTaskPropertyChanged;
        _scheduledTaskService.StateChanged += Refresh;
        Settings.ScheduledTasks.CollectionChanged += OnScheduledTasksChanged;
        foreach (var task in Settings.ScheduledTasks)
            task.PropertyChanged += OnTaskPropertyChanged;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += (_, _) => Refresh();
        _refreshTimer.Start();
        Refresh();
    }

    private void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (CourseTask task in e.OldItems)
                task.PropertyChanged -= OnTaskPropertyChanged;
        if (e.NewItems is not null)
            foreach (CourseTask task in e.NewItems)
                task.PropertyChanged += OnTaskPropertyChanged;
        Refresh();
    }

    private void OnScheduledTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (ScheduledTaskItem task in e.OldItems)
                task.PropertyChanged -= OnTaskPropertyChanged;
        if (e.NewItems is not null)
            foreach (ScheduledTaskItem task in e.NewItems)
                task.PropertyChanged += OnTaskPropertyChanged;
        Refresh();
    }

    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(IsRecentTab));
        OnPropertyChanged(nameof(ActiveCourseTasks));
        OnPropertyChanged(nameof(RecentCourseTasks));
        OnPropertyChanged(nameof(UpcomingScheduledTasks));
        OnPropertyChanged(nameof(ActiveScheduledTask));
        OnPropertyChanged(nameof(ActiveScheduledProgress));
        OnPropertyChanged(nameof(HasActiveScheduledTask));
        OnPropertyChanged(nameof(HasActiveCourseTasks));
        OnPropertyChanged(nameof(HasRecentCourseTasks));
        OnPropertyChanged(nameof(HasUpcomingScheduledTasks));
        OnPropertyChanged(nameof(HasRunningContent));
        OnPropertyChanged(nameof(CanStopCourses));
        OnPropertyChanged(nameof(RunningCourseTaskCount));
        OnPropertyChanged(nameof(QueuedCourseTaskCount));
        OnPropertyChanged(nameof(RecentCourseTaskCount));
        OnPropertyChanged(nameof(SummaryText));
    }

    [RelayCommand]
    private void SelectTab(string tab) => IsRunningTab = tab != "recent";

    [RelayCommand]
    private void CreateTask() => _navigationService.RequestNavigation<StartViewModel>();

    [RelayCommand]
    private void OpenLogs() => _navigationService.RequestNavigation<LogViewModel>();

    [RelayCommand]
    private void OpenSchedules() => _navigationService.RequestNavigation<ScheduledTasksViewModel>();

    [RelayCommand]
    private void StopAllCourses() => _scheduler.StopAll();

    [RelayCommand]
    private void StopScheduledTask() => _scheduledTaskService.CancelRunningTask();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshTimer.Stop();
        _scheduler.Tasks.CollectionChanged -= OnTasksChanged;
        foreach (var task in _scheduler.Tasks)
            task.PropertyChanged -= OnTaskPropertyChanged;
        _scheduledTaskService.StateChanged -= Refresh;
        Settings.ScheduledTasks.CollectionChanged -= OnScheduledTasksChanged;
        foreach (var task in Settings.ScheduledTasks)
            task.PropertyChanged -= OnTaskPropertyChanged;
    }
}
