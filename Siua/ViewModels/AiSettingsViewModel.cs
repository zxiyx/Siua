using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Siua.Common;
using Siua.Controls;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>AI 用量图表展示的指标维度。</summary>
public enum AiUsageMetricKind
{
    Tokens,
    Requests,
    Latency
}

/// <summary>管理 AI 服务商、模型连接配置与本地用量统计视图。</summary>
public partial class AiSettingsViewModel : ObservableObject, IDisposable
{
    public Action? RequestClose;
    private readonly ApiConnectionService _connectionTester;
    private readonly AiUsageService? _usageService;
    private CancellationTokenSource? _connectionTestCancellation;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestButtonText))]
    private bool _isTestingConnection;
    [ObservableProperty] private bool _isConnectionInfoOpen;
    [ObservableProperty] private string _connectionInfoMessage = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnectionSuccess))]
    [NotifyPropertyChangedFor(nameof(IsConnectionWarning))]
    [NotifyPropertyChangedFor(nameof(IsConnectionError))]
    private NotificationType _connectionInfoSeverity = NotificationType.Information;
    public bool IsConnectionSuccess => ConnectionInfoSeverity == NotificationType.Success;
    public bool IsConnectionWarning => ConnectionInfoSeverity == NotificationType.Warning;
    public bool IsConnectionError => ConnectionInfoSeverity == NotificationType.Error;

    public string TestButtonText => IsTestingConnection ? "检测中…" : "检测连通";
    public string ResolvedEndpointText => string.IsNullOrWhiteSpace(Settings.CurrentAi.Domain)
        ? "未设置接口地址"
        : Settings.CurrentAi.Domain;

    private static readonly Dictionary<string, AiProvider> ConfigMap =
        AiProviderService.Providers.ToDictionary(p => p.Provider, p => p);
    public bool IsCustom => SelectedProvider == "自定义";
    public string[] Providers { get; } = AiProviderService.Providers.Select(p => p.Provider).Append("自定义").ToArray();
    [ObservableProperty]
    private string _selectedProvider = string.Empty;

    [ObservableProperty]
    private GlobalSettings _settings;

    // --- Usage Display State ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBarMode))]
    [NotifyPropertyChangedFor(nameof(IsAreaMode))]
    [NotifyPropertyChangedFor(nameof(IsLineMode))]
    private UsageChartVariant _chartMode = UsageChartVariant.Bar;

    public bool IsBarMode => ChartMode == UsageChartVariant.Bar;
    public bool IsAreaMode => ChartMode == UsageChartVariant.Area;
    public bool IsLineMode => ChartMode == UsageChartVariant.Line;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRange7Days))]
    [NotifyPropertyChangedFor(nameof(IsRange14Days))]
    [NotifyPropertyChangedFor(nameof(IsRange30Days))]
    private int _selectedRangeDays = 14;

    public bool IsRange7Days => SelectedRangeDays == 7;
    public bool IsRange14Days => SelectedRangeDays == 14;
    public bool IsRange30Days => SelectedRangeDays == 30;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTokensMetric))]
    [NotifyPropertyChangedFor(nameof(IsRequestsMetric))]
    [NotifyPropertyChangedFor(nameof(IsLatencyMetric))]
    [NotifyPropertyChangedFor(nameof(MainChartUnitSuffix))]
    private AiUsageMetricKind _selectedMetric = AiUsageMetricKind.Tokens;

    public bool IsTokensMetric => SelectedMetric == AiUsageMetricKind.Tokens;
    public bool IsRequestsMetric => SelectedMetric == AiUsageMetricKind.Requests;
    public bool IsLatencyMetric => SelectedMetric == AiUsageMetricKind.Latency;

    public string MainChartUnitSuffix => SelectedMetric switch
    {
        AiUsageMetricKind.Requests => " 次",
        AiUsageMetricKind.Latency => " ms",
        _ => " tok"
    };

    [ObservableProperty] private string _headlineMetricTitle = "总 Tokens";
    [ObservableProperty] private string _headlineMetricValue = "0";
    [ObservableProperty] private string _usageDeltaText = string.Empty;
    [ObservableProperty] private bool _hasUsageDelta;
    [ObservableProperty] private bool _isUsageDeltaPositive;
    [ObservableProperty] private bool _isUsageDeltaNegative;
    [ObservableProperty] private string _dateRangeText = string.Empty;

    [ObservableProperty] private string _totalTokensText = "0";
    [ObservableProperty] private string _promptTokensText = "0";
    [ObservableProperty] private string _completionTokensText = "0";
    [ObservableProperty] private string _todayTokensText = "0";
    [ObservableProperty] private string _totalRequestsText = "0";
    [ObservableProperty] private string _successRateText = "0%";
    [ObservableProperty] private string _avgTokensPerCallText = "0";
    [ObservableProperty] private string _avgLatencyText = "0 ms";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearUsageCommand))]
    private bool _hasAnyUsage;

    [ObservableProperty] private IReadOnlyList<double> _mainChartValues = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<double> _mainChartPreviousValues = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<string> _mainChartLabels = Array.Empty<string>();
    [ObservableProperty] private IReadOnlyList<string> _mainChartTooltips = Array.Empty<string>();
    [ObservableProperty] private IReadOnlyList<double> _tokensSparklineValues = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<double> _requestsSparklineValues = Array.Empty<double>();
    [ObservableProperty] private IReadOnlyList<double> _latencySparklineValues = Array.Empty<double>();

    public AiSettingsViewModel(
        GlobalSettings globalSettings,
        ApiConnectionService connectionTester,
        AiUsageService? usageService = null)
    {
        _connectionTester = connectionTester;
        _usageService = usageService;
        _settings = globalSettings;
        _settings.CurrentAi.PropertyChanged += OnCurrentAiPropertyChanged;
        SelectedProvider = string.IsNullOrWhiteSpace(_settings.CurrentAi.AiProvider)
            ? "DeepSeek"
            : _settings.CurrentAi.AiProvider;

        if (_usageService is not null)
            _usageService.UsageChanged += OnUsageChanged;

        RefreshUsageSnapshot();
    }

    private void OnUsageChanged()
    {
        if (_disposed)
            return;

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                    RefreshUsageSnapshot();
            });
            return;
        }

        RefreshUsageSnapshot();
    }

    public void RefreshUsageSnapshot()
    {
        AiUsageService source = _usageService ?? new AiUsageService();
        AiUsageWindowSummary summary = source.GetWindowSummary(SelectedRangeDays);

        DateRangeText = summary.DateRangeLabel;
        TotalTokensText = AiUsageService.FormatCompactNumber(summary.TotalTokens);
        PromptTokensText = AiUsageService.FormatCompactNumber(summary.PromptTokens);
        CompletionTokensText = AiUsageService.FormatCompactNumber(summary.CompletionTokens);
        TodayTokensText = AiUsageService.FormatCompactNumber(summary.TodayTokens);
        TotalRequestsText = AiUsageService.FormatCompactNumber(summary.TotalRequests);
        SuccessRateText = summary.TotalRequests > 0
            ? $"{summary.SuccessRatePercent:0.#}%"
            : "--";
        AvgTokensPerCallText = summary.TotalRequests > 0
            ? $"{AiUsageService.FormatCompactNumber(summary.AvgTokensPerCall)} tok"
            : "0 tok";
        AvgLatencyText = summary.TotalRequests > 0
            ? AiUsageService.FormatLatency(summary.AvgLatencyMs)
            : "--";
        HasAnyUsage = summary.TotalRequests > 0 || summary.TotalTokens > 0;

        var tokensSeries = new double[summary.CurrentSeries.Count];
        var prevTokensSeries = new double[summary.PreviousSeries.Count];
        var requestsSeries = new double[summary.CurrentSeries.Count];
        var prevRequestsSeries = new double[summary.PreviousSeries.Count];
        var latencySeries = new double[summary.CurrentSeries.Count];
        var prevLatencySeries = new double[summary.PreviousSeries.Count];
        var labels = new string[summary.CurrentSeries.Count];
        var tooltips = new string[summary.CurrentSeries.Count];

        for (int i = 0; i < summary.CurrentSeries.Count; i++)
        {
            DailyAiUsage cur = summary.CurrentSeries[i];
            DailyAiUsage prev = summary.PreviousSeries[i];

            tokensSeries[i] = cur.TotalTokens;
            prevTokensSeries[i] = prev.TotalTokens;
            requestsSeries[i] = cur.RequestCount;
            prevRequestsSeries[i] = prev.RequestCount;
            latencySeries[i] = cur.RequestCount > 0 ? cur.TotalElapsedMs / (double)cur.RequestCount : 0;
            prevLatencySeries[i] = prev.RequestCount > 0 ? prev.TotalElapsedMs / (double)prev.RequestCount : 0;

            labels[i] = DateOnly.TryParseExact(cur.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d)
                ? $"{d.Month}/{d.Day}"
                : cur.Date;

            tooltips[i] = SelectedMetric switch
            {
                AiUsageMetricKind.Requests =>
                    $"{cur.RequestCount} 次调用 · 成功 {cur.SuccessCount}",
                AiUsageMetricKind.Latency =>
                    cur.RequestCount > 0
                        ? $"均值 {AiUsageService.FormatLatency(latencySeries[i])} · {cur.RequestCount} 次"
                        : "当日无调用",
                _ =>
                    $"{AiUsageService.FormatCompactNumber(cur.TotalTokens)} tok · {cur.RequestCount} 次"
            };
        }

        TokensSparklineValues = tokensSeries;
        RequestsSparklineValues = requestsSeries;
        LatencySparklineValues = latencySeries;
        MainChartLabels = labels;
        MainChartTooltips = tooltips;

        double? delta;
        switch (SelectedMetric)
        {
            case AiUsageMetricKind.Requests:
                HeadlineMetricTitle = $"调用次数（{SelectedRangeDays}天）";
                HeadlineMetricValue = TotalRequestsText;
                MainChartValues = requestsSeries;
                MainChartPreviousValues = prevRequestsSeries;
                delta = summary.RequestsDeltaPercent;
                break;
            case AiUsageMetricKind.Latency:
                HeadlineMetricTitle = $"平均响应耗时（{SelectedRangeDays}天）";
                HeadlineMetricValue = summary.TotalRequests > 0 ? AvgLatencyText : "0 ms";
                MainChartValues = latencySeries;
                MainChartPreviousValues = prevLatencySeries;
                delta = summary.LatencyDeltaPercent;
                break;
            default:
                HeadlineMetricTitle = $"Tokens 消耗（{SelectedRangeDays}天）";
                HeadlineMetricValue = TotalTokensText;
                MainChartValues = tokensSeries;
                MainChartPreviousValues = prevTokensSeries;
                delta = summary.TokensDeltaPercent;
                break;
        }

        if (delta is double dVal)
        {
            HasUsageDelta = true;
            string sign = dVal > 0 ? "+" : string.Empty;
            UsageDeltaText = $"{sign}{dVal:0.#}%";
            bool positiveIsGood = SelectedMetric == AiUsageMetricKind.Latency ? dVal <= 0 : dVal >= 0;
            IsUsageDeltaPositive = positiveIsGood;
            IsUsageDeltaNegative = !positiveIsGood;
        }
        else
        {
            HasUsageDelta = false;
            UsageDeltaText = string.Empty;
            IsUsageDeltaPositive = false;
            IsUsageDeltaNegative = false;
        }
    }

    [RelayCommand]
    private void SelectChartMode(string? mode)
    {
        ChartMode = mode?.Trim().ToLowerInvariant() switch
        {
            "area" => UsageChartVariant.Area,
            "line" => UsageChartVariant.Line,
            _ => UsageChartVariant.Bar
        };
    }

    [RelayCommand]
    private void SelectRangeDays(string? daysText)
    {
        if (!int.TryParse(daysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int days))
            return;
        SelectedRangeDays = days switch
        {
            <= 7 => 7,
            <= 14 => 14,
            _ => 30
        };
        RefreshUsageSnapshot();
    }

    [RelayCommand]
    private void SelectMetric(string? metric)
    {
        SelectedMetric = metric?.Trim().ToLowerInvariant() switch
        {
            "requests" => AiUsageMetricKind.Requests,
            "latency" => AiUsageMetricKind.Latency,
            _ => AiUsageMetricKind.Tokens
        };
        RefreshUsageSnapshot();
    }

    private bool CanClearUsage() => HasAnyUsage && _usageService is not null;

    [RelayCommand(CanExecute = nameof(CanClearUsage))]
    private void ClearUsage()
    {
        _usageService?.Clear();
        RefreshUsageSnapshot();
    }

    private void OnCurrentAiPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AiModelBase.Domain))
            OnPropertyChanged(nameof(ResolvedEndpointText));
    }

    partial void OnSelectedProviderChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (value == "自定义")
        {
            Settings.CurrentAi.AiProvider = value;
            OnPropertyChanged(nameof(IsCustom));
            OnPropertyChanged(nameof(ResolvedEndpointText));
            return;
        }
        if (ConfigMap.TryGetValue(value, out var config))
        {
            Settings.CurrentAi.Domain = config.Domain;
            Settings.CurrentAi.AiProvider = config.Provider;
        }
        OnPropertyChanged(nameof(IsCustom));
        OnPropertyChanged(nameof(ResolvedEndpointText));
    }

    [RelayCommand]
    private async Task TestApiConnection()
    {
        using var cancellation = new CancellationTokenSource();
        _connectionTestCancellation = cancellation;
        IsTestingConnection = true;
        IsConnectionInfoOpen = false;
        try
        {
            var result = await _connectionTester.TestAsync(Settings.CurrentAi.Domain, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            ConnectionInfoMessage = $"连通{(result.IsSuccess ? "正常" : "错误")}（{result.ElapsedMilliseconds} ms）";
            ConnectionInfoSeverity = result.IsSuccess ? NotificationType.Success : NotificationType.Error;
            IsConnectionInfoOpen = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            _connectionTestCancellation = null;
            IsTestingConnection = false;
        }
    }

    [RelayCommand]
    private void DismissConnectionInfo() => IsConnectionInfoOpen = false;

    public void CancelPendingConnectionTest() => _connectionTestCancellation?.Cancel();

    [RelayCommand]
    private void Close()
    {
        _connectionTestCancellation?.Cancel();
        IsConnectionInfoOpen = false;
        RequestClose?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Settings.CurrentAi.PropertyChanged -= OnCurrentAiPropertyChanged;
        if (_usageService is not null)
            _usageService.UsageChanged -= OnUsageChanged;
        _connectionTestCancellation?.Cancel();
        _connectionTestCancellation?.Dispose();
    }
}
