using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using SkiaSharp;

namespace Ember;

public delegate void BlitFn(int x, int y, int w, int h, ReadOnlySpan<byte> rgb565le);

/// Keeps a copy of what the panel shows and sends only what changed, in small prioritised rectangles.
/// The panel moves ~157 KB/s, so each call sends at most `budget` bytes: small animated regions stay fluid
/// while big changes (theme switch, scrolling graph) trickle in over a few frames instead of freezing everything.
public sealed class FrameDiff
{
    public const int W = TuringProtocol.Width, H = TuringProtocol.Height, TW = 16, TH = 8, TX = W / TW, TY = H / TH;
    public const double Bandwidth = 157_000;

    public readonly ushort[] Shown = new ushort[W * H];
    readonly bool[] unknown = new bool[TX * TY];
    readonly bool[] dirty = new bool[TX * TY];
    readonly double[] since = new double[TX * TY];
    readonly byte[] buf = new byte[W * H * 2];
    readonly List<Rect> rects = new();

    record struct Rect(int X0, int Y0, int X1, int Y1, double Age, bool Unknown)
    {
        public int Bytes => (X1 - X0) * (Y1 - Y0) * 2;
    }

    public FrameDiff() => Invalidate();

    public void Invalidate()
    {
        Array.Fill(unknown, true);
        Array.Clear(since);
    }

