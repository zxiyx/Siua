using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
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
            desktop.MainWindow = views.CreateView<MainViewModel>(provider) as Window;
            desktop.Exit += (_, _) => provider.Dispose();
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
            .AddView<Pix2TextView, Pix2TextViewModel>(services)
            .AddView<LiveCaptionsView, LiveCaptionsViewModel>(services)
            .AddView<AboutView, AboutViewModel>(services)
            .AddView<SettingsView, SettingsViewModel>(services)
            .AddView<AdvancedSettingsView, AdvancedSettingsViewModel>(services)
            .AddView<LogView, LogViewModel>(services);
    }

    private static ServiceProvider ConfigureServices(ServiceCollection services)
    {
        services.AddSingleton<PageNavigationService>();
        services.AddSingleton<GlobalSettings>(sp =>
        {
            var gs = new GlobalSettings();
            gs.LoadFromJson();
            return gs;
        });
        services.AddSingleton<Pix2TextService>();
        services.AddSingleton(sp => new Pix2TextVersionCatalogService(sp.GetRequiredService<GlobalSettings>()));
        services.AddSingleton<AiControlService>();
        services.AddSingleton<ApiConnectionService>();
        services.AddSingleton<UpdateCheckService>();
        services.AddSingleton<ILogService, LogService>();
        services.AddSingleton<ILiveCaptionsService, LiveCaptionsService>();
        services.AddSingleton(ActiveBrowserRegistry.Default);
        services.AddSingleton<ICoreService, CoreService>();
        services.AddSingleton<CourseTaskScheduler>(sp => new CourseTaskScheduler(
            sp.GetRequiredService<GlobalSettings>(),
            sp.GetRequiredService<ILogService>(),
            sp.GetRequiredService<Pix2TextService>(),
            sp.GetRequiredService<ActiveBrowserRegistry>(),
            sp.GetRequiredService<ILiveCaptionsService>()));
        return services.BuildServiceProvider();
    }
}
