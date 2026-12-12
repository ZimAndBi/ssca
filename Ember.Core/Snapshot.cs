using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Ember;

public static class Clock
{
    static readonly Stopwatch sw = Stopwatch.StartNew();
    public static double Now => sw.Elapsed.TotalSeconds;
}

/// One immutable sample of every sensor. The sensor thread builds a new one each tick and swaps the reference.
public sealed class Snapshot
{
    public const int HistoryLength = 300;
    public readonly Dictionary<string, double> V = new();
    public readonly Dictionary<string, string> S = new();
    public readonly Dictionary<string, float[]> H = new();
    public long Seq;
    public double T;
    public double Interval = 1;

    public double Get(string k) => V.TryGetValue(k, out var v) ? v : double.NaN;
    public string? Str(string k) => S.TryGetValue(k, out var s) ? s : null;

    public static readonly Snapshot Empty = new();

    /// Plausible fake data for gallery thumbnails and the editor when no sensors are available.
    public static Snapshot Demo(double t = 0)
    {
        var s = new Snapshot { Seq = 1000 + (long)t, T = Math.Floor(t), Interval = 1 };
        DemoValues(t, s.V);
        s.S["cpu.name"] = "Ryzen 5 9600X"; s.S["gpu.name"] = "RTX 5060 Ti"; s.S["net.name"] = "Ethernet"; s.S["net.ip"] = "192.168.1.42";
        s.S["disk.name"] = "Lexar NM790"; s.S["sys.uptime"] = "3 h 24 min";
        AppWatch.Demo(s);
        // History is the same made-up signal one second at a time, so a graph shows what the values did.
        var past = new Dictionary<string, double>();
        var hist = SensorCatalog.HistoryKeys.Where(s.V.ContainsKey).ToDictionary(k => k, _ => new float[HistoryLength]);
        for (int i = 0; i < HistoryLength; i++)
        {
            DemoValues(Math.Floor(t) - (HistoryLength - 1 - i), past);
            foreach (var (k, h) in hist) h[i] = (float)past[k];
        }
        foreach (var (k, h) in hist) s.H[k] = h;
        return s;
    }

    static void DemoValues(double t, Dictionary<string, double> v)
    {
        double W(double phase, double speed) => 0.5 + 0.5 * Math.Sin(t * speed + phase);
        double Busy(double phase) => Math.Clamp(0.45 + 0.3 * Math.Sin(t * 0.21 + phase) + 0.2 * Math.Sin(t * 0.83 + phase * 2) * Math.Sin(t * 0.37), 0, 1);
        void Set(string k, double x) => v[k] = x;
        Set("cpu.load", 28 + 18 * W(0, 0.7)); Set("cpu.loadmax", 64 + 20 * W(1, 0.9)); Set("cpu.temp", 54 + 8 * W(2, 0.3));
        Set("cpu.clock", 5260 + 120 * W(3, 1.1)); Set("cpu.power", 58 + 20 * W(4, 0.6)); Set("cpu.threads", 12);
        for (int i = 1; i <= 12; i++) Set($"cpu.t{i}", Math.Clamp(15 + 70 * W(i * 1.7, 0.8 + i * 0.05) * (i % 3 == 0 ? 0.4 : 1), 0, 100));
        Set("gpu.load", 72 + 14 * W(5, 0.5)); Set("gpu.temp", 61 + 5 * W(6, 0.25)); Set("gpu.hotspot", 72); Set("gpu.memtemp", 66);
        Set("gpu.clock", 2805); Set("gpu.memclock", 15851); Set("gpu.power", 138 + 22 * W(7, 0.5)); Set("gpu.fan", 1460); Set("gpu.fanpct", 42);
        Set("gpu.vram.used", 6.3); Set("gpu.vram.total", 15.9); Set("gpu.vram", 39.6);
        Set("ram.used", 14.6); Set("ram.total", 31.1); Set("ram.free", 16.5); Set("ram.load", 47);
        Set("net.down", 12.6e6 * Busy(8)); Set("net.up", 0.84e6 * Busy(9));
        Set("disk.used", 61); Set("disk.free", 362); Set("disk.total", 931); Set("disk.temp", 41);
    }
}

public sealed record SensorInfo(string Key, string Label, string Unit, string Group);

public static class SensorCatalog
{
    public static bool Demo { get; set; }

