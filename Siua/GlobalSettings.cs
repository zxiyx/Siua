using System;
using System.IO;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Newtonsoft.Json;
using Siua.Common;
using Siua.Services;

namespace Siua;

/// <summary>管理应用运行设置及其持久化状态。</summary>
public partial class GlobalSettings : ObservableObject, IDisposable
{
    private const int SaveDelayMilliseconds = 750;

    private readonly object _saveScheduleLock = new();
    private readonly object _overlayLock = new();
    private readonly SettingsStorageService _storage;
    private readonly Dictionary<string, ObservableCollection<string>> _coursesByPlatform =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginPreferences> _loginByPlatform = new(StringComparer.Ordinal);
    public ObservableCollection<LoginAccount> Accounts { get; } = [];
    [JsonIgnore] public LoginPreferences Login => GetOrCreateLogin(CurrentPlatform);
    private CancellationTokenSource? _saveDelayCts;
    private bool _isLoading;
    private bool _isInitialized;
    private int _isDisposed;
    private bool _transient;
    [JsonIgnore] public LoginStateStore LoginStates { get; private set; }
    [JsonIgnore] public long? RunLoginEpoch { get; private set; }
    [ObservableProperty] private bool _multiCourseMode;
    [ObservableProperty] private int _maxConcurrentCourses = 2;

    [ObservableProperty] private string _currentPlatform = "学习通";
    [ObservableProperty] private string _themeMode = "Light";
    [ObservableProperty] private string _accentColor = "neutral";
    [ObservableProperty] private string _pix2TextExecutablePath = Path.Combine("Pix2TextRuntime", "Scripts", "p2t.exe");
    [ObservableProperty] private string _pix2TextHost = "127.0.0.1";
    [ObservableProperty] private int _pix2TextPort = 8503;
    [ObservableProperty] private string _browserCannel = "系统默认";
    [ObservableProperty] private bool _jumpCompleted = true;
    [ObservableProperty] private int _chapterJumpInterval = 2000;
    [ObservableProperty] private int _aiAnsweringInterval = 2000;
    [ObservableProperty] private bool _tryFinishVideo;
    [ObservableProperty] private bool _isMuted = true;
    [ObservableProperty] private int _popupTimeout = 1500;
    [ObservableProperty] private double _videoPlayRate = 1.0;
    [ObservableProperty] private bool _regionScreenshot;
    [ObservableProperty] private bool _autoTest;
    [ObservableProperty] private bool _randomTest;
    [ObservableProperty] private bool _enableListeningTranscription;
    [ObservableProperty] private bool _hideLiveCaptionsWindow = true;
    [ObservableProperty] private int _liveCaptionsTailDelayMs = 2000;
    [ObservableProperty] private bool _autoStopLiveCaptionsAfterTest;
    [ObservableProperty] private bool _useChinaMirrorAcceleration = true;
    [ObservableProperty] private string _proxyUrl = string.Empty;
    [ObservableProperty] private string _proxyPort = string.Empty;
    [ObservableProperty] private string _proxyUsername = string.Empty;
    [ObservableProperty] private string _proxyPassword = string.Empty;
    [ObservableProperty] private string _gitHubMirrorUrl = string.Empty;
    [ObservableProperty] private string _pyPiMirrorUrl = string.Empty;
    [ObservableProperty] private string _huggingFaceMirrorUrl = string.Empty;
    [ObservableProperty] private bool _ignoreSystemPath;
    [ObservableProperty] private bool _enableOverlayInterceptor = true;
    [ObservableProperty] private bool _autoLearnOverlayOnError = true;
    [ObservableProperty] private bool _autoRecordManualOverlay = true;
    [ObservableProperty] private bool _enableBrowserOverlayAssist = true;
    [ObservableProperty] private bool _saveErrorHtml = true;

    public ObservableCollection<OverlayRule> OverlayRules { get; } = [];
    [JsonIgnore] public Action<Action>? UiThreadInvoker { get; set; }
    [JsonIgnore] private Action<OverlayRule>? _parentOverlayLearnedCallback;

    [ObservableProperty]
    [property: JsonIgnore]
    private string _userDataDir = string.Empty;

