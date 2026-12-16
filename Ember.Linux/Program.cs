using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Ember;

public static class LinuxApp
{
    public static Settings Cfg = new();
    public static LinuxSensors Sensors = null!;
    public static Engine Engine = null!;
    public static AppWatch Apps = null!;
    public static List<Theme> AllThemes = new();
    static LinuxIpc? ipc;
    static LogindPowerMonitor? power;
    static FileSystemWatcher? watcher;
    static int shuttingDown;

    [STAThread]
    public static int Main(string[] args)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        Directory.CreateDirectory(AppPaths.StateDir);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("unhandled", (Exception)e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("task", e.Exception); e.SetObserved(); };

        if (args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        int ai = Array.IndexOf(args, "--render");
        if (ai >= 0)
        {
            if (args.Contains("pl")) L.Lang = "pl";
            return SelfTest.Render(args.ElementAtOrDefault(ai + 1) ?? ".");
        }
        if (args.Contains("--selftest")) return SelfTest.Run();
        ai = Array.IndexOf(args, "--make-icon");
        if (ai >= 0) { Icons.WriteIco(args.ElementAtOrDefault(ai + 1) ?? "app.ico"); return 0; }
        if (args.Contains("--demo")) SensorCatalog.Demo = true;

        // CLI commands forwarded to a running instance via Unix socket
        static int SendOrFail(string cmd)
        {
            if (LinuxIpc.SendCommand(cmd)) return 0;
            Console.Error.WriteLine("SSCA is not running.");
            return 1;
        }
        if (args.Contains("--quit")) return SendOrFail("quit");
        if (args.Contains("--next-screen")) return SendOrFail("next-screen");
        if (args.Contains("--blank")) return SendOrFail("blank");
        ai = Array.IndexOf(args, "--theme");
        if (ai >= 0 && args.ElementAtOrDefault(ai + 1) is { } th) return SendOrFail("theme:" + th);
        ai = Array.IndexOf(args, "--brightness");
        if (ai >= 0 && args.ElementAtOrDefault(ai + 1) is { } br) return SendOrFail("brightness:" + br);

        bool hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
                       || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        bool daemon = args.Contains("--daemon") || !hasDisplay;

        if (!daemon)
        {
            // A headless daemon has no window to show, and only one process can hold the panel's port.
            if (LinuxIpc.Query("mode") == "daemon")
            {
                ReportDaemonRunning();
                return 1;
            }
            if (LinuxIpc.SendCommand("show")) return 0;
        }
        if (daemon && LinuxIpc.SendCommand("ping"))
        {
            Console.WriteLine("SSCA daemon is already running" + (hasDisplay ? "." : " (no DISPLAY/WAYLAND_DISPLAY detected)."));
            Console.WriteLine("Control commands: ssca --theme <id> | --brightness <0..100> | --next-screen | --blank | --quit");
            return 0;
        }

        StartBackend();

        if (daemon)
        {
            if (!args.Contains("--daemon"))
                Console.WriteLine("No DISPLAY/WAYLAND_DISPLAY detected; starting SSCA in headless daemon mode (Ctrl+C to stop).");
            var quit = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
            // On SIGTERM (systemctl stop) the runtime exits as soon as ProcessExit handlers return, so the panel
            // has to be darkened here rather than after quit.Wait(). ShutdownNow runs only once.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { quit.Set(); ShutdownNow(); };
            ipc?.Start(cmd => HandleIpc(cmd, () => quit.Set(), headless: true));
            quit.Wait();
            ShutdownNow();
            return 0;
        }

        App.StartHidden = args.Contains("--autostart");
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
        return builder.StartWithClassicDesktopLifetime(args);
    }

    static void ReportDaemonRunning()
    {
        const string title = "SSCA is already running in the background";
        const string body = "Stop the background service to open the window: systemctl --user stop ssca (or ssca --quit), then start SSCA again.";
        Console.Error.WriteLine(title + ".");
        Console.Error.WriteLine(body);
        // Started from the application menu there is no terminal to read that, so try a desktop notification too.
        try { Process.Start(new ProcessStartInfo("notify-send", ["-a", "SSCA", "-i", "ssca", title, body]) { UseShellExecute = false })?.Dispose(); }
        catch { }
    }