    public static readonly SensorInfo[] All =
    [
        new("cpu.load", "Load", "%", "CPU"), new("cpu.temp", "Temperature", "°C", "CPU"), new("cpu.clock", "Clock speed", "MHz", "CPU"),
        new("cpu.power", "Power draw", "W", "CPU"), new("cpu.loadmax", "Busiest thread", "%", "CPU"), new("cpu.t1", "Thread 1 (cpu.t1 to cpu.tN)", "%", "CPU"),
        new("cpu.name", "Name", "", "CPU"),
        new("gpu.load", "Load", "%", "GPU"), new("gpu.temp", "Temperature", "°C", "GPU"), new("gpu.hotspot", "Hot spot", "°C", "GPU"),
        new("gpu.memtemp", "Memory temperature", "°C", "GPU"), new("gpu.clock", "Clock speed", "MHz", "GPU"), new("gpu.memclock", "Memory clock", "MHz", "GPU"),
        new("gpu.power", "Power draw", "W", "GPU"), new("gpu.fan", "Fan", "RPM", "GPU"), new("gpu.fanpct", "Fan", "%", "GPU"),
        new("gpu.vram", "VRAM used", "%", "GPU"), new("gpu.vram.used", "VRAM used", "GB", "GPU"), new("gpu.vram.total", "VRAM total", "GB", "GPU"),
        new("gpu.name", "Name", "", "GPU"),
        new("ram.load", "Used", "%", "RAM"), new("ram.used", "Used", "GB", "RAM"), new("ram.free", "Free", "GB", "RAM"), new("ram.total", "Total", "GB", "RAM"),
        new("net.down", "Download", "B/s", "Network"), new("net.up", "Upload", "B/s", "Network"), new("net.name", "Adapter", "", "Network"), new("net.ip", "IP address", "", "Network"),
        new("disk.used", "System drive used", "%", "Disk"), new("disk.free", "System drive free", "GB", "Disk"), new("disk.total", "System drive total", "GB", "Disk"),
        new("disk.temp", "Drive temperature", "°C", "Disk"), new("disk.name", "Drive name", "", "Disk"),
        new("time", "Time  {time:HH:mm}", "", "Time"), new("date", "Date  {date:dddd, d MMMM}", "", "Time"),
        new("time.sec", "Seconds (smooth)", "s", "Time"), new("time.min", "Minutes (smooth)", "min", "Time"), new("time.hour", "Hours (smooth, 12 h)", "h", "Time"),
        new("sys.uptime", "Uptime", "", "System"),
        new("claude.block.cost", "Session cost", "$", "Claude Code"), new("claude.block.tokens", "Session tokens", "tok", "Claude Code"),
        new("claude.block.left", "Session time left", "s", "Claude Code"), new("claude.block.elapsed", "Session time used", "%", "Claude Code"),
        new("claude.block.pct", "Session limit used (estimate)", "%", "Claude Code"), new("claude.resetText", "Session reset", "", "Claude Code"),
        new("claude.today.cost", "Cost today", "$", "Claude Code"), new("claude.today.tokens", "Tokens today", "tok", "Claude Code"),
        new("claude.month.cost", "Cost this month", "$", "Claude Code"), new("claude.value", "Month against the plan price", "×", "Claude Code"),
        new("claude.valueText", "Month against the plan price, as text", "", "Claude Code"), new("claude.sessions", "Open sessions", "", "Claude Code"),
        new("claude.model", "Model", "", "Claude Code"), new("claude.status", "Status", "", "Claude Code"), new("claude.limit", "Limit note", "", "Claude Code"),
        new("spotify.title", "Title", "", "Spotify"), new("spotify.artist", "Artist", "", "Spotify"), new("spotify.album", "Album", "", "Spotify"),
        new("spotify.state", "Playing or paused", "", "Spotify"), new("spotify.pos", "Track position", "s", "Spotify"), new("spotify.dur", "Length", "s", "Spotify"),
        new("spotify.progress", "Progress", "%", "Spotify"),
    ];

    public static readonly string[] HistoryKeys =
    [
        "cpu.load", "cpu.temp", "cpu.clock", "cpu.power", "cpu.loadmax", "gpu.load", "gpu.temp", "gpu.clock", "gpu.power", "gpu.vram", "gpu.fan",
        "ram.load", "ram.used", "net.down", "net.up", "disk.temp",
    ];

    public static string ShortName(string name) => name
        .Replace("NVIDIA GeForce ", "").Replace("NVIDIA ", "").Replace("AMD Radeon ", "Radeon ").Replace("AMD Ryzen", "Ryzen")
        .Replace("Intel(R) Core(TM) ", "Core ").Replace(" Processor", "").Replace("(TM)", "").Replace("(R)", "")
        .Replace(" 6-Core", "").Replace(" 8-Core", "").Replace(" 12-Core", "").Replace(" 16-Core", "").Trim();

    public static string FormatUptime(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min";

    public static IEnumerable<(string Id, string Name)> GpuChoices(Snapshot s) =>
        s.S.Where(kv => kv.Key.StartsWith("gpuid:")).Select(kv => (kv.Key[6..], kv.Value));
}