    public int Send(ushort[] next, double t, double budget, BlitFn blit, out bool pending)
    {
        pending = false;
        int n = MarkDirty(next, t);
        if (n == 0) return 0;
        BuildRects(next);
        rects.Sort((a, b) => ((t - b.Age) * Bandwidth - b.Bytes).CompareTo((t - a.Age) * Bandwidth - a.Bytes));
        int sent = 0;
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            int rowBytes = (r.X1 - r.X0) * 2;
            int rows = r.Y1 - r.Y0;
            if (sent + r.Bytes > budget)
            {
                int fit = (int)((budget - sent) / rowBytes);
                if (r.Unknown) fit = fit / TH * TH;
                if (sent == 0) fit = Math.Max(fit, r.Unknown ? TH : 1);
                if (fit <= 0 || fit < rows / 4 && sent > 0) { pending = true; break; }
                rows = Math.Min(rows, fit);
                pending = true;
            }
            sent += Blit(next, r.X0, r.Y0, r.X1 - r.X0, rows, blit);
            if (pending) break;
        }
        return sent;
    }

    int MarkDirty(ushort[] next, double t)
    {
        int n = 0;
        for (int ty = 0; ty < TY; ty++)
        {
            int row0 = ty * TX;
            for (int tx = 0; tx < TX; tx++) dirty[row0 + tx] = unknown[row0 + tx];
            for (int y = ty * TH; y < ty * TH + TH; y++)
            {
                var a = next.AsSpan(y * W, W);
                var b = Shown.AsSpan(y * W, W);
                if (a.SequenceEqual(b)) continue;
                for (int tx = 0; tx < TX; tx++)
                    if (!dirty[row0 + tx] && !a.Slice(tx * TW, TW).SequenceEqual(b.Slice(tx * TW, TW))) dirty[row0 + tx] = true;
            }
            for (int tx = 0; tx < TX; tx++)
            {
                int i = row0 + tx;
                if (dirty[i]) { n++; if (since[i] == 0) since[i] = t; }
                else since[i] = 0;
            }
        }
        return n;
    }

    void BuildRects(ushort[] next)
    {
        rects.Clear();
        var open = new Dictionary<(int, int), int>();
        var cont = new Dictionary<(int, int), int>();
        for (int ty = 0; ty < TY; ty++)
        {
            cont.Clear();
            int tx = 0;
            while (tx < TX)
            {
                if (!dirty[ty * TX + tx]) { tx++; continue; }
                int s0 = tx;
                double age = double.MaxValue;
                bool unk = false;
                while (tx < TX && dirty[ty * TX + tx]) { age = Math.Min(age, since[ty * TX + tx]); unk |= unknown[ty * TX + tx]; tx++; }
                var key = (s0, tx);
                if (open.TryGetValue(key, out int ri))
                {
                    var r = rects[ri];
                    rects[ri] = r with { Y1 = (ty + 1) * TH, Age = Math.Min(r.Age, age), Unknown = r.Unknown | unk };
                }
                else
                {
                    rects.Add(new Rect(s0 * TW, ty * TH, tx * TW, (ty + 1) * TH, age, unk));
                    ri = rects.Count - 1;
                }
                cont[key] = ri;
            }
            (open, cont) = (cont, open);
        }
        for (int i = rects.Count - 1; i >= 0; i--)
        {
            var r = rects[i];
            if (r.Unknown) continue;
            int minX = r.X1, maxX = r.X0 - 1, minY = -1, maxY = -1, len = r.X1 - r.X0;
            for (int y = r.Y0; y < r.Y1; y++)
            {
                var a = next.AsSpan(y * W + r.X0, len);
                var b = Shown.AsSpan(y * W + r.X0, len);
                int f = a.CommonPrefixLength(b);
                if (f == len) continue;
                int l = len - 1;
                while (l > f && a[l] == b[l]) l--;
                if (minY < 0) minY = y;
                maxY = y;
                minX = Math.Min(minX, r.X0 + f);
                maxX = Math.Max(maxX, r.X0 + l);
            }
            if (minY < 0) rects.RemoveAt(i);
            else rects[i] = r with { X0 = minX, Y0 = minY, X1 = maxX + 1, Y1 = maxY + 1 };
        }
    }

    int Blit(ushort[] next, int x, int y, int w, int h, BlitFn blit)
    {
        int bytes = w * h * 2, o = 0;
        for (int yy = y; yy < y + h; yy++, o += w * 2)
            MemoryMarshal.AsBytes(next.AsSpan(yy * W + x, w)).CopyTo(buf.AsSpan(o));
        blit(x, y, w, h, buf.AsSpan(0, bytes));
        for (int yy = y; yy < y + h; yy++) next.AsSpan(yy * W + x, w).CopyTo(Shown.AsSpan(yy * W + x, w));
        if (h >= TH && w >= TW)
            for (int ty = (y + TH - 1) / TH; ty < (y + h) / TH; ty++)
                for (int tx = (x + TW - 1) / TW; tx < (x + w) / TW; tx++)
                    unknown[ty * TX + tx] = false;
        return bytes;
    }

    public static double LinkUse(Theme t, double seconds = 8)
    {
        using var r = new Renderer(t);
        using var frame = new SKBitmap(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var c = new SKCanvas(frame);
        var diff = new FrameDiff();
        var next = new ushort[W * H];
        long bytes = 0;
        BlitFn count = (_, _, w, h, _) => bytes += w * h * 2 + 6;
        Snapshot? snap = null;
        int warm = 30, n = (int)(seconds * 30);
        for (int i = 0; i < warm + n; i++)
        {
            double now = 100 + i / 30.0;
            if (i % 30 == 0) snap = Snapshot.Demo(Math.Floor(now));
            r.Render(c, snap!, 1 / 30.0, now);
            To565(frame, next);
            diff.Send(next, now, double.MaxValue, count, out _);
            if (i == warm - 1) bytes = 0;
        }
        return bytes / seconds;
    }

    static readonly int[] Bayer = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];

    public static unsafe void To565(SKBitmap src, ushort[] dst, byte[]? cache = null, byte[]? lut = null)
    {
        byte* p = (byte*)src.GetPixels();
        int stride = src.RowBytes;
        fixed (ushort* d = dst)
        fixed (byte* L = lut)
            for (int y = 0; y < H; y++)
            {
                byte* row = p + y * stride;
                if (cache != null)
                {
                    var now = new ReadOnlySpan<byte>(row, W * 4);
                    var old = cache.AsSpan(y * W * 4, W * 4);
                    if (now.SequenceEqual(old)) continue;
                    now.CopyTo(old);
                }
                ushort* o = d + y * W;
                int by = (y & 3) * 4;
                for (int x = 0; x < W; x++)
                {
                    int t = Bayer[by + (x & 3)];
                    int b0 = row[0], g0 = row[1], r0 = row[2];
                    if (L != null) { r0 = L[r0]; g0 = L[256 + g0]; b0 = L[512 + b0]; }
                    int b = Math.Min(255, b0 + (t >> 1));
                    int g = Math.Min(255, g0 + (t >> 2));
                    int r = Math.Min(255, r0 + (t >> 1));
                    o[x] = (ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3));
                    row += 4;
                }
            }
    }
}

