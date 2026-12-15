using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using Siua.Common;
using Siua.Interfaces;
using Siua.Services;
using Siua.ViewModels;
using Siua.Views;
using Siua.Views.Pages;

namespace Siua;

/// <summary>负责应用启动、依赖注册与主窗口初始化。</summary>
public partial class App : Application
{
    private static readonly string[] AccentResourceKeys =
    [
        "TuiAccent",
        "TuiAccentHover",
        "TuiAccentPressed",
        "TuiOnAccent",
        "SystemControlHighlightAccentBrush",
        "CheckBoxCheckBackgroundFillChecked",
        "CheckBoxCheckBackgroundFillCheckedPointerOver",
        "CheckBoxCheckBackgroundFillCheckedPressed",
        "CheckBoxCheckBackgroundStrokeChecked",
        "CheckBoxCheckBackgroundStrokeCheckedPointerOver",
        "CheckBoxCheckGlyphForegroundChecked",
        "ToggleSwitchFillOn",
        "ToggleSwitchFillOnPointerOver",
        "ToggleSwitchFillOnPressed",
        "ToggleSwitchStrokeOn",
        "ToggleSwitchKnobFillOn",
        "ToggleSwitchKnobFillOnPointerOver"
    ];

    private static readonly Dictionary<string, (Color Base, Color Hover, Color Pressed, Color OnAccent)> AccentPalette =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["blue"] = (Color.Parse("#3B82F6"), Color.Parse("#2563EB"), Color.Parse("#1D4ED8"), Color.Parse("#FFFFFF")),
            ["purple"] = (Color.Parse("#8B5CF6"), Color.Parse("#7C3AED"), Color.Parse("#6D28D9"), Color.Parse("#FFFFFF")),
            ["green"] = (Color.Parse("#22A35A"), Color.Parse("#1C8C4D"), Color.Parse("#16753F"), Color.Parse("#FFFFFF")),
            ["orange"] = (Color.Parse("#F0882A"), Color.Parse("#DD771D"), Color.Parse("#C56614"), Color.Parse("#141414")),
            ["pink"] = (Color.Parse("#E5508A"), Color.Parse("#D33D78"), Color.Parse("#BA2D64"), Color.Parse("#FFFFFF")),
            ["red"] = (Color.Parse("#E5484D"), Color.Parse("#D1363B"), Color.Parse("#B9282D"), Color.Parse("#FFFFFF"))
        };

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public static void ApplyTheme(string? themeMode)
    {
        if (Current is not { } app)
            return;

        app.RequestedThemeVariant = themeMode?.Trim().ToLowerInvariant() switch
        {
            "dark" => ThemeVariant.Dark,
            "system" => ThemeVariant.Default,
            _ => ThemeVariant.Light
        };
    }

    public static void ApplyAccent(string? accentColor)
    {
        if (Current is not { } app)
            return;

        var key = accentColor?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(key) || key == "neutral" || !AccentPalette.TryGetValue(key, out var palette))
        {
            foreach (var resourceKey in AccentResourceKeys)
                app.Resources.Remove(resourceKey);
            return;
        }

        var baseBrush = new SolidColorBrush(palette.Base);
        var hoverBrush = new SolidColorBrush(palette.Hover);
        var pressedBrush = new SolidColorBrush(palette.Pressed);
        var onAccentBrush = new SolidColorBrush(palette.OnAccent);

        app.Resources["TuiAccent"] = baseBrush;
        app.Resources["TuiAccentHover"] = hoverBrush;
        app.Resources["TuiAccentPressed"] = pressedBrush;
        app.Resources["TuiOnAccent"] = onAccentBrush;

        app.Resources["SystemControlHighlightAccentBrush"] = baseBrush;
        app.Resources["CheckBoxCheckBackgroundFillChecked"] = baseBrush;
        app.Resources["CheckBoxCheckBackgroundFillCheckedPointerOver"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundFillCheckedPressed"] = pressedBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeChecked"] = baseBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = hoverBrush;
        app.Resources["CheckBoxCheckGlyphForegroundChecked"] = onAccentBrush;

        app.Resources["ToggleSwitchFillOn"] = baseBrush;
        app.Resources["ToggleSwitchFillOnPointerOver"] = hoverBrush;
        app.Resources["ToggleSwitchFillOnPressed"] = pressedBrush;
        app.Resources["ToggleSwitchStrokeOn"] = baseBrush;
        app.Resources["ToggleSwitchKnobFillOn"] = onAccentBrush;
        app.Resources["ToggleSwitchKnobFillOnPointerOver"] = onAccentBrush;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var services = new ServiceCollection();
            services.AddSingleton(desktop);
            var views = ConfigureViews(services);
            var provider = ConfigureServices(services, desktop);
            var settings = provider.GetRequiredService<GlobalSettings>();
            settings.UiThreadInvoker = action =>
            {
                if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Avalonia.Threading.Dispatcher.UIThread.Post(action);
            };
            ApplyTheme(settings.ThemeMode);
            ApplyAccent(settings.AccentColor);
            DataTemplates.Add(new ViewLocator(views));
            var mainWindow = views.CreateView<MainViewModel>(provider) as Window;
            desktop.MainWindow = mainWindow;
            provider.GetRequiredService<ScheduledTaskService>().Start();
            provider.GetRequiredService<PowerKeepAwakeService>().Start();
            var trayIcon = ConfigureTrayIcon(mainWindow, provider, desktop);
            desktop.Exit += (_, _) =>
            {
                trayIcon?.Dispose();
                provider.Dispose();
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            var services = new ServiceCollection();
            services.AddSingleton(singleView);
            var views = ConfigureViews(services);
            var provider = ConfigureServices(services);
            var settings = provider.GetRequiredService<GlobalSettings>();
            settings.UiThreadInvoker = action =>
            {
                if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Avalonia.Threading.Dispatcher.UIThread.Post(action);
            };
            ApplyTheme(settings.ThemeMode);
            ApplyAccent(settings.AccentColor);
            DataTemplates.Add(new ViewLocator(views));
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static MainViews ConfigureViews(ServiceCollection services)
    {
        return new MainViews().AddView<MainView, MainViewModel>(services)
            .AddView<AiSettingsView, AiSettingsViewModel>(services)
            .AddView<CourseEditView, CourseEditViewModel>(services)
            .AddView<AccountEditView, AccountEditViewModel>(services)
            .AddView<StartView, StartViewModel>(services)
            .AddView<BackgroundTasksView, BackgroundTasksViewModel>(services)
            .AddView<ScheduledTasksView, ScheduledTasksViewModel>(services)
            .AddView<ScheduledTaskEditorView, ScheduledTaskEditorViewModel>(services)
            .AddView<Pix2TextView, Pix2TextViewModel>(services)
            .AddView<LiveCaptionsView, LiveCaptionsViewModel>(services)
            .AddView<AboutView, AboutViewModel>(services)
            .AddView<SettingsView, SettingsViewModel>(services)
            .AddView<AdvancedSettingsView, AdvancedSettingsViewModel>(services)
            .AddView<LogView, LogViewModel>(services);
    }

    private static ServiceProvider ConfigureServices(ServiceCollection services, IClassicDesktopStyleApplicationLifetime? desktop = null)
    {
        services.AddSingleton<PageNavigationService>();
        services.AddSingleton<ToastService>();
        services.AddSingleton<GlobalSettings>(sp =>
        {
            var gs = new GlobalSettings();
            gs.LoadFromJson();
            return gs;
        });
        services.AddSingleton<Pix2TextService>();
        services.AddSingleton(sp => new Pix2TextVersionCatalogService(sp.GetRequiredService<GlobalSettings>()));
        services.AddSingleton<AiUsageService>(sp => new AiUsageService(sp.GetRequiredService<GlobalSettings>().StorageDirectory));
        services.AddSingleton<AiControlService>();
        services.AddSingleton<ApiConnectionService>();
        services.AddSingleton<UpdateCheckService>();
        services.AddSingleton<ILogService, LogService>();
        services.AddSingleton<ILiveCaptionsService>(sp => new LiveCaptionsService(
            sp.GetRequiredService<ILogService>(),
            sp.GetRequiredService<GlobalSettings>()));
        services.AddSingleton(ActiveBrowserRegistry.Default);
        services.AddSingleton<ICoreService, CoreService>();
        services.AddSingleton<CourseTaskScheduler>(sp => new CourseTaskScheduler(
            sp.GetRequiredService<GlobalSettings>(),
            sp.GetRequiredService<ILogService>(),
            sp.GetRequiredService<Pix2TextService>(),
            sp.GetRequiredService<ActiveBrowserRegistry>(),
            sp.GetRequiredService<ILiveCaptionsService>(),
            sp.GetRequiredService<AiUsageService>()));
        services.AddSingleton<ScheduledTaskService>(sp => new ScheduledTaskService(
            sp.GetRequiredService<GlobalSettings>(),
            sp.GetRequiredService<ILogService>(),
            (snapshot, taskLog, label, token) => new CoreService(
                taskLog,
                snapshot,
                sp.GetRequiredService<Pix2TextService>(),
                new AiControlService(snapshot, taskLog, token, sp.GetRequiredService<AiUsageService>()),
                sp.GetRequiredService<ActiveBrowserRegistry>(),
                label,
                sp.GetRequiredService<ILiveCaptionsService>()),
            isExternalBusy: () => sp.GetRequiredService<CourseTaskScheduler>().IsRunning,
            requestAppShutdown: desktop is null
                ? null
                : () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (desktop.MainWindow is MainView mv)
                        mv.RequestForceExit();
                    else
                        desktop.Shutdown();
                })));
        services.AddSingleton<PowerKeepAwakeService>();
        return services.BuildServiceProvider();
    }

    private TrayIcon? ConfigureTrayIcon(
        Window? mainWindow,
        IServiceProvider provider,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            var iconUri = new Uri("avares://Siua/Assets/siua.ico");
            using var iconStream = AssetLoader.Open(iconUri);
            var trayMenu = new NativeMenu();

            var showItem = new NativeMenuItem("打开主界面");
            showItem.Click += (_, _) => RestoreMainWindow(mainWindow);
            trayMenu.Items.Add(showItem);

            trayMenu.Items.Add(CreateBackgroundTasksMenu(mainWindow, provider));

            var scheduleItem = new NativeMenuItem("定时任务");
            scheduleItem.Click += (_, _) =>
            {
                RestoreMainWindow(mainWindow);
                provider.GetRequiredService<PageNavigationService>().RequestNavigation<ScheduledTasksViewModel>();
            };
            trayMenu.Items.Add(scheduleItem);

            trayMenu.Items.Add(new NativeMenuItemSeparator());

            var exitItem = new NativeMenuItem("退出 Siua");
            exitItem.Click += (_, _) =>
            {
                if (mainWindow is MainView mv)
                    mv.RequestForceExit();
                desktop.Shutdown();
            };
            trayMenu.Items.Add(exitItem);

            var trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = "Siua",
                Menu = trayMenu,
                IsVisible = true
            };
            trayIcon.Clicked += (_, _) => RestoreMainWindow(mainWindow);
            TrayIcon.SetIcons(this, [trayIcon]);
            return trayIcon;
        }
        catch
        {
            return null;
        }
    }

    private static NativeMenuItem CreateBackgroundTasksMenu(
        Window? mainWindow,
        IServiceProvider provider)
    {
        var menu = new NativeMenu();
        var item = new NativeMenuItem("后台任务") { Menu = menu };

        void Refresh()
        {
            menu.Items.Clear();
            var tasks = provider.GetRequiredService<CourseTaskScheduler>().Tasks;
            var running = tasks.Count(task => !task.IsFinished && task.Status != "排队中");
            var queued = tasks.Count(task => task.Status == "排队中");
            menu.Items.Add(new NativeMenuItem($"运行中 {running} · 排队中 {queued}") { IsEnabled = false });
            menu.Items.Add(new NativeMenuItemSeparator());

            if (tasks.Count == 0)
            {
                menu.Items.Add(new NativeMenuItem("当前没有后台任务") { IsEnabled = false });
            }
            else
            {
                foreach (var task in tasks.Take(12))
                    menu.Items.Add(new NativeMenuItem($"{task.Label} · {task.Status}") { IsEnabled = false });
                if (tasks.Count > 12)
                    menu.Items.Add(new NativeMenuItem($"另有 {tasks.Count - 12} 项…") { IsEnabled = false });
            }

            menu.Items.Add(new NativeMenuItemSeparator());
            var open = new NativeMenuItem("打开后台任务");
            open.Click += (_, _) =>
            {
                RestoreMainWindow(mainWindow);
                provider.GetRequiredService<PageNavigationService>().RequestNavigation<BackgroundTasksViewModel>();
            };
            menu.Items.Add(open);
        }

        Refresh();
        item.Click += (_, _) => Refresh();
        return item;
    }

    private static void RestoreMainWindow(Window? window)
    {
        if (window is MainView mv)
            mv.RestoreFromTray();
        else
            window?.Activate();
    }
}
