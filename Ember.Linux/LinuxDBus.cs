using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using SkiaSharp;
using Tmds.DBus.Protocol;

namespace Ember;

/// Spotify / Media player integration via Linux D-Bus MPRIS2 (org.mpris.MediaPlayer2).
public sealed class MprisMediaWatch : IMediaProvider
{
    Connection? conn;
    string? track;
    double pausedAt = double.NaN;
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public void Poll(Dictionary<string, double> v, Dictionary<string, string> s)
    {
        v["spotify.active"] = 0;
        var addr = Address.Session;
        if (addr == null) return;
        if (conn == null)
        {
            conn = new Connection(addr);
            conn.ConnectAsync().GetAwaiter().GetResult();
        }
        var names = ListNames(conn).GetAwaiter().GetResult();
        var bus = names.FirstOrDefault(n => n.Equals("org.mpris.MediaPlayer2.spotify", StringComparison.OrdinalIgnoreCase))
            ?? names.FirstOrDefault(n => n.Contains("spotify", StringComparison.OrdinalIgnoreCase) && n.StartsWith("org.mpris.MediaPlayer2.", StringComparison.Ordinal))
            ?? names.FirstOrDefault(n => n.StartsWith("org.mpris.MediaPlayer2.", StringComparison.Ordinal));
        if (bus == null) return;

        var props = GetAllPlayerProps(conn, bus).GetAwaiter().GetResult();
        if (!props.TryGetValue("Metadata", out var metaObj) || metaObj is not Dictionary<string, object> meta) return;

        string title = meta.TryGetValue("xesam:title", out var t) ? t?.ToString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(title)) return;

        string artist = meta.TryGetValue("xesam:artist", out var a) && a is string[] arr ? string.Join(", ", arr) : a?.ToString() ?? "";
        string album = meta.TryGetValue("xesam:album", out var al) ? al?.ToString() ?? "" : "";
        string status = props.TryGetValue("PlaybackStatus", out var ps) ? ps?.ToString() ?? "" : "";
        bool playing = status.Equals("Playing", StringComparison.OrdinalIgnoreCase);

        v["spotify.present"] = 1;
        if (playing) pausedAt = double.NaN;
        else if (double.IsNaN(pausedAt)) pausedAt = Clock.Now;
        bool show = playing || Clock.Now - pausedAt < 120;

        double dur = meta.TryGetValue("mpris:length", out var len) ? Convert.ToDouble(len) / 1e6 : 0;
        double pos = props.TryGetValue("Position", out var p) ? Convert.ToDouble(p) / 1e6 : 0;
        pos = Math.Clamp(pos, 0, dur > 0 ? dur : pos);

        string artUrl = meta.TryGetValue("mpris:artUrl", out var au) ? au?.ToString() ?? "" : "";
        string key = $"{title}\n{artist}\n{album}\n{artUrl}";
        if (key != track)
        {
            track = key;
            LoadArt(artUrl);
        }

        v["spotify.active"] = show ? 1 : 0;
        v["spotify.playing"] = playing ? 1 : 0;
        v["spotify.pos"] = pos;
        v["spotify.dur"] = dur > 0 ? dur : double.NaN;
        v["spotify.progress"] = dur > 0 ? pos / dur * 100 : double.NaN;
        s["spotify.title"] = title;
        s["spotify.artist"] = artist;
        s["spotify.album"] = album;
        s["spotify.state"] = playing ? L.T("Now playing") : L.T("Paused");
    }

    static void LoadArt(string url)
    {
        SKBitmap? bmp = null;
        try
        {
            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                var path = Uri.UnescapeDataString(new Uri(url).LocalPath);
                if (File.Exists(path)) bmp = SKBitmap.Decode(path);
            }
            else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                bmp = SKBitmap.Decode(bytes);
            }
        }
        catch (Exception e) { Log.Once("mpris cover " + e.GetType().Name, e); }
        AppWatch.SetArt(bmp);
    }

    static Task<string[]> ListNames(Connection c)
    {
        var w = c.GetMessageWriter();
        w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "ListNames");
        return c.CallMethodAsync(w.CreateMessage(), (Message msg, object? _) =>
        {
            var r = msg.GetBodyReader();
            return r.ReadArrayOfString();
        });
    }

    static Task<Dictionary<string, object>> GetAllPlayerProps(Connection c, string dest)
    {
        var w = c.GetMessageWriter();
        w.WriteMethodCallHeader(dest, "/org/mpris/MediaPlayer2", "org.freedesktop.DBus.Properties", "GetAll", "s");
        w.WriteString("org.mpris.MediaPlayer2.Player");
        return c.CallMethodAsync(w.CreateMessage(), (Message msg, object? _) => ReadVariantDict(msg.GetBodyReader()));
    }

    static Dictionary<string, object> ReadVariantDict(Reader r)
    {
        var d = new Dictionary<string, object>(StringComparer.Ordinal);
        var end = r.ReadDictionaryStart();
        while (r.HasNext(end))
        {
            var key = r.ReadString();
            d[key] = ReadVariant(ref r);
        }
        return d;
    }

    static object ReadVariant(ref Reader r)
    {
        var sig = r.ReadSignature().ToString();
        return sig switch
        {
            "s" or "o" => r.ReadString(),
            "x" => r.ReadInt64(),
            "t" => r.ReadUInt64(),
            "i" => r.ReadInt32(),
            "u" => r.ReadUInt32(),
            "d" => r.ReadDouble(),
            "b" => r.ReadBool(),
            "as" => r.ReadArrayOfString(),
            "a{sv}" => ReadVariantDict(r),
            _ => "",
        };
    }
}

/// Listens to systemd-logind PrepareForSleep on the system bus so the panel darkens before suspend.
public sealed class LogindPowerMonitor : IDisposable
{
    readonly Engine engine;
    Connection? conn;
    IDisposable? sub;

    public LogindPowerMonitor(Engine engine) => this.engine = engine;

    public void Start()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var addr = Address.System;
                if (addr == null) return;
                conn = new Connection(addr);
                await conn.ConnectAsync();
                var rule = new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = "org.freedesktop.login1",
                    Path = "/org/freedesktop/login1",
                    Interface = "org.freedesktop.login1.Manager",
                    Member = "PrepareForSleep",
                };
                sub = await conn.AddMatchAsync(rule, (Message msg, object? _) => msg.GetBodyReader().ReadBool(),
                    (Exception? ex, bool goingToSleep, object? _, object? __) =>
                    {
                        if (ex != null) return;
                        if (goingToSleep) engine.Suspend();
                        else engine.Resume();
                    }, ObserverFlags.None, emitOnCapturedContext: false);
            }
            catch (Exception e) { Log.Warn("logind monitor unavailable: " + e.Message); }
        });
    }

    public void Dispose()
    {
        sub?.Dispose();
        conn?.Dispose();
    }
}
