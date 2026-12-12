using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Ember;

public static class AppPaths
{
    public const string RepoUrl = "https://github.com/cybvlsky/Ember";

    public static string Version =>
        (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(AppPaths).Assembly).GetName().Version?.ToString(3) ?? "1.0.2";

    public static string DataDir { get; } = OperatingSystem.IsLinux()
        ? Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } cfg
            ? cfg : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "ember")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ember");

    public static string StateDir { get; } = OperatingSystem.IsLinux()
        ? Path.Combine(Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } st
            ? st : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"), "ember")
        : DataDir;

    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }
}

public sealed class Settings
{
    public string Theme { get; set; } = "studio";
    public int Brightness { get; set; } = 50;
    public bool Flip { get; set; } = true;
    public int Fps { get; set; } = 30;
    public string Port { get; set; } = "auto";
    public string Net { get; set; } = "auto";
    public string Gpu { get; set; } = "auto";
    public bool Motherboard { get; set; }
    public bool SleepWithMonitors { get; set; } = true;
    public int Interval { get; set; } = 1000;
    /// null = never chosen: autostart gets switched on the first time we run elevated.
    public bool? Autostart { get; set; }
    public string Language { get; set; } = "en";
    /// The start-up card on the panel.
    public bool Intro { get; set; } = true;
    /// Panel colour correction (ColorFix): warm/cool shift -50..50, gamma, channel gains in %.
    public int ColorTemp { get; set; }
    public double Gamma { get; set; } = 1;
    public int GainR { get; set; } = 100;
    public int GainG { get; set; } = 100;
    public int GainB { get; set; } = 100;
    /// App screens (Apps.cs) that take turns with the theme while the app is in use.
    public bool ClaudeApp { get; set; }
    public bool SpotifyApp { get; set; }
    public string ClaudePlan { get; set; } = "pro";
    public int ThemeSecs { get; set; } = 15;
    public int AppSecs { get; set; } = 10;
    public bool AutoRotate { get; set; } = true;
    /// Global shortcut for the next screen, e.g. "Ctrl+Alt+N". Empty: none.
    public string NextScreenKey { get; set; } = "";

    public static bool SuppressSave { get; set; }

    static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    public static Settings Load(out bool firstRun)
    {
        firstRun = !File.Exists(FilePath);
        if (firstRun) return new Settings();
        try
        {
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Ember.Theme.Json) ?? new Settings();
            if (!L.Languages.Contains(s.Language)) s.Language = "en";
            // Built-in themes that were renamed in 1.0.
            s.Theme = s.Theme switch { "rdzenie" => "cores", "zegar" => "clock", _ => s.Theme };
            return s;
        }
        catch (Exception e)
        {
            Log.Error("settings", e);
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
            return new Settings();
        }
    }

    public void Save()
    {
        if (SuppressSave) return;
        try { AppPaths.WriteAtomic(FilePath, JsonSerializer.Serialize(this, Ember.Theme.Json)); }
        catch (Exception e) { Log.Error("settings save", e); }
    }
}

public static class Log
{
    static readonly object gate = new();
    static readonly HashSet<string> seen = new();

    public static string FilePath => Path.Combine(AppPaths.StateDir, "ember.log");
    public static void Info(string m) => Write("INFO", m);
    public static void Warn(string m) => Write("WARN", m);
    public static void Error(string what, Exception e) => Write("ERR ", $"{what}: {e}");

    /// Logs a given failure only the first time, so a broken widget cannot flood the log at 30 fps.
    public static void Once(string key, Exception e)
    {
        lock (seen) if (!seen.Add(key)) return;
        Error(key, e);
    }

    static void Write(string level, string m)
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.StateDir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 1_000_000) File.Move(FilePath, FilePath + ".1", true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {m}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
