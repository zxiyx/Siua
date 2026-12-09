using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.Services;

/// <summary>管理定时刷课任务的后台调度、按序串行执行及完成后关机/退出收尾。</summary>
public sealed class ScheduledTaskService : IDisposable
{
    private const string LogSource = "Schedule";

    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly Func<GlobalSettings, ILogService, string, CancellationToken, ICoreService> _coreFactory;
    private readonly Func<bool> _isExternalBusy;
    private readonly Action? _requestAppShutdown;
    private readonly Action _executeSystemShutdown;
    private readonly Func<DateTime> _nowProvider;
    private readonly int _betweenCoursesDelayMs;
    private readonly int _shutdownCountdownSeconds;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly Dictionary<string, DateTime> _lastTriggeredSlots = new(StringComparer.Ordinal);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _schedulerCts;
    private Task? _schedulerTask;
    private CancellationTokenSource? _activeRunCts;
    private CancellationTokenSource? _shutdownCountdownCts;
    private ScheduledTaskItem? _activeTask;
    private string _activeProgressText = string.Empty;
    private bool _isTaskRunning;
    private bool _isShutdownPending;
    private int _shutdownCountdownRemaining;
    private int _disposed;

    public ScheduledTaskService(
        GlobalSettings settings,
        ILogService logService,
        Func<GlobalSettings, ILogService, string, CancellationToken, ICoreService> coreFactory,
        Func<bool>? isExternalBusy = null,
        Action? requestAppShutdown = null,
        Action? executeSystemShutdown = null,
        int betweenCoursesDelayMs = 1500,
        int shutdownCountdownSeconds = 30,
        Func<DateTime>? nowProvider = null)
    {
        _settings = settings;
        _logService = logService;
        _coreFactory = coreFactory;
        _isExternalBusy = isExternalBusy ?? (() => false);
        _requestAppShutdown = requestAppShutdown;
        _executeSystemShutdown = executeSystemShutdown ?? (() => DefaultSystemShutdown(requestAppShutdown, logService));
        _betweenCoursesDelayMs = Math.Max(0, betweenCoursesDelayMs);
        _shutdownCountdownSeconds = Math.Max(0, shutdownCountdownSeconds);
        _nowProvider = nowProvider ?? (() => DateTime.Now);
    }

    public bool IsTaskRunning => _isTaskRunning;
    public ScheduledTaskItem? ActiveTask => _activeTask;
    public string ActiveProgressText => _activeProgressText;
    public bool IsShutdownPending => _isShutdownPending;
    public int ShutdownCountdownRemaining => _shutdownCountdownRemaining;

    public event Action? StateChanged;

    public void Start()
    {
        ThrowIfDisposed();
        lock (_stateLock)
        {
            if (_schedulerTask is { IsCompleted: false })
                return;

            _schedulerCts?.Dispose();
            _schedulerCts = new CancellationTokenSource();
            var token = _schedulerCts.Token;
            _schedulerTask = Task.Run(() => RunSchedulerLoopAsync(token), CancellationToken.None);
        }
    }