    [ObservableProperty] private ObservableCollection<string> _courses = [];
    [ObservableProperty] private AiModelBase _currentAi = new();

    [JsonIgnore] public string StorageDirectory => _storage.StorageDirectory;
    [JsonIgnore] public string SettingsFilePath => _storage.SettingsFilePath;
    [JsonIgnore] public string? LastSaveError => _storage.LastError;
    [JsonIgnore] internal Exception? LastSaveException => _storage.LastException;

    public GlobalSettings(string? storageDirectory = null)
    {
        _storage = new SettingsStorageService(storageDirectory);
        LoginStates = new LoginStateStore(_storage.StorageDirectory);
        UserDataDir = Path.Combine(_storage.StorageDirectory, "UserData");
        Directory.CreateDirectory(UserDataDir);
        _coursesByPlatform[CurrentPlatform] = Courses;

        PropertyChanged += HandleSettingsChanged;
        Courses.CollectionChanged += HandleCollectionChanged;
        Accounts.CollectionChanged += HandleAccountsChanged;
        OverlayRules.CollectionChanged += HandleOverlayRulesChanged;
        CurrentAi.PropertyChanged += HandleSettingsChanged;
        ResetOverlayRulesToBuiltIn();
    }

    public void LoadFromJson()
    {
        ThrowIfDisposed();
        _isLoading = true;
        SettingsLoadResult result;
        try
        {
            result = _storage.Load();
            if (result.Snapshot is not null)
            {
                ApplySnapshot(result.Snapshot);
            }
        }
        finally
        {
            _isLoading = false;
            _isInitialized = true;
        }

        var requiresCourseMigration = result.Snapshot?.Courses is { Length: > 0 } &&
                                      result.Snapshot.CoursesByPlatform is not { Count: > 0 };
        if (result.ShouldRewrite || requiresCourseMigration)
        {
            SaveToJson().GetAwaiter().GetResult();
        }
    }

    public Task SaveToJson()
    {
        ThrowIfDisposed();
        if (_transient) return Task.CompletedTask;
        return _storage.SaveAsync(CreateSnapshot());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        PropertyChanged -= HandleSettingsChanged;
        Courses.CollectionChanged -= HandleCollectionChanged;
        Accounts.CollectionChanged -= HandleAccountsChanged;
        OverlayRules.CollectionChanged -= HandleOverlayRulesChanged;
        foreach (var rule in OverlayRules) rule.PropertyChanged -= HandleSettingsChanged;
        foreach (var login in _loginByPlatform.Values) login.PropertyChanged -= HandleSettingsChanged;
        CurrentAi.PropertyChanged -= HandleSettingsChanged;
        CancelScheduledSave();

        // 最后一次落盘不重新开放已释放的设置对象。
        if (!_transient) _storage.SaveAsync(CreateSnapshot()).GetAwaiter().GetResult();
    }

    partial void OnCoursesChanging(ObservableCollection<string> value)
    {
        Courses.CollectionChanged -= HandleCollectionChanged;
    }

    partial void OnCoursesChanged(ObservableCollection<string> value)
    {
        _coursesByPlatform[CurrentPlatform] = value;
        value.CollectionChanged += HandleCollectionChanged;
    }

    partial void OnCurrentPlatformChanged(string value)
    {
        Courses = GetOrCreateCourses(value);
        OnPropertyChanged(nameof(Login));
    }

    public LoginAccount? GetSelectedLoginAccount() => Accounts.FirstOrDefault(account =>
        account.Platform == CurrentPlatform && account.Id == Login.SelectedAccountId);

    private LoginPreferences GetOrCreateLogin(string platform)
    {
        if (_loginByPlatform.TryGetValue(platform, out var login)) return login;
        login = new LoginPreferences();
        login.PropertyChanged += HandleSettingsChanged;
        _loginByPlatform[platform] = login;
        return login;
    }