    static void PrintHelp()
    {
        Console.WriteLine($"""
            SSCA {AppPaths.Version} — Turing Smart Screen 3.5" (TURZX) controller

            Usage:
              ssca                       Open GUI (or start headless daemon if no display)
              ssca --daemon              Run headless in the background
              ssca --demo                Use simulated sensor values

            Live control (when running):
              ssca --theme <id>          Switch theme (studio, aurora, clock, cores, ember,
                                         latte, mono, neon, terminal, or custom theme id)
              ssca --brightness <0..100> Set backlight brightness (%)
              ssca --next-screen         Cycle Theme -> Claude Code -> Spotify -> Theme
              ssca --blank               Toggle screen on/off
              ssca --quit                Darken panel and exit cleanly

            Diagnostics & tools:
              ssca --selftest            Run built-in protocol, renderer, and theme tests
              ssca --render <dir> [pl]   Render all themes and bandwidth report to PNGs
              ssca --make-icon [path]    Generate Windows .ico from embedded logo
              ssca -h, --help            Show this help message

            Background service (systemd --user):
              systemctl --user enable --now ssca
              systemctl --user stop ssca
              tail -f ~/.local/state/ember/ember.log
            """);
    }

    public static void StartBackend()
    {
        Log.Info($"start {Environment.ProcessPath} (linux)");
        Cfg = Settings.Load(out bool firstRun);
        L.Lang = Cfg.Language;
        AllThemes = Themes.LoadAll();
        var theme = AllThemes.FirstOrDefault(t => t.Id == Cfg.Theme) ?? AllThemes[0];
        Apps = new AppWatch(Cfg, new MprisMediaWatch(), () => Engine?.Theme);
        Apps.Start();
        Sensors = new LinuxSensors(Cfg, Apps);
        Sensors.Start();
        Engine = new Engine(Cfg, Sensors, theme, new LinuxTuringLcd());
        Engine.Start();
        power = new LogindPowerMonitor(Engine);
        power.Start();
        ipc = new LinuxIpc();
        WatchThemes();
        if (firstRun) Cfg.Save();
    }

    public static void StartGuiIpc()
    {
        ipc?.Start(cmd => HandleIpc(cmd, () => Dispatcher.UIThread.Post(Quit), headless: false));
    }

    static string? HandleIpc(string cmd, Action onQuit, bool headless)
    {
        if (cmd == "ping") return null;
        if (cmd == "mode") return headless ? "daemon" : "gui";
        if (cmd == "show") { if (!headless) Dispatcher.UIThread.Post(() => App.ShowWindow()); }
        else if (cmd == "quit") onQuit();
        else if (cmd == "next-screen") Engine.StepScreen();
        else if (cmd == "blank") Engine.Blank = !Engine.Blank;
        else if (cmd.StartsWith("theme:", StringComparison.Ordinal))
        {
            var id = cmd[6..];
            if (AllThemes.FirstOrDefault(t => t.Id == id) is { } t) SetTheme(t);
        }
        else if (cmd.StartsWith("brightness:", StringComparison.Ordinal) && int.TryParse(cmd[11..], out int b))
        {
            Cfg.Brightness = Math.Clamp(b, 0, 100);
            Cfg.Save();
            Engine.Poke();
        }
        return null;
    }

    static void WatchThemes()
    {
        try
        {
            Directory.CreateDirectory(Themes.UserDir);
            Timer? debounce = null;
            void Changed(object? _, FileSystemEventArgs e)
            {
                debounce?.Dispose();
                debounce = new Timer(_ =>
                {
                    AllThemes = Themes.LoadAll();
                    if (Engine.HoldTheme) return;
                    var cur = AllThemes.FirstOrDefault(t => t.Id == Engine.Theme.Id);
                    if (cur == null || cur.ToJson() == Engine.Theme.ToJson()) return;
                    Engine.Theme = cur;
                    Log.Info($"theme {cur.Id} changed on disk");
                }, null, 400, Timeout.Infinite);
            }
            watcher = new FileSystemWatcher(Themes.UserDir, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) { Log.Error("theme watcher", e); }
    }

    public static void SetTheme(Theme t)
    {
        Engine.Theme = t;
        Cfg.Theme = t.Id;
        Cfg.Save();
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false }); }
        catch (Exception e) { Log.Warn("xdg-open: " + e.Message); }
    }

    public static void OpenFolder(string dir)
    {
        Directory.CreateDirectory(dir);
        OpenUrl(dir);
    }

    public static void Quit()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime dt)
            dt.Shutdown();
    }

    public static void ShutdownNow()
    {
        if (Interlocked.Exchange(ref shuttingDown, 1) == 1) return;
        Log.Info("stop");
        watcher?.Dispose();
        ipc?.Dispose();
        power?.Dispose();
        Engine?.Dispose();
        Sensors?.Dispose();
        Apps?.Dispose();
        Cfg.Save();
    }
}
