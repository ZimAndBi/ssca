using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SkiaSharp;

namespace Ember;

/// HSV colour flyout with the theme palette on top (Avalonia 11).
sealed class ColorPickerFlyout
{
    const double SW = 236, SH = 140;
    readonly Flyout flyout = new() { Placement = PlacementMode.Bottom };
    readonly Action<string?> picked;
    readonly Border hueFill = new() { Width = SW, Height = SH, CornerRadius = new CornerRadius(8) };
    readonly Border svThumb = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), BorderBrush = Brushes.White, BorderThickness = new Thickness(2), IsHitTestVisible = false };
    readonly Border hueThumb = Knob(), alphaThumb = Knob();
    readonly Border alphaFill = new() { Height = 12, Width = SW, CornerRadius = new CornerRadius(6) };
    readonly TextBox hex = new() { Width = 120, FontFamily = new FontFamily("JetBrains Mono, Liberation Mono, monospace") };
    readonly Border preview = new() { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), BorderBrush = Br("#454545"), BorderThickness = new Thickness(1) };
    double h, s, v, a = 1;
    bool quiet;

    public ColorPickerFlyout(Control target, Theme theme, string? current, bool allowNone, Action<string?> picked)
    {
        this.picked = picked;
        var c = Renderer.Resolve(theme, current, SKColors.White);
        (h, s, v) = ToHsv(c.Red, c.Green, c.Blue);
        a = c.Alpha / 255.0;

        var root = new StackPanel { Width = SW, Spacing = 8 };
        root.Children.Add(new TextBlock { Text = L.T("Theme palette"), FontSize = 12.5, FontWeight = FontWeight.SemiBold, Foreground = Br("#C5C5C5") });

        var pal = new WrapPanel();
        foreach (var (name, _) in theme.Palette)
        {
            var col = Renderer.Resolve(theme, name, SKColors.White);
            var sw = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 6, 6),
                Cursor = new Cursor(StandardCursorType.Hand),
                BorderBrush = current == name ? Br("#FFA066") : Br("#454545"),
                BorderThickness = new Thickness(current == name ? 2 : 1),
                Background = new SolidColorBrush(Color.FromArgb(col.Alpha, col.Red, col.Green, col.Blue)),
            };
            ToolTip.SetTip(sw, name);
            var n = name;
            sw.PointerPressed += (_, _) => { picked(n); flyout.Hide(); };
            pal.Children.Add(sw);
        }
        root.Children.Add(pal);

        var svCanvas = new Canvas { Width = SW, Height = SH, IsHitTestVisible = false };
        svCanvas.Children.Add(svThumb);
        var sv = new Grid { Width = SW, Height = SH, Cursor = new Cursor(StandardCursorType.Cross), Background = Brushes.Transparent };
        sv.Children.Add(hueFill);
        sv.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Color.FromArgb(0, 255, 255, 255), 1) }
            }
        });
        sv.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Colors.Black, 1) }
            }
        });
        sv.Children.Add(svCanvas);
        Drag(sv, p => { s = Math.Clamp(p.X / SW, 0, 1); v = 1 - Math.Clamp(p.Y / SH, 0, 1); Emit(); });
        root.Children.Add(sv);

        var rainbow = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        };
        for (int i = 0; i <= 6; i++) rainbow.GradientStops.Add(new GradientStop(FromHsv(i * 60 % 360, 1, 1, 1), i / 6.0));
        var hueCanvas = new Canvas { IsHitTestVisible = false, Children = { hueThumb } };
        var hue = new Grid { Height = 12, Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent };
        hue.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = rainbow });
        hue.Children.Add(hueCanvas);
        Drag(hue, p => { h = Math.Clamp(p.X / SW, 0, 0.9999) * 360; Emit(); });
        root.Children.Add(hue);

        var alphaCanvas = new Canvas { IsHitTestVisible = false, Children = { alphaThumb } };
        var alpha = new Grid { Height = 12, Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent };
        alpha.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = Br("#3A3A3A") });
        alpha.Children.Add(alphaFill);
        alpha.Children.Add(alphaCanvas);
        Drag(alpha, p => { a = Math.Clamp(p.X / SW, 0, 1); Emit(); });
        root.Children.Add(alpha);

        var row = new DockPanel();
        preview.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(preview, Dock.Left);
        row.Children.Add(preview);
        if (allowNone)
        {
            var none = new Button { Content = L.T("None"), Classes = { "ghost" }, Padding = new Thickness(10, 6) };
            none.Click += (_, _) => { picked(null); flyout.Hide(); };
            DockPanel.SetDock(none, Dock.Right);
            row.Children.Add(none);
        }
        row.Children.Add(hex);
        root.Children.Add(row);

        hex.TextChanged += (_, _) =>
        {
            if (quiet) return;
            var t = (hex.Text ?? "").Trim();
            if (!t.StartsWith('#')) t = "#" + t;
            if (Renderer.ParseHex(t) is SKColor pc)
            {
                (h, s, v) = ToHsv(pc.Red, pc.Green, pc.Blue);
                a = pc.Alpha / 255.0;
                Sync(false);
                picked(t.ToUpperInvariant());
            }
        };

        flyout.Content = new Border
        {
            Background = Br("#2D2D2D"), BorderBrush = Br("#454545"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Child = root,
        };
        Sync(true);
        flyout.ShowAt(target);
    }

    static Border Knob() => new() { Width = 8, Height = 16, CornerRadius = new CornerRadius(4), Background = Brushes.White, BorderBrush = Br("#202020"), BorderThickness = new Thickness(1.5), Margin = new Thickness(0, -2, 0, 0) };
    static IBrush Br(string hex) => new SolidColorBrush(Color.Parse(hex));

    static void Drag(Control el, Action<Point> at)
    {
        bool down = false;
        el.PointerPressed += (_, e) => { down = true; e.Pointer.Capture(el); at(e.GetPosition(el)); e.Handled = true; };
        el.PointerMoved += (_, e) => { if (down) at(e.GetPosition(el)); };
        el.PointerReleased += (_, e) => { down = false; e.Pointer.Capture(null); };
    }

    void Emit() { Sync(true); picked(hex.Text); }

    void Sync(bool updateHex)
    {
        var c = FromHsv(h, s, v, a);
        hueFill.Background = new SolidColorBrush(FromHsv(h, 1, 1, 1));
        preview.Background = new SolidColorBrush(c);
        alphaFill.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 0), new GradientStop(Color.FromArgb(255, c.R, c.G, c.B), 1) }
        };
        Canvas.SetLeft(svThumb, s * SW - 7);
        Canvas.SetTop(svThumb, (1 - v) * SH - 7);
        Canvas.SetLeft(hueThumb, h / 360 * SW - 4);
        Canvas.SetLeft(alphaThumb, a * SW - 4);
        if (updateHex)
        {
            quiet = true;
            hex.Text = c.A == 255 ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}";
            quiet = false;
        }
    }

    public static (double H, double S, double V) ToHsv(byte r, byte g, byte b)
    {
        double R = r / 255.0, G = g / 255.0, B = b / 255.0;
        double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B)), d = max - min;
        double hh = d == 0 ? 0 : max == R ? 60 * (((G - B) / d) % 6) : max == G ? 60 * ((B - R) / d + 2) : 60 * ((R - G) / d + 4);
        if (hh < 0) hh += 360;
        return (hh, max == 0 ? 0 : d / max, max);
    }

    public static Color FromHsv(double hh, double ss, double vv, double aa)
    {
        double c = vv * ss, x = c * (1 - Math.Abs(hh / 60 % 2 - 1)), m = vv - c;
        var (r, g, b) = hh switch { < 60 => (c, x, 0d), < 120 => (x, c, 0d), < 180 => (0d, c, x), < 240 => (0d, x, c), < 300 => (x, 0d, c), _ => (c, 0d, x) };
        return Color.FromArgb((byte)Math.Round(aa * 255), (byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }
}

/// Searchable list of every sensor key with its live value.
sealed class SensorPickerFlyout
{
    readonly Flyout flyout = new() { Placement = PlacementMode.Bottom };

    public SensorPickerFlyout(Control target, bool allowNone, Action<SensorInfo?> picked)
    {
        var search = new TextBox { Watermark = L.T("Search"), Margin = new Thickness(0, 0, 0, 8) };
        var list = new StackPanel();
        var all = SensorCatalog.All.Concat(LinuxApp.Sensors.Raw).ToList();
        var snap = LinuxApp.Sensors.Current;
        var rows = new List<(SensorInfo Info, Control Row)>();

        if (allowNone)
        {
            var none = Row(L.T("None (no sensor)"), "", "");
            none.PointerPressed += (_, _) => { picked(null); flyout.Hide(); };
            list.Children.Add(none);
        }

        foreach (var g in all.GroupBy(x => x.Group))
        {
            list.Children.Add(new TextBlock { Text = L.T(g.Key), FontSize = 12.5, FontWeight = FontWeight.SemiBold, Foreground = Br("#C5C5C5"), Margin = new Thickness(6, 10, 0, 4) });
            foreach (var info in g)
            {
                var val = snap.Str(info.Key) ?? (double.IsNaN(snap.Get(info.Key)) ? "" : snap.Get(info.Key).ToString(snap.Get(info.Key) < 10 ? "0.0" : "0", L.Culture) + " " + info.Unit);
                var r = Row(L.T(info.Label), info.Key, val);
                var i = info;
                r.PointerPressed += (_, _) => { picked(i); flyout.Hide(); };
                rows.Add((info, r));
                list.Children.Add(r);
            }
        }

        search.TextChanged += (_, _) =>
        {
            var q = (search.Text ?? "").Trim();
            foreach (var (info, row) in rows)
                row.IsVisible = q.Length == 0 || info.Label.Contains(q, StringComparison.OrdinalIgnoreCase) || info.Key.Contains(q, StringComparison.OrdinalIgnoreCase) || info.Group.Contains(q, StringComparison.OrdinalIgnoreCase);
        };

        var root = new DockPanel { Width = 380, Height = 420 };
        DockPanel.SetDock(search, Dock.Top);
        root.Children.Add(search);
        root.Children.Add(new ScrollViewer { Content = list });
        flyout.Content = new Border
        {
            Background = Br("#2D2D2D"), BorderBrush = Br("#454545"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = root,
        };
        flyout.ShowAt(target);
        search.Focus();
    }

    static IBrush Br(string hex) => new SolidColorBrush(Color.Parse(hex));

    static Border Row(string label, string key, string value)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var left = new StackPanel();
        left.Children.Add(new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
        if (key.Length > 0) left.Children.Add(new TextBlock { Text = key, Foreground = Br("#9A9A9A"), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
        g.Children.Add(left);
        var v = new TextBlock { Text = value, Foreground = Br("#C5C5C5"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        var b = new Border { Child = g, Padding = new Thickness(8, 5), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        b.PointerEntered += (_, _) => b.Background = Br("#383838");
        b.PointerExited += (_, _) => b.Background = Brushes.Transparent;
        return b;
    }
}