/// The background loop: render -> convert -> diff -> send, plus connection and power handling.
public sealed class Engine : IDisposable
{
    readonly Settings cfg;
    readonly ISensorProvider sensors;
    readonly ILcdTransport lcd;
    readonly IPacer pacer;
    readonly FrameDiff diff = new();
    readonly ushort[] next = new ushort[FrameDiff.W * FrameDiff.H];
    readonly byte[] converted = new byte[FrameDiff.W * FrameDiff.H * 4];
    readonly SKBitmap frame = new(FrameDiff.W, FrameDiff.H, SKColorType.Bgra8888, SKAlphaType.Premul);
    readonly AutoResetEvent wake = new(false);
    readonly ManualResetEventSlim darkened = new(true);
    readonly object previewLock = new();
    readonly byte[] preview = new byte[FrameDiff.W * FrameDiff.H * 4];
    Thread? thread;
    volatile bool stop, invalidate, reconnect, suspended, monitorsOff, userBlank;
    volatile Theme theme;
    Renderer? renderer;
    double resumeAt;
    bool lcdDark, resetNext;
    bool? appliedFlip;
    int previewSeq, statLines;

    int phase;
    double phaseAt;
    bool intro, introDue;
    int level = -1;
    SKBitmap? introFrame;
    byte[]? lut;
    (int, double, int, int, int)? lutFor;
    volatile string screen = "theme";
    string? switchTo;
    double shownAt = Clock.Now;
    readonly List<string> apps = new(2), available = new(2);
    int stepRequested;
    Theme? appScreen, appLook;
    string? appFor;
    int appArt;
    const double FadeIn = 0.7, Hold = 2.8, FadeOut = 0.5, DrawTimeout = 4;

    public volatile bool PreviewWanted;
    public volatile bool ShowTraffic;
    readonly float[] heat = new float[FrameDiff.TX * FrameDiff.TY];
    readonly BlitFn send;
    public volatile bool HoldTheme;
    public volatile string Status = L.T("Looking for the screen…");
    public volatile bool Connected, Searching = true;
    public volatile string Port = "";
    public volatile float Fps, KBps;
    public volatile float RenderMs;

    public Engine(Settings cfg, ISensorProvider sensors, Theme theme, ILcdTransport lcd, IPacer? pacer = null)
    {
        this.cfg = cfg;
        this.sensors = sensors;
        this.theme = theme;
        this.lcd = lcd;
        this.pacer = pacer ?? new DefaultPacer();
        introDue = cfg.Intro && !SensorCatalog.Demo;
        send = (x, y, w, h, px) =>
        {
            lcd.Blit(x, y, w, h, px);
            if (!ShowTraffic) return;
            for (int ty = y / FrameDiff.TH; ty <= (y + h - 1) / FrameDiff.TH; ty++)
                for (int tx = x / FrameDiff.TW; tx <= (x + w - 1) / FrameDiff.TW; tx++)
                    heat[ty * FrameDiff.TX + tx] = 1;
        };
    }

    public Theme Theme { get => theme; set { theme = value; screen = "theme"; shownAt = Clock.Now; wake.Set(); } }
    public bool Blank { get => userBlank; set { userBlank = value; wake.Set(); } }
    public bool MonitorsOff { set { monitorsOff = value; wake.Set(); } }
    public void Poke() => wake.Set();
    public void StepScreen() { Interlocked.Exchange(ref stepRequested, 1); wake.Set(); }
    public void Redraw() { invalidate = true; wake.Set(); }
    public void Reconnect() { reconnect = true; wake.Set(); }

