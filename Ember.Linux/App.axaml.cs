using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;

namespace Ember;

public sealed class App : Application
{
    public static bool StartHidden;
    static MainWindow? window;
    static TrayIcon? tray;
    static IClassicDesktopStyleApplicationLifetime? desktop;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime dt)
        {
            desktop = dt;
            dt.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            dt.Exit += (_, _) => LinuxApp.ShutdownNow();
            LinuxApp.StartGuiIpc();
            CreateTray();
            if (!StartHidden) ShowWindow();
        }
        base.OnFrameworkInitializationCompleted();
    }

    public static void ShowWindow(string? page = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (window == null)
            {
                window = new MainWindow();
                window.Closed += (_, _) => window = null;
                window.Show();
            }
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            if (page != null) window.GoTo(page);
            window.Activate();
        });
    }

    public static void ApplyLanguage()
    {
        L.Lang = LinuxApp.Cfg.Language;
        LinuxApp.Engine.Theme = LinuxApp.Engine.Theme.Clone();
        if (window is { } w)
        {
            w.Closed += (_, _) => Dispatcher.UIThread.Post(() => ShowWindow("settings"));
            w.Close();
        }
    }

    static void CreateTray()
    {
        try
        {
            using var logo = Icons.Logo(32);
            using var data = logo.Encode(SKEncodedImageFormat.Png, 100);
            using var ms = new MemoryStream(data.ToArray());
            var icon = new WindowIcon(ms);

            var menu = new NativeMenu();
            RebuildTrayMenu(menu);
            menu.NeedsUpdate += (_, _) => RebuildTrayMenu(menu);

            tray = new TrayIcon
            {
                Icon = icon,
                ToolTipText = "Ember",
                Menu = menu,
                IsVisible = true,
            };
            tray.Clicked += (_, _) => ShowWindow();
        }
        catch (Exception e) { Log.Warn("tray init: " + e.Message); }
    }

    static void RebuildTrayMenu(NativeMenu menu)
    {
        menu.Items.Clear();
        var open = new NativeMenuItem(L.T("Open Ember"));
        open.Click += (_, _) => ShowWindow();
        menu.Items.Add(open);
        menu.Items.Add(new NativeMenuItemSeparator());

        var themes = new NativeMenuItem(L.T("Theme")) { Menu = new NativeMenu() };
        foreach (var th in LinuxApp.AllThemes)
        {
            var t = th;
            var item = new NativeMenuItem(L.T(t.Name))
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = LinuxApp.Engine.Theme.Id == t.Id,
            };
            item.Click += (_, _) => LinuxApp.SetTheme(t);
            themes.Menu.Items.Add(item);
        }
        menu.Items.Add(themes);

        var bright = new NativeMenuItem(L.T("Brightness")) { Menu = new NativeMenu() };
        foreach (var v in new[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 })
        {
            int pct = v;
            var item = new NativeMenuItem($"{pct}%")
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = LinuxApp.Cfg.Brightness == pct,
            };
            item.Click += (_, _) => { LinuxApp.Cfg.Brightness = pct; LinuxApp.Cfg.Save(); LinuxApp.Engine.Poke(); };
            bright.Menu.Items.Add(item);
        }
        menu.Items.Add(bright);

        var blank = new NativeMenuItem(L.T("Turn the screen off"))
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = LinuxApp.Engine.Blank,
        };
        blank.Click += (_, _) => LinuxApp.Engine.Blank = !LinuxApp.Engine.Blank;
        menu.Items.Add(blank);

        if (LinuxApp.Cfg.ClaudeApp || LinuxApp.Cfg.SpotifyApp)
        {
            var next = new NativeMenuItem(L.T("Next screen"));
            next.Click += (_, _) => LinuxApp.Engine.StepScreen();
            menu.Items.Add(next);
        }

        menu.Items.Add(new NativeMenuItemSeparator());
        var quit = new NativeMenuItem(L.T("Quit"));
        quit.Click += (_, _) => desktop?.Shutdown();
        menu.Items.Add(quit);
    }
}
