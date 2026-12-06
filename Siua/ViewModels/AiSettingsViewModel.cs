using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Siua.Common;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>管理 AI 服务商与模型连接配置。</summary>
public partial class AiSettingsViewModel : ObservableObject
{
    public Action? RequestClose;
    private readonly ApiConnectionService _connectionTester;
    private CancellationTokenSource? _connectionTestCancellation;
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

    public AiSettingsViewModel(GlobalSettings globalSettings, ApiConnectionService connectionTester)
    {
        _connectionTester = connectionTester;
        _settings = globalSettings;
        _settings.CurrentAi.PropertyChanged += OnCurrentAiPropertyChanged;
        SelectedProvider = string.IsNullOrWhiteSpace(_settings.CurrentAi.AiProvider)
            ? "DeepSeek"
            : _settings.CurrentAi.AiProvider;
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
}
