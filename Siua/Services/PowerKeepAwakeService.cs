using System;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using Siua.Common;
using Windows.Win32;
using Windows.Win32.System.Power;

namespace Siua.Services;

/// <summary>在手动刷课、定时任务执行或等待已启用定时任务期间阻止 Windows 自动进入睡眠。</summary>
public sealed class PowerKeepAwakeService : IDisposable
{
    private readonly GlobalSettings _settings;
    private readonly CourseTaskScheduler _courseScheduler;
    private readonly ScheduledTaskService _scheduledTaskService;
    private readonly object _sync = new();
    private BlockingCollection<bool>? _commands;
    private Thread? _workerThread;
    private bool _started;
    private bool _currentKeepAwake;
    private int _disposed;

    public PowerKeepAwakeService(
        GlobalSettings settings,
        CourseTaskScheduler courseScheduler,
        ScheduledTaskService scheduledTaskService)
    {
        _settings = settings;
        _courseScheduler = courseScheduler;
        _scheduledTaskService = scheduledTaskService;
    }

    public void Start()
    {
        if (_started || Volatile.Read(ref _disposed) != 0)
            return;
        _started = true;

        _settings.PropertyChanged += OnSettingsPropertyChanged;
        _settings.ScheduledTasks.CollectionChanged += OnScheduledTasksChanged;
        foreach (var task in _settings.ScheduledTasks)
            task.PropertyChanged += OnScheduledTaskItemPropertyChanged;
        _courseScheduler.Tasks.CollectionChanged += OnCourseTasksChanged;
        _scheduledTaskService.StateChanged += RefreshState;

        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600))
        {
            _commands = new BlockingCollection<bool>();
            _workerThread = new Thread(RunPowerThread)
            {
                IsBackground = true,
                Name = "Siua.PowerKeepAwake"
            };
            _workerThread.Start();
        }

        RefreshState();
    }

    public void RefreshState()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_started)
            return;

        var keepAwake = _settings.PreventSleepWhileActive &&
                        (_courseScheduler.IsRunning ||
                         _scheduledTaskService.IsTaskRunning ||
                         _settings.ScheduledTasks.Any(t => t.IsEnabled));

        lock (_sync)
        {
            if (keepAwake == _currentKeepAwake)
                return;
            _currentKeepAwake = keepAwake;
            try
            {
                _commands?.TryAdd(keepAwake);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    [SupportedOSPlatform("windows5.1.2600")]
    private void RunPowerThread()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600) || _commands is null)
            return;

        try
        {
            foreach (var keepAwake in _commands.GetConsumingEnumerable())
            {
                PInvoke.SetThreadExecutionState(keepAwake
                    ? EXECUTION_STATE.ES_CONTINUOUS | EXECUTION_STATE.ES_SYSTEM_REQUIRED
                    : EXECUTION_STATE.ES_CONTINUOUS);
            }
        }
        catch
        {
        }
        finally
        {
            try
            {
                PInvoke.SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS);
            }
            catch
            {
            }
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GlobalSettings.PreventSleepWhileActive) or nameof(GlobalSettings.ScheduledTasks))
            RefreshState();
    }

    private void OnScheduledTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (ScheduledTaskItem item in e.NewItems)
                item.PropertyChanged += OnScheduledTaskItemPropertyChanged;
        }
        if (e.OldItems is not null)
        {
            foreach (ScheduledTaskItem item in e.OldItems)
                item.PropertyChanged -= OnScheduledTaskItemPropertyChanged;
        }
        RefreshState();
    }

    private void OnScheduledTaskItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScheduledTaskItem.IsEnabled))
            RefreshState();
    }

    private void OnCourseTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (CourseTask item in e.NewItems)
                item.PropertyChanged += OnCourseTaskPropertyChanged;
        }
        if (e.OldItems is not null)
        {
            foreach (CourseTask item in e.OldItems)
                item.PropertyChanged -= OnCourseTaskPropertyChanged;
        }
        RefreshState();
    }

    private void OnCourseTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CourseTask.IsFinished))
            RefreshState();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _settings.PropertyChanged -= OnSettingsPropertyChanged;
        _settings.ScheduledTasks.CollectionChanged -= OnScheduledTasksChanged;
        foreach (var task in _settings.ScheduledTasks)
            task.PropertyChanged -= OnScheduledTaskItemPropertyChanged;
        _courseScheduler.Tasks.CollectionChanged -= OnCourseTasksChanged;
        _scheduledTaskService.StateChanged -= RefreshState;

        if (_commands is not null)
        {
            try { _commands.TryAdd(false); }
            catch { }
            try { _commands.CompleteAdding(); }
            catch { }
        }

        if (_workerThread is { IsAlive: true })
        {
            try { _workerThread.Join(1000); }
            catch { }
        }

        _commands?.Dispose();
        _commands = null;
    }
}