    public void Start()
    {
        thread = new Thread(Loop) { IsBackground = true, Name = "Engine", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public void Suspend()
    {
        darkened.Reset();
        suspended = true;
        wake.Set();
        darkened.Wait(1500);
    }

    public void Resume()
    {
        resumeAt = Clock.Now + 3;
        suspended = false;
        wake.Set();
    }

    public void Dispose()
    {
        stop = true;
        wake.Set();
        thread?.Join(4000);
    }

    public bool CopyPreview(byte[] dst, ref int seen)
    {
        lock (previewLock)
        {
            if (seen == previewSeq) return false;
            Buffer.BlockCopy(preview, 0, dst, 0, preview.Length);
            seen = previewSeq;
            return true;
        }
    }

    void Loop()
    {
        double last = Clock.Now, nextTry = 0, statT = Clock.Now;
        int frames = 0;
        long bytes = 0;
        while (!stop)
        {
            double t0 = Clock.Now, dt = Math.Min(0.25, t0 - last);
            last = t0;
            try
            {
                bool active = !suspended && !userBlank && !(monitorsOff && cfg.SleepWithMonitors);
                var snap = sensors.Current;
                if (phase == 0) Rotate(snap, t0, lcd.IsOpen && active);
                var showing = Showing();
                bool fresh = renderer == null || renderer.Theme != showing;
                if (fresh) { renderer?.Dispose(); renderer = new Renderer(showing); }
                if (reconnect) { reconnect = false; Disconnect(L.T("Reconnecting…")); nextTry = 0; }
                if (invalidate) { invalidate = false; diff.Invalidate(); }

                if (lcd.IsOpen && !active && !lcdDark) { Backlight(0); lcdDark = true; phase = 0; intro = false; }
                if (suspended)
                {
                    if (lcd.IsOpen) Disconnect(L.T("Asleep"));
                    darkened.Set();
                }
                else if (active && !lcd.IsOpen && t0 >= nextTry && t0 >= resumeAt) { nextTry = t0 + 2; Connect(); }
                if (lcd.IsOpen && active)
                {
                    if (lcdDark) { lcdDark = false; Begin(t0); }
                    ApplyControls();
                }

                double r0 = Clock.Now;
                using (var c = new SKCanvas(frame))
                {
                    if (intro) c.DrawBitmap(introFrame ??= Icons.Intro(), 0, 0);
                    else renderer!.Render(c, snap, fresh ? 0 : dt, t0);
                }
                RenderMs = (float)((Clock.Now - r0) * 1000);
                if (ShowTraffic) for (int i = 0; i < heat.Length; i++) heat[i] *= (float)Math.Exp(-dt / 0.35);
                if (PreviewWanted)
                    lock (previewLock)
                    {
                        Marshal.Copy(frame.GetPixels(), preview, 0, preview.Length);
                        if (ShowTraffic) Tint(preview);
                        previewSeq++;
                    }

                int sent = 0;
                bool pending = false;
                int fps = Math.Clamp(cfg.Fps, 5, 60);
                if (lcd.IsOpen && active)
                {
                    var colors = (cfg.ColorTemp, cfg.Gamma, cfg.GainR, cfg.GainG, cfg.GainB);
                    if (colors != lutFor) { lutFor = colors; lut = ColorFix.Lut(cfg); Array.Clear(converted); }
                    FrameDiff.To565(frame, next, converted, lut);
                    sent = diff.Send(next, t0, Math.Max(4096, FrameDiff.Bandwidth / fps), send, out pending);
                    if (sent > 0) { frames++; bytes += sent; }
                    Sequence(Clock.Now, pending);
                }
                if (Clock.Now - statT >= 1)
                {
                    double span = Clock.Now - statT;
                    Fps = (float)(frames / span);
                    KBps = (float)(bytes / span / 1024);
                    frames = 0; bytes = 0; statT = Clock.Now;
                    if (Connected && ++statLines % 60 == 1) Log.Info($"stats: {Fps:0.0} fps, {KBps:0.0} KB/s, render {RenderMs:0.00} ms, theme {theme.Id}");
                }
                double period = phase is 2 or 4 ? 1.0 / 60 : renderer!.Animating || pending || sent > 0 ? 1.0 / fps : phase == 3 ? 0.1 : 0.25;
                double wait = period - (Clock.Now - t0);
                if (wait > 0.001) pacer.Wait(wait, wake);
            }
            catch (Exception e) when (e is System.IO.IOException or TimeoutException or UnauthorizedAccessException)
            {
                Log.Warn("lcd: " + e.Message);
                if (e is TimeoutException) resetNext = true;
                Disconnect(e.Message);
                nextTry = Clock.Now + 2;
            }
            catch (Exception e)
            {
                Log.Once("engine " + e.GetType().Name + ": " + e.Message, e);
                Thread.Sleep(500);
            }
        }
        try { if (lcd.IsOpen) { lcd.SetBrightness(0); lcd.ScreenOff(); } } catch { }
        lcd.Close();
        renderer?.Dispose();
        introFrame?.Dispose();
    }

    void Backlight(int pct)
    {
        if (pct == level) return;
        lcd.SetBrightness(pct);
        level = pct;
    }

    void Begin(double now)
    {
        Backlight(0);
        intro = introDue;
        introDue = false;
        phase = 1;
        phaseAt = now;
    }

    void Sequence(double now, bool pending)
    {
        switch (phase)
        {
            case 1 when !pending || now - phaseAt > DrawTimeout:
                phase = 2; phaseAt = now;
                break;
            case 2:
                double k = Math.Min(1, (now - phaseAt) / FadeIn);
                Backlight((int)Math.Round(cfg.Brightness * Ease(k)));
                if (k >= 1) { phase = intro ? 3 : 0; phaseAt = now; shownAt = now; }
                break;
            case 3 when now - phaseAt >= Hold:
                phase = 4; phaseAt = now;
                break;
            case 4:
                double j = Math.Min(1, (now - phaseAt) / FadeOut);
                Backlight((int)Math.Round(cfg.Brightness * (1 - Ease(j))));
                if (j >= 1)
                {
                    intro = false;
                    if (switchTo != null) { screen = switchTo; switchTo = null; }
                    phase = 1; phaseAt = now;
                }
                break;
        }
    }

    static double Ease(double k) => k * k * (3 - 2 * k);

    void Tint(byte[] px)
    {
        for (int ty = 0; ty < FrameDiff.TY; ty++)
            for (int tx = 0; tx < FrameDiff.TX; tx++)
            {
                float a = Math.Min(0.6f, heat[ty * FrameDiff.TX + tx] * 0.6f);
                if (a < 0.02f) continue;
                int ia = (int)(a * 256), keep = 256 - ia;
                for (int y = ty * FrameDiff.TH; y < ty * FrameDiff.TH + FrameDiff.TH; y++)
                    for (int o = (y * FrameDiff.W + tx * FrameDiff.TW) * 4, end = o + FrameDiff.TW * 4; o < end; o += 4)
                    {
                        px[o] = (byte)((px[o] * keep + 0xB4 * ia) >> 8);
                        px[o + 1] = (byte)((px[o + 1] * keep + 0x3C * ia) >> 8);
                        px[o + 2] = (byte)((px[o + 2] * keep + 0xFF * ia) >> 8);
                    }
            }
    }

    void Rotate(Snapshot s, double now, bool onPanel)
    {
        if (switchTo != null) { screen = switchTo; switchTo = null; shownAt = now; }
        apps.Clear();
        available.Clear();
        if (!HoldTheme)
        {
            if (cfg.ClaudeApp) available.Add("claude");
            if (cfg.ClaudeApp && s.Get("claude.active") > 0) apps.Add("claude");
            if (cfg.SpotifyApp && s.Get("spotify.present") > 0) available.Add("spotify");
            if (cfg.SpotifyApp && s.Get("spotify.active") > 0) apps.Add("spotify");
        }
        bool step = Interlocked.Exchange(ref stepRequested, 0) == 1;
        var next = Rotation.Pick(screen, now - shownAt, step, cfg.AutoRotate, available, apps, Math.Max(3, cfg.ThemeSecs), Math.Max(3, cfg.AppSecs));
        if (next == screen) return;
        Log.Info($"screen: {next}");
        if (onPanel) { switchTo = next; phase = 4; phaseAt = now; }
        else { screen = next; shownAt = now; }
    }

    Theme Showing()
    {
        var id = screen;
        if (id == "theme") return theme;
        if (appScreen == null || appFor != id || appLook != theme || appArt != AppWatch.ArtVersion)
        {
            appArt = AppWatch.ArtVersion;
            appScreen = Themes.Screen(id, theme);
            appFor = id;
            appLook = theme;
        }
        return appScreen;
    }

    void Connect()
    {
        var ports = cfg.Port == "auto" ? lcd.FindPorts() : [cfg.Port];
        if (ports.Count == 0) { Status = L.T("No screen found. Check the USB cable."); Connected = false; Searching = true; return; }
        string err = "";
        foreach (var port in ports)
        {
            try
            {
                lcd.Open(port);
                if (resetNext)
                {
                    resetNext = false;
                    Log.Warn($"resetting panel on {port}");
                    try { lcd.Reset(); } catch (Exception e) { Log.Warn("reset: " + e.Message); }
                    lcd.Close();
                    resumeAt = Clock.Now + 6;
                    Status = L.T("Restarting the screen…");
                    return;
                }
                level = -1;
                Backlight(0);
                lcd.ScreenOn();
                lcd.SetOrientation(cfg.Flip);
                appliedFlip = cfg.Flip;
                lcdDark = false;
                diff.Invalidate();
                Begin(Clock.Now);
                Connected = true;
                Searching = false;
                Port = port;
                Status = L.F("Connected on {0}", port);
                Log.Info($"connected {port}");
                return;
            }
            catch (Exception e) { err = e.Message; Log.Once($"connect {port}: {err}", e); lcd.Close(); }
        }
        Connected = false;
        Searching = false;
        Status = err;
    }

    void Disconnect(string why)
    {
        lcd.Close();
        Connected = false;
        Searching = false;
        phase = 0;
        intro = false;
        Status = why;
        diff.Invalidate();
    }

    void ApplyControls()
    {
        if (appliedFlip != cfg.Flip)
        {
            lcd.SetOrientation(cfg.Flip);
            appliedFlip = cfg.Flip;
            diff.Invalidate();
        }
        if (phase == 0) Backlight(cfg.Brightness);
    }
}

/// Per-channel curves for panels that come out too blue or too contrasty.
public static class ColorFix
{
    public static byte[]? Lut(Settings cfg)
    {
        double t = Math.Clamp(cfg.ColorTemp, -50, 50) / 50.0;
        double gr = Math.Clamp(cfg.GainR, 0, 100) / 100.0 * (t < 0 ? 1 + 0.3 * t : 1);
        double gg = Math.Clamp(cfg.GainG, 0, 100) / 100.0 * (t > 0 ? 1 - 0.08 * t : 1 + 0.04 * t);
        double gb = Math.Clamp(cfg.GainB, 0, 100) / 100.0 * (t > 0 ? 1 - 0.3 * t : 1);
        double gamma = Math.Clamp(cfg.Gamma, 0.5, 2.0);
        if (Math.Abs(gr - 1) < 1e-3 && Math.Abs(gg - 1) < 1e-3 && Math.Abs(gb - 1) < 1e-3 && Math.Abs(gamma - 1) < 1e-3) return null;
        var lut = new byte[768];
        for (int i = 0; i < 256; i++)
        {
            double v = Math.Pow(i / 255.0, gamma);
            lut[i] = (byte)Math.Round(255 * Math.Clamp(v * gr, 0, 1));
            lut[256 + i] = (byte)Math.Round(255 * Math.Clamp(v * gg, 0, 1));
            lut[512 + i] = (byte)Math.Round(255 * Math.Clamp(v * gb, 0, 1));
        }
        return lut;
    }
}
