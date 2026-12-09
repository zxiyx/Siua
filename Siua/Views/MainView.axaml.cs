using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Material.Icons;
using Siua.ViewModels;

namespace Siua.Views;

/// <summary>承载应用导航与页面内容的主窗口，支持窗口尺寸记忆与托盘最小化确认。</summary>
public partial class MainView : Window
{
    private CancellationTokenSource? _updateCheckCts;
    private MainViewModel? _boundVm;
    private bool _forceExit;

    public MainView()
    {
        InitializeComponent();
        PropertyChanged += OnWindowPropertyChanged;
        UpdateWindowChromeState();
    }

    public void RequestForceExit()
    {
        _forceExit = true;
        Close();
    }

    public void RestoreFromTray()
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is not MainViewModel vm)
            return;

        if (!ReferenceEquals(_boundVm, vm))
        {
            if (_boundVm is not null)
            {
                _boundVm.MinimizeToTrayRequested -= OnMinimizeToTrayRequested;
                _boundVm.ForceExitRequested -= OnForceExitRequested;
            }
            _boundVm = vm;
            _boundVm.MinimizeToTrayRequested += OnMinimizeToTrayRequested;
            _boundVm.ForceExitRequested += OnForceExitRequested;

            if (vm.Settings is { } s)
            {
                if (double.IsFinite(s.WindowWidth) && s.WindowWidth >= MinWidth)
                    Width = s.WindowWidth;
                if (double.IsFinite(s.WindowHeight) && s.WindowHeight >= MinHeight)
                    Height = s.WindowHeight;
                if (s.WindowMaximized)
                    WindowState = WindowState.Maximized;
            }
        }

        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource();
        _ = vm.CheckForUpdatesAsync(_updateCheckCts.Token);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SaveWindowGeometry();

        if (!_forceExit && DataContext is MainViewModel vm)
        {
            if (vm.Settings?.MinimizeToTrayOnClose == true)
            {
                e.Cancel = true;
                Hide();
                base.OnClosing(e);
                return;
            }

            if (vm.HasActiveOrScheduledWork(out var summary))
            {
                e.Cancel = true;
                vm.ShowCloseConfirm(summary);
                base.OnClosing(e);
                return;
            }
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.MinimizeToTrayRequested -= OnMinimizeToTrayRequested;
            _boundVm.ForceExitRequested -= OnForceExitRequested;
            _boundVm = null;
        }
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
        base.OnClosed(e);
    }

    private void OnMinimizeToTrayRequested() => Hide();
    private void OnForceExitRequested() => RequestForceExit();

    private void SaveWindowGeometry()
    {
        if (_boundVm?.Settings is not { } settings)
            return;

        settings.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            if (double.IsFinite(Width) && Width >= MinWidth)
                settings.WindowWidth = Math.Round(Width);
            if (double.IsFinite(Height) && Height >= MinHeight)
                settings.WindowHeight = Math.Round(Height);
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty || e.Property == OffScreenMarginProperty)
            UpdateWindowChromeState();
    }

    private void UpdateWindowChromeState()
    {
        Padding = WindowState == WindowState.Maximized ? OffScreenMargin : default;
        if (MaximizeIcon is not null)
        {
            MaximizeIcon.Kind = WindowState == WindowState.Maximized
                ? MaterialIconKind.WindowRestore
                : MaterialIconKind.WindowMaximize;
        }
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        BeginMoveDrag(e);
    }

    private void MinimizeButton_Click(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object? sender, RoutedEventArgs e) =>
        ToggleMaximize();

    private void CloseButton_Click(object? sender, RoutedEventArgs e) =>
        Close();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }
}