    public async Task<bool> RunTaskNowAsync(ScheduledTaskItem task)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(task);
        return await TryLaunchTaskAsync(task, triggeredBySchedule: false).ConfigureAwait(false);
    }

    public bool CancelRunningTask()
    {
        CancellationTokenSource? runCts;
        lock (_stateLock)
            runCts = _activeRunCts;

        if (runCts is null)
            return false;

        try { runCts.Cancel(); }
        catch (ObjectDisposedException) { }
        return true;
    }

    public bool CancelPendingShutdown()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _shutdownCountdownCts;
            _shutdownCountdownCts = null;
        }

        if (cts is null)
            return false;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }

        _isShutdownPending = false;
        _shutdownCountdownRemaining = 0;
        _logService.AddLog(LogLevel.Info, LogSource, "已取消定时任务完成后的自动关机");
        StateChanged?.Invoke();
        return true;
    }

    public Task CheckDueTasksOnceAsync() => EvaluateDueTasksAsync();

    private async Task RunSchedulerLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await EvaluateDueTasksAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task EvaluateDueTasksAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || _isTaskRunning || _isExternalBusy())
            return;

        var now = _nowProvider();
        ScheduledTaskItem? dueTask = null;
        var snapshot = await ReadScheduledTasksSnapshotAsync().ConfigureAwait(false);
        foreach (var candidate in snapshot)
        {
            if (!candidate.IsDueAt(now))
                continue;

            lock (_stateLock)
            {
                if (_lastTriggeredSlots.TryGetValue(candidate.Id, out var lastSlot) &&
                    lastSlot.Year == now.Year && lastSlot.Month == now.Month && lastSlot.Day == now.Day &&
                    lastSlot.Hour == now.Hour && lastSlot.Minute == now.Minute)
                {
                    continue;
                }
            }

            dueTask = candidate;
            break;
        }

        if (dueTask is not null)
            await TryLaunchTaskAsync(dueTask, triggeredBySchedule: true).ConfigureAwait(false);
    }

    private async Task<bool> TryLaunchTaskAsync(ScheduledTaskItem task, bool triggeredBySchedule)
    {
        if (!_runGate.Wait(0))
        {
            if (!triggeredBySchedule)
                _logService.AddLog(LogLevel.Error, LogSource, "当前已有定时任务正在执行，请等待完成或先停止后再启动");
            return false;
        }

        if (_isExternalBusy())
        {
            _runGate.Release();
            if (!triggeredBySchedule)
                _logService.AddLog(LogLevel.Error, LogSource, "当前正在进行手动刷课任务，请先停止后再启动定时任务");
            else
                _logService.AddLog(LogLevel.Info, LogSource, $"定时任务「{task.Name}」到点触发，但当前已有手动刷课在运行，本次跳过");
            return false;
        }

        var now = _nowProvider();
        lock (_stateLock)
            _lastTriggeredSlots[task.Id] = now;

        var runCts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _activeRunCts = runCts;
            _activeTask = task;
        }

        try
        {
            await ExecuteTaskAsync(task, runCts.Token).ConfigureAwait(false);
            return true;
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeRunCts, runCts))
                    _activeRunCts = null;
                _activeTask = null;
            }
            runCts.Dispose();
            _runGate.Release();
        }
    }

    private async Task ExecuteTaskAsync(ScheduledTaskItem task, CancellationToken cancellationToken)
    {
        var courses = (task.Courses ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (courses.Length == 0)
        {
            _logService.AddLog(LogLevel.Error, LogSource, $"定时任务「{task.Name}」未选择任何课程，无法执行");
            await UpdateTaskUiAsync(task, t =>
            {
                t.LastRunAt = _nowProvider();
                t.LastRunSummary = "未配置课程";
            }).ConfigureAwait(false);
            await _settings.SaveToJson().ConfigureAwait(false);
            return;
        }

        if (!LearningPlatformCatalog.IsSupported(task.Platform))
        {
            _logService.AddLog(LogLevel.Error, LogSource, $"定时任务「{task.Name}」所选平台「{task.Platform}」暂不支持");
            return;
        }

        foreach (var courseUrl in courses)
        {
            if (!LearningPlatformCatalog.TryValidateCourseUrl(task.Platform, courseUrl, out _, out var urlError))
            {
                _logService.AddLog(LogLevel.Error, LogSource, $"定时任务「{task.Name}」课程地址无效：{urlError}");
                await UpdateTaskUiAsync(task, t =>
                {
                    t.LastRunAt = _nowProvider();
                    t.LastRunSummary = "课程地址无效";
                }).ConfigureAwait(false);
                await _settings.SaveToJson().ConfigureAwait(false);
                return;
            }
        }

        LoginAccount? selectedAccount = null;
        if (task.UseAutoLogin)
        {
            selectedAccount = _settings.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, task.AccountId, StringComparison.Ordinal) &&
                string.Equals(a.Platform, task.Platform, StringComparison.Ordinal));
            if (selectedAccount is null)
            {
                _logService.AddLog(LogLevel.Error, LogSource, $"定时任务「{task.Name}」所选账号已删除或不可用，任务已中止");
                await UpdateTaskUiAsync(task, t =>
                {
                    t.LastRunAt = _nowProvider();
                    t.LastRunSummary = "账号不可用";
                }).ConfigureAwait(false);
                await _settings.SaveToJson().ConfigureAwait(false);
                return;
            }
        }

        var startTime = _nowProvider();
        _isTaskRunning = true;
        _activeProgressText = $"准备执行（共 {courses.Length} 门）";
        await UpdateTaskUiAsync(task, t =>
        {
            t.IsRunningNow = true;
            t.LastRunAt = startTime;
            t.LiveProgressText = $"准备执行（共 {courses.Length} 门）";
        }).ConfigureAwait(false);
        StateChanged?.Invoke();

        _logService.AddLog(LogLevel.Info, LogSource, $"开始执行定时任务「{task.Name}」（{task.Platform}，共 {courses.Length} 门课程）");

        var completedCount = 0;
        var cancelled = false;
        using var logScope = LogService.BeginTask($"定时·{task.Name}");

        try
        {
            for (var index = 0; index < courses.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var courseUrl = courses[index];
                var stepText = $"正在刷第 {index + 1}/{courses.Length} 门课程";
                _activeProgressText = stepText;
                await UpdateTaskUiAsync(task, t => t.LiveProgressText = stepText).ConfigureAwait(false);
                StateChanged?.Invoke();

                _logService.AddLog(LogLevel.Info, LogSource, $"[{task.Name}] {stepText}");

                var snapshot = _settings.CreateRunSnapshotFor(task.Platform, selectedAccount);
                var taskLog = new ScheduleTaskLog(_logService, $"{task.Name}({index + 1}/{courses.Length})");
                ICoreService? core = null;
                var loaded = false;
                var courseSucceeded = false;

                try
                {
                    core = _coreFactory(snapshot, taskLog, $"{task.Name}-{index + 1}", cancellationToken);
                    using var stopReg = cancellationToken.Register(core.Dispose);
                    loaded = await core.LoadPlaywright(courseUrl).ConfigureAwait(false);
                    if (loaded)
                    {
                        while (core.IsSessionActive && await core.ParsePage().ConfigureAwait(false))
                            cancellationToken.ThrowIfCancellationRequested();

                        cancellationToken.ThrowIfCancellationRequested();
                        await core.SaveLoginStateAsync().ConfigureAwait(false);
                        courseSucceeded = core.CompletedSuccessfully && !taskLog.HasErrors;
                    }
                    else
                    {
                        _logService.AddLog(LogLevel.Error, LogSource, $"[{task.Name}] 第 {index + 1}/{courses.Length} 门课程启动或登录失败");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logService.AddLog(LogLevel.Error, LogSource, $"[{task.Name}] 第 {index + 1}/{courses.Length} 门课程执行异常：{ex.Message}");
                }
                finally
                {
                    if (core is not null)
                    {
                        await UpdateTaskUiAsync(task, t => t.LiveProgressText = $"等待第 {index + 1}/{courses.Length} 门浏览器关闭…").ConfigureAwait(false);
                        StateChanged?.Invoke();
                        try { await core.CloseAsync().ConfigureAwait(false); }
                        catch { }
                        try { core.Dispose(); }
                        catch { }
                    }
                    snapshot.Dispose();
                    _logService.AddLog(LogLevel.Info, LogSource, $"[{task.Name}] 第 {index + 1}/{courses.Length} 门课程浏览器已关闭");
                }

                if (courseSucceeded)
                    completedCount++;

                if (index + 1 < courses.Length && _betweenCoursesDelayMs > 0)
                {
                    await UpdateTaskUiAsync(task, t => t.LiveProgressText = $"已关闭第 {index + 1} 门，准备启动第 {index + 2} 门…").ConfigureAwait(false);
                    StateChanged?.Invoke();
                    await Task.Delay(_betweenCoursesDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            _logService.AddLog(LogLevel.Info, LogSource, $"定时任务「{task.Name}」已手动停止");
        }
        finally
        {
            _isTaskRunning = false;
            _activeProgressText = string.Empty;
            var summary = cancelled
                ? $"已手动停止（完成 {completedCount}/{courses.Length} 门）"
                : $"最近执行：完成 {completedCount}/{courses.Length} 门课程";

            await UpdateTaskUiAsync(task, t =>
            {
                t.IsRunningNow = false;
                t.LiveProgressText = string.Empty;
                t.LastRunSummary = summary;
                if (!cancelled && t.RepeatMode == ScheduledTaskRepeatMode.Once)
                    t.IsEnabled = false;
            }).ConfigureAwait(false);

            await _settings.SaveToJson().ConfigureAwait(false);
            StateChanged?.Invoke();
        }

        if (cancelled)
            return;

        _logService.AddLog(LogLevel.Info, LogSource, $"定时任务「{task.Name}」全部课程执行结束（完成 {completedCount}/{courses.Length} 门）");

        switch (task.PostAction)
        {
            case ScheduledTaskPostAction.CloseApp:
                _logService.AddLog(LogLevel.Info, LogSource, $"定时任务「{task.Name}」已选择完成后关闭程序，即将退出");
                _requestAppShutdown?.Invoke();
                break;

            case ScheduledTaskPostAction.ShutdownComputer:
                await RunShutdownCountdownAsync(task.Name).ConfigureAwait(false);
                break;
        }
    }

    private async Task RunShutdownCountdownAsync(string taskName)
    {
        CancellationTokenSource cts;
        lock (_stateLock)
        {
            _shutdownCountdownCts?.Cancel();
            _shutdownCountdownCts?.Dispose();
            cts = new CancellationTokenSource();
            _shutdownCountdownCts = cts;
        }

        try
        {
            _isShutdownPending = true;
            for (var remaining = _shutdownCountdownSeconds; remaining > 0; remaining--)
            {
                cts.Token.ThrowIfCancellationRequested();
                _shutdownCountdownRemaining = remaining;
                StateChanged?.Invoke();
                if (remaining == _shutdownCountdownSeconds || remaining == 10 || remaining <= 5)
                    _logService.AddLog(LogLevel.Info, LogSource, $"定时任务「{taskName}」已完成，将在 {remaining} 秒后关闭计算机（可随时点击取消）");
                await Task.Delay(1000, cts.Token).ConfigureAwait(false);
            }

            cts.Token.ThrowIfCancellationRequested();
            _isShutdownPending = false;
            _shutdownCountdownRemaining = 0;
            StateChanged?.Invoke();
            _logService.AddLog(LogLevel.Info, LogSource, "正在执行定时关机…");
            _executeSystemShutdown();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_shutdownCountdownCts, cts))
                    _shutdownCountdownCts = null;
            }
            cts.Dispose();
        }
    }

    private Task<ScheduledTaskItem[]> ReadScheduledTasksSnapshotAsync()
    {
        var invoker = _settings.UiThreadInvoker;
        if (invoker is null)
            return Task.FromResult(_settings.ScheduledTasks.ToArray());

        var tcs = new TaskCompletionSource<ScheduledTaskItem[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        invoker(() =>
        {
            try { tcs.TrySetResult(_settings.ScheduledTasks.ToArray()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    private Task UpdateTaskUiAsync(ScheduledTaskItem task, Action<ScheduledTaskItem> update)
    {
        var invoker = _settings.UiThreadInvoker;
        if (invoker is null)
        {
            update(task);
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        invoker(() =>
        {
            try
            {
                update(task);
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private static void DefaultSystemShutdown(Action? requestAppShutdown, ILogService logService)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "shutdown.exe",
                    Arguments = "/s /t 5 /c \"Siua 定时刷课任务已完成，计算机即将关机\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
        }
        catch (Exception ex)
        {
            logService.AddLog(LogLevel.Error, LogSource, $"触发系统关机失败：{ex.Message}");
        }
        finally
        {
            requestAppShutdown?.Invoke();
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancelPendingShutdown();
        CancelRunningTask();

        CancellationTokenSource? schedulerCts;
        Task? schedulerTask;
        lock (_stateLock)
        {
            schedulerCts = _schedulerCts;
            _schedulerCts = null;
            schedulerTask = _schedulerTask;
            _schedulerTask = null;
        }

        try { schedulerCts?.Cancel(); }
        catch (ObjectDisposedException) { }

        if (schedulerTask is not null)
        {
            try { schedulerTask.Wait(1500); }
            catch { }
        }

        schedulerCts?.Dispose();
        _runGate.Dispose();
    }

    private sealed class ScheduleTaskLog(ILogService inner, string label) : ILogService
    {
        private int _hasErrors;
        public bool HasErrors => Volatile.Read(ref _hasErrors) != 0;
        public event Action<LogEntry>? OnLogAdded { add => inner.OnLogAdded += value; remove => inner.OnLogAdded -= value; }
        public event Action? OnLogCleared { add => inner.OnLogCleared += value; remove => inner.OnLogCleared -= value; }
        public void AddLog(string message)
        {
            using var scope = LogService.BeginTask(label);
            inner.AddLog(message);
        }
        public void AddLog(LogLevel level, string source, string message)
        {
            using var scope = LogService.BeginTask(label);
            if (level == LogLevel.Error)
                Interlocked.Exchange(ref _hasErrors, 1);
            inner.AddLog(level, source, message);
        }
        public void Clear() { }
    }
}
