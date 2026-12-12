using System;
using System.IO;
using System.Linq;
using SkiaSharp;

namespace Ember;

/// The Ember mark, loaded from the embedded logo asset so the tray, the window, the exe icon and the panel match.
public static class Icons
{
    static readonly Lazy<SKBitmap> Source = new(() =>
    {
        using var s = typeof(Icons).Assembly.GetManifestResourceStream("logo.png")
            ?? throw new InvalidOperationException("Missing embedded logo.png");
        return SKBitmap.Decode(s) ?? throw new InvalidOperationException("Cannot decode logo.png");
    });

    static SKColor C(uint rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    public static SKBitmap Logo(int size) =>
        Source.Value.Resize(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
        ?? Source.Value.Copy();

    public static void Draw(SKCanvas c, float s)
    {
        using var p = new SKPaint { IsAntialias = true };
        using var img = SKImage.FromBitmap(Source.Value);
        c.DrawImage(img, new SKRect(0, 0, s, s), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), p);
    }

    /// The card the panel shows for a few seconds when Ember starts.
    public static SKBitmap Intro()
    {
        const int w = TuringProtocol.Width, h = TuringProtocol.Height;
        var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var c = new SKCanvas(bmp);
        c.Clear(C(0x1C1C1C));
        c.Save();
        c.Translate(w / 2f - 40, 58);
        Draw(c, 80);
        c.Restore();
        using var bold = Renderer.Face("Segoe UI Variable Display", 600);
        using var regular = Renderer.Face("Segoe UI Variable Text", 400);
        void Text(string text, SKTypeface tf, float size, float y, uint color)
        {
            using var f = new SKFont(tf, size) { Edging = SKFontEdging.SubpixelAntialias };
            using var p = new SKPaint { IsAntialias = true, Color = C(color) };
            c.DrawText(text, (w - f.MeasureText(text)) / 2, y, f, p);
        }
        Text("Ember", bold, 36, 190, 0xFFFFFF);
        Text(L.F("version {0}", AppPaths.Version), regular, 14, 214, 0xC5C5C5);
        Text("github.com/cybvlsky/Ember", regular, 13, 280, 0x9A9A9A);
        Text(L.T("made by cybvlsky"), regular, 13, 299, 0x7A7A7A);
        return bmp;
    }

    public static void WriteIco(string path)
    {
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        var pngs = sizes.Select(sz => { using var b = Logo(sz); using var d = b.Encode(SKEncodedImageFormat.Png, 100); return d.ToArray(); }).ToArray();
        using var f = File.Create(path);
        using var w = new BinaryWriter(f);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
            w.Write(pngs[i].Length); w.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
    }
}
