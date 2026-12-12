using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SkiaSharp;
using Windows.Media.Control;

namespace Ember;

/// Spotify through the Windows media controls (the same source as the volume flyout). Track change loads the cover.
public sealed class MediaWatch : IMediaProvider
{
    GlobalSystemMediaTransportControlsSessionManager? mgr;
    string? track;
    double pausedAt = double.NaN;

    public void Poll(Dictionary<string, double> v, Dictionary<string, string> s)
    {
        mgr ??= GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().GetAwaiter().GetResult();
        var session = mgr.GetSessions().FirstOrDefault(x => x.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));
        v["spotify.active"] = 0;
        if (session == null) return;
        var props = session.TryGetMediaPropertiesAsync().AsTask().GetAwaiter().GetResult();
        if (string.IsNullOrWhiteSpace(props.Title)) return;
        v["spotify.present"] = 1;
        bool playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        if (playing) pausedAt = double.NaN;
        else if (double.IsNaN(pausedAt)) pausedAt = Clock.Now;
        bool show = playing || Clock.Now - pausedAt < 120;

        var tl = session.GetTimelineProperties();
        double dur = (tl.EndTime - tl.StartTime).TotalSeconds;
        double pos = tl.Position.TotalSeconds;
        if (playing) pos += (DateTimeOffset.Now - tl.LastUpdatedTime).TotalSeconds;
        pos = Math.Clamp(pos, 0, dur > 0 ? dur : pos);

        string key = props.Title + "\n" + props.Artist + "\n" + props.AlbumTitle;
        if (key != track)
        {
            track = key;
            LoadArt(props);
        }
        v["spotify.active"] = show ? 1 : 0;
        v["spotify.playing"] = playing ? 1 : 0;
        v["spotify.pos"] = pos;
        v["spotify.dur"] = dur > 0 ? dur : double.NaN;
        v["spotify.progress"] = dur > 0 ? pos / dur * 100 : double.NaN;
        s["spotify.title"] = props.Title;
        s["spotify.artist"] = props.Artist;
        s["spotify.album"] = props.AlbumTitle;
        s["spotify.state"] = playing ? L.T("Now playing") : L.T("Paused");
    }

    static void LoadArt(GlobalSystemMediaTransportControlsSessionMediaProperties props)
    {
        SKBitmap? bmp = null;
        try
        {
            if (props.Thumbnail != null)
            {
                using var stream = props.Thumbnail.OpenReadAsync().AsTask().GetAwaiter().GetResult().AsStreamForRead();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                ms.Position = 0;
                bmp = SKBitmap.Decode(ms);
            }
        }
        catch (Exception e) { Log.Once("cover " + e.GetType().Name, e); }
        AppWatch.SetArt(bmp);
    }
}