    private void HandleAccountsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (!_isLoading)
        {
            foreach (var pair in _loginByPlatform)
                if (pair.Value.SelectedAccountId is { } id &&
                    !Accounts.Any(account => account.Id == id && account.Platform == pair.Key))
                {
                    pair.Value.SelectedAccountId = null;
                    pair.Value.Enabled = false;
                }
        }
        HandleCollectionChanged(sender, args);
    }

    partial void OnCurrentAiChanging(AiModelBase value)
    {
        CurrentAi.PropertyChanged -= HandleSettingsChanged;
    }

    partial void OnCurrentAiChanged(AiModelBase value)
    {
        value.PropertyChanged += HandleSettingsChanged;
    }

    partial void OnAutoTestChanged(bool value)
    {
        if (value)
            RandomTest = false;
    }

    partial void OnRandomTestChanged(bool value)
    {
        if (value)
            AutoTest = false;
    }

    private void HandleSettingsChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (_isInitialized && !_isLoading)
        {
            ScheduleSave();
        }
    }

    private void HandleCollectionChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        if (_isInitialized && !_isLoading)
        {
            ScheduleSave();
        }
    }

    private void ScheduleSave()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        CancellationTokenSource current;
        lock (_saveScheduleLock)
        {
            if (Volatile.Read(ref _isDisposed) != 0)
                return;
            // 取消和释放使用同一把锁；释放只由等待任务的 finally 负责。
            _saveDelayCts?.Cancel();
            current = new CancellationTokenSource();
            _saveDelayCts = current;
        }

        _ = SaveAfterDelayAsync(current);
    }

    private async Task SaveAfterDelayAsync(CancellationTokenSource delaySource)
    {
        try
        {
            await Task.Delay(SaveDelayMilliseconds, delaySource.Token).ConfigureAwait(false);
            await SaveToJson().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (delaySource.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            lock (_saveScheduleLock)
            {
                if (ReferenceEquals(_saveDelayCts, delaySource))
                {
                    _saveDelayCts = null;
                }
                delaySource.Dispose();
            }
        }
    }

    private void CancelScheduledSave()
    {
        lock (_saveScheduleLock)
        {
            _saveDelayCts?.Cancel();
            _saveDelayCts = null;
        }
    }

    private SettingsSnapshot CreateSnapshot() => new()
    {
        MultiCourseMode = MultiCourseMode,
        MaxConcurrentCourses = Math.Clamp(MaxConcurrentCourses, 1, 8),
        CurrentPlatform = CurrentPlatform,
        ThemeMode = ThemeMode,
        AccentColor = AccentColor,
        Pix2TextExecutablePath = Pix2TextExecutablePath,
        Pix2TextHost = Pix2TextHost,
        Pix2TextPort = Pix2TextPort,
        BrowserCannel = BrowserCannel,
        JumpCompleted = JumpCompleted,
        ChapterJumpInterval = ChapterJumpInterval,
        AiAnsweringInterval = AiAnsweringInterval,
        TryFinishVideo = TryFinishVideo,
        IsMuted = IsMuted,
        PopupTimeout = PopupTimeout,
        VideoPlayRate = VideoPlayRate,
        RegionScreenshot = RegionScreenshot,
        AutoTest = AutoTest,
        RandomTest = RandomTest,
        EnableListeningTranscription = EnableListeningTranscription,
        HideLiveCaptionsWindow = HideLiveCaptionsWindow,
        LiveCaptionsTailDelayMs = Math.Clamp(LiveCaptionsTailDelayMs, 500, 15000),
        AutoStopLiveCaptionsAfterTest = AutoStopLiveCaptionsAfterTest,
        UseChinaMirrorAcceleration = UseChinaMirrorAcceleration,
        ProxyUrl = ProxyUrl,
        ProxyPort = ProxyPort,
        ProxyUsername = ProxyUsername,
        ProxyPassword = ProxyPassword,
        GitHubMirrorUrl = GitHubMirrorUrl,
        PyPiMirrorUrl = PyPiMirrorUrl,
        HuggingFaceMirrorUrl = HuggingFaceMirrorUrl,
        IgnoreSystemPath = IgnoreSystemPath,
        EnableOverlayInterceptor = EnableOverlayInterceptor,
        AutoLearnOverlayOnError = AutoLearnOverlayOnError,
        AutoRecordManualOverlay = AutoRecordManualOverlay,
        EnableBrowserOverlayAssist = EnableBrowserOverlayAssist,
        SaveErrorHtml = SaveErrorHtml,
        OverlayRules = GetOverlayRulesSnapshot().Select(rule => rule.Clone()).ToArray(),
        Accounts = Accounts.ToArray(),
        LoginByPlatform = _loginByPlatform.ToDictionary(pair => pair.Key,
            pair => new LoginPreferences { Enabled = pair.Value.Enabled, SelectedAccountId = pair.Value.SelectedAccountId }),
        CoursesByPlatform = _coursesByPlatform.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.ToArray(),
            StringComparer.Ordinal),
        CurrentAi = new AiSettingsSnapshot
        {
            AiProvider = CurrentAi.AiProvider,
            Domain = CurrentAi.Domain,
            ModelName = CurrentAi.ModelName,
            ApiKey = CurrentAi.ApiKey
        }
    };

    private void ApplySnapshot(SettingsSnapshot snapshot)
    {
        MultiCourseMode = snapshot.MultiCourseMode;
        MaxConcurrentCourses = Math.Clamp(snapshot.MaxConcurrentCourses, 1, 8);
        var currentPlatform = ValueOrDefault(snapshot.CurrentPlatform, LearningPlatformCatalog.XueXiTong);
        _coursesByPlatform.Clear();
        foreach (var pair in snapshot.CoursesByPlatform ?? [])
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
                continue;

            _coursesByPlatform[pair.Key] = new ObservableCollection<string>(
                (pair.Value ?? []).Where(course => !string.IsNullOrWhiteSpace(course)));
        }

        if (snapshot.Courses is { Length: > 0 } &&
            !_coursesByPlatform.ContainsKey(currentPlatform))
        {
            _coursesByPlatform[currentPlatform] = new ObservableCollection<string>(
                snapshot.Courses.Where(course => !string.IsNullOrWhiteSpace(course)));
        }

        CurrentPlatform = currentPlatform;
        ThemeMode = NormalizeThemeMode(snapshot.ThemeMode);
        AccentColor = NormalizeAccentColor(snapshot.AccentColor);
        Courses = GetOrCreateCourses(currentPlatform);
        Pix2TextExecutablePath = ValueOrDefault(snapshot.Pix2TextExecutablePath,
            Path.Combine("Pix2TextRuntime", "Scripts", "p2t.exe"));
        Pix2TextHost = ValueOrDefault(snapshot.Pix2TextHost, "127.0.0.1");
        Pix2TextPort = snapshot.Pix2TextPort is > 0 and <= 65535 ? snapshot.Pix2TextPort : 8503;
        BrowserCannel = ValueOrDefault(snapshot.BrowserCannel, "系统默认");
        JumpCompleted = snapshot.JumpCompleted;
        ChapterJumpInterval = Math.Max(0, snapshot.ChapterJumpInterval);
        AiAnsweringInterval = Math.Max(0, snapshot.AiAnsweringInterval);
        TryFinishVideo = snapshot.TryFinishVideo;
        IsMuted = snapshot.IsMuted;
        PopupTimeout = Math.Max(0, snapshot.PopupTimeout);
        VideoPlayRate = double.IsFinite(snapshot.VideoPlayRate) && snapshot.VideoPlayRate > 0
            ? snapshot.VideoPlayRate
            : 1.0;
        RegionScreenshot = snapshot.RegionScreenshot;
        AutoTest = snapshot.AutoTest;
        RandomTest = snapshot.RandomTest;
        EnableListeningTranscription = snapshot.EnableListeningTranscription;
        HideLiveCaptionsWindow = snapshot.HideLiveCaptionsWindow;
        LiveCaptionsTailDelayMs = snapshot.LiveCaptionsTailDelayMs is >= 500 and <= 15000
            ? snapshot.LiveCaptionsTailDelayMs
            : Math.Clamp(snapshot.LiveCaptionsTailDelayMs <= 0 ? 2000 : snapshot.LiveCaptionsTailDelayMs, 500, 15000);
        AutoStopLiveCaptionsAfterTest = snapshot.AutoStopLiveCaptionsAfterTest;
        UseChinaMirrorAcceleration = snapshot.UseChinaMirrorAcceleration;
        ProxyUrl = snapshot.ProxyUrl ?? string.Empty;
        ProxyPort = snapshot.ProxyPort ?? string.Empty;
        ProxyUsername = snapshot.ProxyUsername ?? string.Empty;
        ProxyPassword = snapshot.ProxyPassword ?? string.Empty;
        GitHubMirrorUrl = snapshot.GitHubMirrorUrl ?? string.Empty;
        PyPiMirrorUrl = snapshot.PyPiMirrorUrl ?? string.Empty;
        HuggingFaceMirrorUrl = snapshot.HuggingFaceMirrorUrl ?? string.Empty;
        IgnoreSystemPath = snapshot.IgnoreSystemPath;
        EnableOverlayInterceptor = snapshot.EnableOverlayInterceptor;
        AutoLearnOverlayOnError = snapshot.AutoLearnOverlayOnError;
        AutoRecordManualOverlay = snapshot.AutoRecordManualOverlay;
        EnableBrowserOverlayAssist = snapshot.EnableBrowserOverlayAssist;
        SaveErrorHtml = snapshot.SaveErrorHtml;

        ApplyOverlayRulesSnapshot(snapshot.OverlayRules);

        Accounts.Clear();
        foreach (var account in (snapshot.Accounts ?? []).Where(account => account is not null &&
                     !string.IsNullOrWhiteSpace(account.Id) && !string.IsNullOrWhiteSpace(account.Username) &&
                     LearningPlatformCatalog.IsSupported(account.Platform)).DistinctBy(account => account.Id))
            Accounts.Add(account);
        foreach (var login in _loginByPlatform.Values) login.PropertyChanged -= HandleSettingsChanged;
        _loginByPlatform.Clear();
        foreach (var pair in snapshot.LoginByPlatform ?? [])
        {
            if (!LearningPlatformCatalog.IsSupported(pair.Key) || pair.Value is null) continue;
            var login = GetOrCreateLogin(pair.Key);
            login.SelectedAccountId = Accounts.Any(account => account.Platform == pair.Key && account.Id == pair.Value.SelectedAccountId)
                ? pair.Value.SelectedAccountId : null;
            login.Enabled = pair.Value.Enabled && login.SelectedAccountId is not null;
        }
        OnPropertyChanged(nameof(Login));

        var ai = snapshot.CurrentAi ?? new AiSettingsSnapshot();
        CurrentAi.AiProvider = ai.AiProvider;
        CurrentAi.Domain = ai.Domain;
        CurrentAi.ModelName = ai.ModelName;
        CurrentAi.ApiKey = ai.ApiKey;
    }

    private static string ValueOrDefault(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string NormalizeThemeMode(string? value)
    {
        if (string.Equals(value, "Dark", StringComparison.OrdinalIgnoreCase)) return "Dark";
        if (string.Equals(value, "System", StringComparison.OrdinalIgnoreCase)) return "System";
        return "Light";
    }

    private static string NormalizeAccentColor(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "blue" or "purple" or "green" or "orange" or "pink" or "red"
            ? normalized
            : "neutral";
    }

    /// <summary>运行中的任务使用独立配置；释放快照绝不覆盖用户设置。</summary>
    public GlobalSettings CreateRunSnapshot()
    {
        var copy = new GlobalSettings(_storage.StorageDirectory)
        {
            _transient = true,
            LoginStates = LoginStates,
            _parentOverlayLearnedCallback = rule => TryAddOverlayRule(rule.Clone(), out _)
        };
        copy.ApplySnapshot(CreateSnapshot());
        if (copy.GetSelectedLoginAccount() is { } account) copy.RunLoginEpoch = LoginStates.Epoch(account);
        return copy;
    }

    public IReadOnlyList<OverlayRule> GetOverlayRulesSnapshot()
    {
        lock (_overlayLock)
        {
            return OverlayRules.Select(r => r.Clone()).ToArray();
        }
    }

    public bool IsBuiltInRuleEnabled(string builtInId)
    {
        if (!EnableOverlayInterceptor)
            return false;
        lock (_overlayLock)
        {
            var match = OverlayRules.FirstOrDefault(r => string.Equals(r.Id, builtInId, StringComparison.Ordinal));
            return match?.IsEnabled ?? true;
        }
    }

    public bool HasBuiltInContainer(string? containerSelector, string? platform)
    {
        if (string.IsNullOrWhiteSpace(containerSelector))
            return false;

        lock (_overlayLock)
        {
            return OverlayRules.Any(r =>
                r.Source == OverlayRuleSource.BuiltIn &&
                r.MatchesContainer(containerSelector, platform));
        }
    }

    public bool TryAddOverlayRule(OverlayRule rule, out OverlayRule? existingRule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (string.IsNullOrWhiteSpace(rule.Id))
            rule.Id = Guid.NewGuid().ToString("N");

        OverlayRule? pendingUiAdd = null;
        Action<Action>? uiInvoker;
        lock (_overlayLock)
        {
            existingRule = OverlayRules.FirstOrDefault(existing => existing.MatchesSignature(rule));
            if (existingRule is not null)
                return false;

            uiInvoker = UiThreadInvoker;
            if (uiInvoker is null)
            {
                OverlayRules.Add(rule);
            }
            else
            {
                pendingUiAdd = rule;
            }
        }

        if (pendingUiAdd is not null && uiInvoker is not null)
        {
            var ruleToAdd = pendingUiAdd;
            uiInvoker(() =>
            {
                lock (_overlayLock)
                {
                    if (OverlayRules.Any(existing => existing.MatchesSignature(ruleToAdd)))
                        return;
                    OverlayRules.Add(ruleToAdd);
                }
            });
        }

        _parentOverlayLearnedCallback?.Invoke(rule.Clone());
        if (_isInitialized && !_isLoading)
            ScheduleSave();
        return true;
    }

    public bool RemoveOverlayRule(OverlayRule? rule)
    {
        if (rule is null || !rule.CanDelete)
            return false;

        lock (_overlayLock)
        {
            var target = OverlayRules.FirstOrDefault(r => ReferenceEquals(r, rule) || string.Equals(r.Id, rule.Id, StringComparison.Ordinal));
            if (target is null || !target.CanDelete)
                return false;
            return OverlayRules.Remove(target);
        }
    }

    private void HandleOverlayRulesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.NewItems is not null)
            foreach (OverlayRule item in args.NewItems) item.PropertyChanged += HandleSettingsChanged;
        if (args.OldItems is not null)
            foreach (OverlayRule item in args.OldItems) item.PropertyChanged -= HandleSettingsChanged;
        HandleCollectionChanged(sender, args);
    }

    private void ResetOverlayRulesToBuiltIn()
    {
        lock (_overlayLock)
        {
            foreach (var old in OverlayRules) old.PropertyChanged -= HandleSettingsChanged;
            OverlayRules.Clear();
            foreach (var builtIn in OverlayRuleDefaults.CreateBuiltInRules())
                OverlayRules.Add(builtIn);
        }
    }

    private void ApplyOverlayRulesSnapshot(OverlayRule[]? savedRules)
    {
        lock (_overlayLock)
        {
            foreach (var old in OverlayRules) old.PropertyChanged -= HandleSettingsChanged;
            OverlayRules.Clear();

            var savedList = (savedRules ?? [])
                .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.ContainerSelector))
                .ToList();

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var builtIn in OverlayRuleDefaults.CreateBuiltInRules())
            {
                var savedBuiltIn = savedList.FirstOrDefault(r => string.Equals(r.Id, builtIn.Id, StringComparison.Ordinal));
                if (savedBuiltIn is not null)
                    builtIn.IsEnabled = savedBuiltIn.IsEnabled;
                seenIds.Add(builtIn.Id);
                OverlayRules.Add(builtIn);
            }

            foreach (var custom in savedList)
            {
                if (custom.Source == OverlayRuleSource.BuiltIn || string.IsNullOrWhiteSpace(custom.Id))
                    continue;
                if (!seenIds.Add(custom.Id))
                    continue;
                OverlayRules.Add(custom.Clone());
            }
        }
    }

    private ObservableCollection<string> GetOrCreateCourses(string platform)
    {
        if (_coursesByPlatform.TryGetValue(platform, out var courses))
            return courses;

        courses = [];
        _coursesByPlatform[platform] = courses;
        return courses;
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);
}
