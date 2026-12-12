using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SkiaSharp;
using Shapes = Avalonia.Controls.Shapes;

namespace Ember;

/// The layout editor for Avalonia: live canvas with drag/resize/snap, layer list, full property panel, undo, live push.
public partial class MainWindow
{
    Theme? draft;
    Renderer? editR;
    bool editRDirty = true, editFirst = true, layersQuiet, fieldsQuiet, live;
    readonly SKBitmap editFrame = new(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
    readonly WriteableBitmap editBmp = new(new PixelSize(W, H), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
    int sel = -1, hover = -1;
    readonly List<string> undo = new();
    int undoAt = -1;
    string savedJson = "";
    readonly DispatcherTimer commitTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer liveTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    CheckBox? liveBox;

    readonly Shapes.Rectangle selRect = new() { Stroke = Br("#FFA066"), StrokeThickness = 1, IsVisible = false };
    readonly Shapes.Rectangle hoverRect = new() { Stroke = Br("#80FFFFFF"), StrokeThickness = 0.8, StrokeDashArray = [3, 3], IsVisible = false };
    readonly Shapes.Rectangle[] handles = Enumerable.Range(0, 8).Select(_ => new Shapes.Rectangle { Width = 6, Height = 6, Fill = Brushes.White, Stroke = Br("#FFA066"), StrokeThickness = 1, IsVisible = false }).ToArray();
    readonly Shapes.Line guideV = new() { Stroke = Br("#FF3DAE"), StrokeThickness = 0.8, StartPoint = new Point(0, -20), EndPoint = new Point(0, H + 20), IsVisible = false };
    readonly Shapes.Line guideH = new() { Stroke = Br("#FF3DAE"), StrokeThickness = 0.8, StartPoint = new Point(-20, 0), EndPoint = new Point(W + 20, 0), IsVisible = false };
    readonly TextBlock sizeText = new() { FontSize = 8, Foreground = Br("#1A1208"), FontWeight = FontWeight.SemiBold };
    Border? sizeLabel;

    int dragMode, dragHandle;
    Point dragStart;
    float ox, oy, ow, oh;
    SKRect ob;
    bool dragMoved;
    TextBox? fx, fy, fw, fh;

    bool EditorDirty => draft != null && draft.ToJson() != savedJson;

    static readonly string[] BoxTypes = ["rect", "glow", "image", "bar", "gauge", "graph", "cores"];

    static readonly Dictionary<string, string> TypeNames = new()
    {
        ["text"] = "Text", ["gauge"] = "Gauge", ["bar"] = "Bar", ["graph"] = "Graph",
        ["cores"] = "Cores", ["icon"] = "Icon", ["rect"] = "Rectangle", ["glow"] = "Glow", ["image"] = "Image",
    };

    static readonly (string Glyph, string Name)[] Glyphs =
    [
        ("E950", "Processor"), ("E964", "Card or memory"), ("E9CA", "Temperature"), ("E945", "Power"), ("E9D9", "Activity"), ("E95E", "Pulse"),
        ("E74B", "Download"), ("E74A", "Upload"), ("E8CB", "Up and down"), ("E968", "Network"), ("E701", "Wi-Fi"), ("E704", "Antenna"),
        ("EDA2", "Disk"), ("E7F4", "Monitor"), ("E7F8", "Laptop"), ("E917", "Clock"), ("E916", "Stopwatch"), ("E787", "Calendar"),
        ("E706", "Sun"), ("E708", "Moon"), ("E7E8", "Power button"), ("E713", "Settings"), ("E9F5", "Gears"), ("E8D6", "Music"),
        ("E767", "Speaker"), ("E7F6", "Headphones"), ("E7FC", "Gamepad"), ("E734", "Star outline"), ("E735", "Star"), ("E781", "Lamp"),
        ("E790", "Palette"), ("E80F", "Home"), ("E77B", "Person"), ("E946", "Info"), ("E7BA", "Warning"), ("E930", "OK"),
        ("E9D2", "Chart"), ("E753", "Cloud"), ("E9E9", "Sliders"), ("E7C1", "Flag"), ("ED5A", "Clock face"), ("E895", "Sync"),
    ];

    static readonly (string Name, string A1, string A2, string A3)[] Presets =
    [
        ("Amber", "#FFC53D", "#FF6A3D", "#FFA066"), ("Aurora", "#4FE3D6", "#7B6CFF", "#D47CFF"), ("Neon", "#00E5FF", "#FF2E97", "#F9F871"),
        ("Ice", "#7DD3FC", "#A78BFA", "#E0F2FE"), ("Forest", "#A3E635", "#22C55E", "#FACC15"), ("Rose", "#FDA4AF", "#F472B6", "#C084FC"),
        ("Blood", "#FF6B6B", "#C81D25", "#FFB4A2"), ("Ocean", "#38BDF8", "#2563EB", "#22D3EE"),
    ];

    static List<string>? fontNames;

    void InitEditor()
    {
        EditImage.Source = editBmp;
        foreach (var (kind, label) in new[]
        {
            ("text", "Text"), ("value", "Value"), ("gauge", "Gauge"), ("ring", "Ring"),
            ("bar", "Bar"), ("graph", "Graph"), ("cores", "Cores"), ("icon", "Icon"),
            ("rect", "Rectangle"), ("glow", "Glow"), ("image", "Image"), ("clock", "Clock"),
            ("nowplaying", "Music"), ("cover", "Cover"), ("claude", "Claude"),
        })
        {
            var b = new Button { Content = T(label), Classes = { "ghost" }, Padding = new Thickness(8, 5), Margin = new Thickness(0, 0, 4, 4), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
            var k = kind;
            b.Click += (_, _) => _ = AddWidgetAsync(k);
            AddPanel.Children.Add(b);
        }

        Overlay.Children.Add(hoverRect);
        Overlay.Children.Add(selRect);
        Overlay.Children.Add(guideV);
        Overlay.Children.Add(guideH);
        foreach (var h in handles) Overlay.Children.Add(h);
        sizeLabel = new Border { Background = Br("#FFA066"), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 1), Child = sizeText, IsVisible = false };
        Overlay.Children.Add(sizeLabel);

        CanvasHost.PointerPressed += CanvasDown;
        CanvasHost.PointerMoved += CanvasMove;
        CanvasHost.PointerReleased += CanvasUp;
        CanvasHost.PointerExited += (_, _) => { hover = -1; CursorPos.Text = ""; };
        Layers.SelectionChanged += (_, _) => { if (!layersQuiet && Layers.SelectedItem is ListBoxItem li && li.Tag is int idx) Select(idx); };
        LayerUp.Click += (_, _) => MoveLayer(1);
        LayerDown.Click += (_, _) => MoveLayer(-1);
        LayerDup.Click += (_, _) => Duplicate();
        LayerDel.Click += (_, _) => DeleteSel();
        commitTimer.Tick += (_, _) => { commitTimer.Stop(); Commit(); };
        liveTimer.Tick += (_, _) => { liveTimer.Stop(); if (live && draft != null) LinuxApp.Engine.Theme = draft.Clone(); };
    }

    void DisposeEditor()
    {
        editR?.Dispose();
        editR = null;
    }

    async void OpenEditor(Theme t)
    {
        if (draft != null && EditorDirty && draft.Id != t.Id &&
            !await Confirm(T("Unsaved changes"), L.F("{0} has unsaved changes. Discard them and open {1}?", T(draft.Name), T(t.Name)), T("Discard"), T("Cancel")))
        {
            NavEditor.IsChecked = true;
            return;
        }
        LoadDraft(t.Clone());
        if (NavEditor.IsChecked == true) Show("editor"); else NavEditor.IsChecked = true;
    }

    void NewTheme()
    {
        var t = new Theme
        {
            Name = T("My theme"), Font = "Inter", Bg = "#0D0C0B",
            Palette = new Dictionary<string, string>
            {
                ["card"] = "#1A1816", ["line"] = "#2E2A27", ["text"] = "#FFFFFF", ["sub"] = "#C5C5C5", ["dim"] = "#9A9A9A",
                ["track"] = "#2A2623", ["a1"] = "#FFB88A", ["a2"] = "#FF6A1F", ["a3"] = "#FF8A3D", ["warn"] = "#FFB020", ["crit"] = "#FF4D4D",
            },
            Widgets =
            {
                new Widget { Type = "glow", Name = T("Glow"), X = 240, Y = -160, W = 440, H = 340, Color = "a2/18" },
                new Widget { Type = "rect", Name = T("Card"), X = 10, Y = 10, W = 460, H = 300, Radius = 16, Colors = ["#1C1A18", "#141210"], Stroke = "line" },
                new Widget { Type = "text", Name = T("Clock"), X = 240, Y = 120, Align = "center", Text = "{time:HH:mm}", Size = 64, Weight = 600, Color = "text" },
                new Widget { Type = "text", Name = T("Date"), X = 240, Y = 200, Align = "center", Text = "{date:dddd, d MMMM}", Size = 14, Color = "sub" },
            },
        };
        OpenEditor(t);
    }

    void LoadDraft(Theme t)
    {
        commitTimer.Stop();
        draft = t;
        AppWatch.Editing = t;
        sel = -1; hover = -1;
        undo.Clear();
        undo.Add(t.ToJson());
        undoAt = 0;
        savedJson = t.Id == "" ? "" : undo[0];
        editRDirty = true;
        RebuildLayers();
        RebuildProps();
        if (live) LinuxApp.Engine.Theme = draft.Clone();
    }

    void ShowEditorActions()
    {
        if (draft == null) LoadDraft(LinuxApp.Engine.Theme.Clone());
        UpdateEditorSub();
        TopActions.Children.Add(Btn(T("Undo"), false, Undo, T("Undo (Ctrl+Z)")));
        TopActions.Children.Add(Btn(T("Redo"), false, Redo, T("Redo (Ctrl+Y)")));
        liveBox = new CheckBox { Content = T("Live on the screen"), IsChecked = live, VerticalAlignment = VerticalAlignment.Center };
        liveBox.IsCheckedChanged += (_, _) =>
        {
            if (liveBox.IsChecked == true) { live = true; if (draft != null) LinuxApp.Engine.Theme = draft.Clone(); }
            else StopLiveEdit();
        };
        TopActions.Children.Add(liveBox);
        TopActions.Children.Add(Btn(T("Export"), false, () => _ = Export(), T("Save the theme to a .json file")));
        TopActions.Children.Add(Btn(T("Save"), true, Save, T("Save and show on the screen (Ctrl+S)")));
    }

    void UpdateEditorSub()
    {
        if (draft == null) return;
        EditorName.Text = T(draft.Name);
        EditorState.Text = draft.BuiltIn ? T("Built in. Saving makes your own copy.") : EditorDirty ? T("Unsaved changes") : "";
        UpdateLinkCost();
    }

    int costRun;

    void UpdateLinkCost()
    {
        if (draft == null) return;
        var copy = draft.Clone();
        int run = ++costRun;
        Task.Run(() => FrameDiff.LinkUse(copy)).ContinueWith(r =>
        {
            if (run != costRun || r.IsFaulted) return;
            Dispatcher.UIThread.Post(() =>
            {
                double pct = r.Result / FrameDiff.Bandwidth * 100;
                LinkCost.Text = L.F("Link {0:0}%", pct);
                LinkCost.Foreground = pct >= 80 ? Br("#FFC857") : SubBrush;
            });
        });
    }

    void StopLiveEdit()
    {
        if (!live) return;
        live = false;
        if (liveBox != null) liveBox.IsChecked = false;
        LinuxApp.Engine.Theme = LinuxApp.AllThemes.FirstOrDefault(t => t.Id == LinuxApp.Cfg.Theme) ?? LinuxApp.Engine.Theme;
    }

    void Save()
    {
        if (draft == null) return;
        commitTimer.Stop(); Commit();
        LinuxApp.AllThemes = Themes.LoadAll();
        if (draft.BuiltIn || draft.Id == "")
        {
            var builtIn = LinuxApp.AllThemes.FirstOrDefault(t => t.Id == draft.Id && t.BuiltIn);
            if (builtIn != null && builtIn.Name == draft.Name) draft.Name = L.F("{0} (mine)", T(draft.Name));
            draft.Id = Themes.NewId(draft.Name, LinuxApp.AllThemes);
            draft.BuiltIn = false;
        }
        try
        {
            Themes.Save(draft);
            savedJson = draft.ToJson();
            LinuxApp.AllThemes = Themes.LoadAll();
            LinuxApp.SetTheme(LinuxApp.AllThemes.FirstOrDefault(t => t.Id == draft.Id) ?? draft);
            UpdateThemeCard();
            UpdateEditorSub();
            Toast(L.F("Saved {0}. It is on the screen now.", draft.Name));
        }
        catch (Exception e) { Log.Error("save theme", e); Toast(T("Could not save: ") + e.Message, true); }
    }

    async Task Export()
    {
        if (draft == null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = Themes.NewId(draft.Name, []) + ".json",
            FileTypeChoices = [new FilePickerFileType(T("Ember theme")) { Patterns = ["*.json"] }],
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            File.WriteAllText(path, draft.ToJson());
            Toast(T("Exported"));
        }
    }

    void Commit()
    {
        if (draft == null) return;
        var j = draft.ToJson();
        if (undoAt >= 0 && undo[undoAt] == j) return;
        undo.RemoveRange(undoAt + 1, undo.Count - undoAt - 1);
        undo.Add(j);
        if (undo.Count > 300) undo.RemoveAt(0);
        undoAt = undo.Count - 1;
        UpdateEditorSub();
    }

    void Undo() { commitTimer.Stop(); Commit(); if (undoAt <= 0) return; undoAt--; Restore(undo[undoAt]); }
    void Redo() { if (undoAt >= undo.Count - 1) return; undoAt++; Restore(undo[undoAt]); }

    void Restore(string json)
    {
        var t = Ember.Theme.Parse(json);
        t.Id = draft!.Id; t.BuiltIn = draft.BuiltIn;
        draft = t; AppWatch.Editing = t;
        if (sel >= draft.Widgets.Count) sel = draft.Widgets.Count - 1;
        editRDirty = true;
        RebuildLayers(); RebuildProps(); PushLive(); UpdateEditorSub();
    }

    void Changed(bool layers = false)
    {
        editRDirty = true;
        if (layers) RebuildLayers();
        PushLive();
        commitTimer.Stop();
        commitTimer.Start();
    }

    void PushLive() { if (live) { liveTimer.Stop(); liveTimer.Start(); } }

    void TickEditor()
    {
        if (draft == null) return;
        if (editRDirty || editR == null)
        {
            editR?.Dispose();
            editR = new Renderer(draft);
            editRDirty = false;
            editFirst = true;
        }
        using (var c = new SKCanvas(editFrame)) editR.Render(c, SnapForPreview(), editFirst ? 0 : 0.033, Clock.Now);
        editFirst = false;
        WriteBmp(editBmp, editFrame);
        DrawOverlay();
    }

    SKRect Box(int i)
    {
        if (draft == null || i < 0 || i >= draft.Widgets.Count) return SKRect.Empty;
        var w = draft.Widgets[i];
        if (editR != null && w.Type is "text" or "icon")
        {
            var b = editR.Bounds(i);
            if (!b.IsEmpty) return b;
        }
        return SKRect.Create(w.X, w.Y, Math.Max(w.W, 12), Math.Max(w.H, 12));
    }

    void DrawOverlay()
    {
        if (hover >= 0 && hover != sel && draft != null && hover < draft.Widgets.Count)
        {
            var b = Box(hover);
            hoverRect.Width = b.Width; hoverRect.Height = b.Height;
            Canvas.SetLeft(hoverRect, b.Left); Canvas.SetTop(hoverRect, b.Top);
            hoverRect.IsVisible = true;
        }
        else hoverRect.IsVisible = false;

        if (sel >= 0 && draft != null && sel < draft.Widgets.Count)
        {
            var b = Box(sel);
            selRect.Width = b.Width; selRect.Height = b.Height;
            Canvas.SetLeft(selRect, b.Left); Canvas.SetTop(selRect, b.Top);
            selRect.IsVisible = true;
            bool sized = BoxTypes.Contains(draft.Widgets[sel].Type);
            if (sized)
            {
                (double x, double y)[] pts = [(b.Left, b.Top), (b.MidX, b.Top), (b.Right, b.Top), (b.Right, b.MidY), (b.Right, b.Bottom), (b.MidX, b.Bottom), (b.Left, b.Bottom), (b.Left, b.MidY)];
                for (int i = 0; i < 8; i++)
                {
                    Canvas.SetLeft(handles[i], pts[i].x - 3); Canvas.SetTop(handles[i], pts[i].y - 3);
                    handles[i].IsVisible = true;
                }
            }
            else foreach (var h in handles) h.IsVisible = false;

            if (dragMode > 0 && sizeLabel != null)
            {
                var w = draft.Widgets[sel];
                sizeText.Text = dragMode == 1 ? $"{Math.Round(w.X)}, {Math.Round(w.Y)}" : $"{Math.Round(w.W)} × {Math.Round(w.H)}";
                Canvas.SetLeft(sizeLabel, b.Left); Canvas.SetTop(sizeLabel, Math.Max(0, b.Top - 16));
                sizeLabel.IsVisible = true;
            }
            else if (sizeLabel != null) sizeLabel.IsVisible = false;
        }
        else
        {
            selRect.IsVisible = false;
            foreach (var h in handles) h.IsVisible = false;
            if (sizeLabel != null) sizeLabel.IsVisible = false;
        }
    }

    int HitHandle(Point p)
    {
        if (sel < 0 || draft == null || !BoxTypes.Contains(draft.Widgets[sel].Type)) return -1;
        var b = Box(sel);
        (double x, double y)[] pts = [(b.Left, b.Top), (b.MidX, b.Top), (b.Right, b.Top), (b.Right, b.MidY), (b.Right, b.Bottom), (b.MidX, b.Bottom), (b.Left, b.Bottom), (b.Left, b.MidY)];
        for (int i = 0; i < 8; i++)
            if (Math.Abs(p.X - pts[i].x) <= 6 && Math.Abs(p.Y - pts[i].y) <= 6) return i;
        return -1;
    }

    int HitWidget(Point p)
    {
        if (draft == null) return -1;
        for (int i = draft.Widgets.Count - 1; i >= 0; i--)
        {
            if (draft.Widgets[i].Locked == true) continue;
            var b = Box(i);
            if (p.X >= b.Left - 3 && p.X <= b.Right + 3 && p.Y >= b.Top - 3 && p.Y <= b.Bottom + 3) return i;
        }
        return -1;
    }

    void CanvasDown(object? sender, PointerPressedEventArgs e)
    {
        if (draft == null) return;
        CanvasHost.Focus();
        var p = e.GetPosition(CanvasHost);
        dragStart = p; dragMoved = false;
        int hh = HitHandle(p);
        if (hh >= 0)
        {
            dragMode = 2; dragHandle = hh;
            var w = draft.Widgets[sel]; ox = w.X; oy = w.Y; ow = w.W; oh = w.H;
            e.Pointer.Capture(CanvasHost);
            return;
        }
        int hit = HitWidget(p);
        Select(hit);
        if (hit >= 0)
        {
            dragMode = 1;
            var w = draft.Widgets[hit]; ox = w.X; oy = w.Y; ob = Box(hit);
            e.Pointer.Capture(CanvasHost);
        }
    }

    void CanvasMove(object? sender, PointerEventArgs e)
    {
        if (draft == null) return;
        var p = e.GetPosition(CanvasHost);
        CursorPos.Text = $"{Math.Clamp((int)Math.Round(p.X), 0, W)}, {Math.Clamp((int)Math.Round(p.Y), 0, H)}";
        if (dragMode == 0)
        {
            hover = HitHandle(p) >= 0 ? sel : HitWidget(p);
            return;
        }
        double dx = p.X - dragStart.X, dy = p.Y - dragStart.Y;
        if (!dragMoved && Math.Abs(dx) < 2 && Math.Abs(dy) < 2) return;
        dragMoved = true;
        var w = draft.Widgets[sel];
        bool free = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (dragMode == 1)
        {
            var (nx, gx) = SnapMove(ob.Left + dx, ob.Width, W, free);
            var (ny, gy) = SnapMove(ob.Top + dy, ob.Height, H, free);
            w.X = (float)Math.Round(ox + (nx - ob.Left));
            w.Y = (float)Math.Round(oy + (ny - ob.Top));
            if (gx is double vx) { guideV.StartPoint = new Point(vx, -20); guideV.EndPoint = new Point(vx, H + 20); guideV.IsVisible = true; } else guideV.IsVisible = false;
            if (gy is double hy) { guideH.StartPoint = new Point(-20, hy); guideH.EndPoint = new Point(W + 20, hy); guideH.IsVisible = true; } else guideH.IsVisible = false;
        }
        else
        {
            float l = ox, t = oy, r = ox + ow, bt = oy + oh;
            if (dragHandle is 0 or 6 or 7) l = Math.Min(r - 8, (float)Math.Round(ox + dx));
            if (dragHandle is 2 or 3 or 4) r = Math.Max(l + 8, (float)Math.Round(ox + ow + dx));
            if (dragHandle is 0 or 1 or 2) t = Math.Min(bt - 8, (float)Math.Round(oy + dy));
            if (dragHandle is 4 or 5 or 6) bt = Math.Max(t + 8, (float)Math.Round(oy + oh + dy));
            w.X = l; w.Y = t; w.W = r - l; w.H = bt - t;
        }
        SyncXYWH();
        editRDirty = true;
    }

    void CanvasUp(object? sender, PointerReleasedEventArgs e)
    {
        if (dragMode > 0)
        {
            e.Pointer.Capture(null);
            dragMode = 0;
            guideV.IsVisible = guideH.IsVisible = false;
            if (dragMoved) { Commit(); PushLive(); }
        }
    }

    static (double Pos, double? Guide) SnapMove(double v, double size, int limit, bool free)
    {
        if (free) return (v, null);
        double[] targets = [0, 8, 16, limit / 2.0, limit - 16, limit - 8, limit];
        foreach (var t in targets)
        {
            if (Math.Abs(v - t) < 4) return (t, t);
            if (Math.Abs(v + size - t) < 4) return (t - size, t);
            if (Math.Abs(v + size / 2 - t) < 4) return (t - size / 2, t);
        }
        return (v, null);
    }

    void EditorKey(KeyEventArgs e)
    {
        if (draft == null) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.Z) { Undo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y) { Redo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.S) { Save(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.D) { Duplicate(); e.Handled = true; return; }
        if (e.Key == Key.Delete && sel >= 0 && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        { DeleteSel(); e.Handled = true; return; }
        if (sel >= 0 && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            int step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
            int dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            int dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            if (dx != 0 || dy != 0)
            {
                draft.Widgets[sel].X += dx;
                draft.Widgets[sel].Y += dy;
                SyncXYWH(); Changed(); e.Handled = true;
            }
        }
    }

    void Select(int i)
    {
        sel = i;
        layersQuiet = true;
        Layers.SelectedIndex = i < 0 || draft == null ? -1 : draft.Widgets.Count - 1 - i;
        layersQuiet = false;
        RebuildProps();
    }

    void RebuildLayers()
    {
        if (draft == null) return;
        layersQuiet = true;
        Layers.Items.Clear();
        for (int i = draft.Widgets.Count - 1; i >= 0; i--)
        {
            var w = draft.Widgets[i];
            var label = !string.IsNullOrWhiteSpace(w.Name) ? w.Name!
                : T(TypeNames.GetValueOrDefault(w.Type, w.Type)) + (w.Text != null ? $": {w.Text}" : w.Sensor != null ? $": {w.Sensor}" : "");
            if (w.Locked == true) label = "🔒 " + label;
            Layers.Items.Add(new ListBoxItem { Content = label, Tag = i });
        }
        if (sel >= 0 && sel < draft.Widgets.Count) Layers.SelectedIndex = draft.Widgets.Count - 1 - sel;
        layersQuiet = false;
    }

    static List<Widget>? Block(string kind) => kind switch
    {
        "nowplaying" =>
        [
            new() { Type = "rect", Name = "Now playing card", X = 40, Y = 80, W = 400, H = 160, Radius = 10, Color = "card" },
            new() { Type = "rect", Name = "Cover backdrop", X = 56, Y = 96, W = 128, H = 128, Radius = 6, Color = "track" },
            new() { Type = "image", Name = "Cover", X = 56, Y = 96, W = 128, H = 128, Radius = 6, Src = "@art" },
            new() { Type = "text", Name = "State", X = 200, Y = 104, Text = "{spotify.state}", Size = 12, Weight = 600, Color = "a1" },
            new() { Type = "text", Name = "Title", X = 200, Y = 124, W = 224, Text = "{spotify.title}", Size = 20, Weight = 600, Color = "text", Mode = "ellipsis" },
            new() { Type = "text", Name = "Artist", X = 200, Y = 154, W = 224, Text = "{spotify.artist}", Size = 14, Color = "sub", Mode = "ellipsis" },
            new() { Type = "bar", Name = "Progress", X = 200, Y = 196, W = 224, H = 4, Radius = 2, Sensor = "spotify.progress", Color = "a1", Track = "track" },
            new() { Type = "text", Name = "Position", X = 200, Y = 208, Text = "{spotify.pos:mss}", Size = 11, Color = "dim" },
            new() { Type = "text", Name = "Length", X = 424, Y = 208, Align = "right", Text = "{spotify.dur:mss}", Size = 11, Color = "dim" },
        ],
        "claude" =>
        [
            new() { Type = "rect", Name = "Claude card", X = 40, Y = 80, W = 400, H = 160, Radius = 10, Color = "card" },
            new() { Type = "text", Name = "Claude Code", X = 56, Y = 94, Text = "Claude Code", Size = 13, Weight = 600, Color = "sub" },
            new() { Type = "text", Name = "Reset", X = 424, Y = 95, Align = "right", Text = "{claude.resetText}", Size = 11, Color = "dim" },
            new() { Type = "text", Name = "Session cost", X = 56, Y = 118, Text = "{claude.block.cost:usd}", Size = 36, Weight = 600, Color = "text" },
            new() { Type = "text", Name = "Session tokens", X = 424, Y = 124, Align = "right", Text = "{claude.block.tokens:tok} tokens", Size = 13, Color = "sub" },
            new() { Type = "text", Name = "Month", X = 424, Y = 144, Align = "right", Text = "{claude.month.cost:usd} this month", Size = 13, Color = "sub" },
            new() { Type = "bar", Name = "Limit bar", X = 56, Y = 186, W = 368, H = 6, Radius = 3, Sensor = "claude.block.pct", Color = "a1", Track = "track", Warn = 75, Crit = 90 },
            new() { Type = "text", Name = "Limit", X = 56, Y = 202, Text = "Session limit {claude.block.pct:0}%", Size = 11, Color = "dim" },
        ],
        "cover" => [new() { Type = "image", Name = "Cover", X = 176, Y = 96, W = 128, H = 128, Radius = 6, Src = "@art" }],
        _ => null,
    };

    async Task AddWidgetAsync(string kind)
    {
        if (draft == null) return;
        if (Block(kind) is { } block)
        {
            draft.Widgets.AddRange(block);
            sel = draft.Widgets.Count - block.Count;
            Changed(true); RebuildProps(); commitTimer.Stop(); Commit(); CanvasHost.Focus();
            return;
        }
        Widget? w = kind switch
        {
            "value" => new() { Type = "text", X = 240, Y = 140, Align = "center", Text = "{cpu.temp:0}°", Sensor = "cpu.temp", Size = 40, Weight = 600, Color = "text", Warn = 80, Crit = 90 },
            "clock" => new() { Type = "text", X = 240, Y = 130, Align = "center", Text = "{time:HH:mm}", Size = 48, Weight = 600, Color = "text" },
            "gauge" => new() { Type = "gauge", X = 180, Y = 100, W = 120, H = 120, Sensor = "cpu.load", Thickness = 10, Colors = ["a1", "a2"], Glow = 8, Mode = "dot" },
            "ring" => new() { Type = "gauge", X = 190, Y = 110, W = 100, H = 100, Sensor = "gpu.load", Thickness = 8, Start = -90, Sweep = 360, Colors = ["a1", "a2"] },
            "bar" => new() { Type = "bar", X = 160, Y = 156, W = 160, H = 8, Sensor = "ram.load", Colors = ["a1", "a2"] },
            "graph" => new() { Type = "graph", X = 140, Y = 120, W = 200, H = 70, Sensor = "cpu.load", Max = 100, Points = 80, Thickness = 2, Colors = ["a1", "a2"], Glow = 4, Mode = "sweep dot" },
            "cores" => new() { Type = "cores", X = 120, Y = 110, W = 240, H = 100, Sensor = "cpu.t", Colors = ["a1", "a2"], Gap = 4 },
            "icon" => new() { Type = "icon", X = 228, Y = 148, Size = 24, Glyph = "E950", Color = "a1" },
            "rect" => new() { Type = "rect", X = 140, Y = 100, W = 200, H = 120, Radius = 14, Color = "card", Stroke = "line" },
            "glow" => new() { Type = "glow", X = 140, Y = 60, W = 200, H = 200, Color = "a1/25" },
            "image" => await PickImageAsync(),
            _ => new() { Type = "text", X = 200, Y = 150, Text = T("Text"), Size = 18, Color = "text" },
        };
        if (w == null) return;
        draft.Widgets.Add(w);
        sel = draft.Widgets.Count - 1;
        Changed(true); RebuildProps(); commitTimer.Stop(); Commit(); CanvasHost.Focus();
    }

    async Task<Widget?> PickImageAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("Choose an image"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(T("Images")) { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } srcPath) return null;
        try
        {
            var dir = Path.Combine(Themes.UserDir, "assets");
            Directory.CreateDirectory(dir);
            var name = Path.GetFileName(srcPath);
            var dest = Path.Combine(dir, name);
            if (!string.Equals(Path.GetFullPath(srcPath), Path.GetFullPath(dest), StringComparison.Ordinal))
                File.Copy(srcPath, dest, true);
            using var img = SKBitmap.Decode(dest) ?? throw new InvalidDataException(T("Cannot read the image"));
            float scale = Math.Min(1, Math.Min(240f / img.Width, 160f / img.Height));
            return new Widget { Type = "image", Src = "assets/" + name, X = 120, Y = 80, W = (float)Math.Round(img.Width * scale), H = (float)Math.Round(img.Height * scale) };
        }
        catch (Exception e) { Toast(T("Could not add the image: ") + e.Message, true); return null; }
    }

    void MoveLayer(int d)
    {
        if (draft == null || sel < 0) return;
        int ni = sel + d;
        if (ni < 0 || ni >= draft.Widgets.Count) return;
        (draft.Widgets[sel], draft.Widgets[ni]) = (draft.Widgets[ni], draft.Widgets[sel]);
        sel = ni;
        Changed(true); commitTimer.Stop(); Commit();
    }

    void Duplicate()
    {
        if (draft == null || sel < 0) return;
        var copy = System.Text.Json.JsonSerializer.Deserialize<Widget>(System.Text.Json.JsonSerializer.Serialize(draft.Widgets[sel], Ember.Theme.Json), Ember.Theme.Json)!;
        copy.X += 8; copy.Y += 8; copy.Locked = null;
        if (copy.Name != null) copy.Name = L.F("{0} copy", copy.Name);
        draft.Widgets.Insert(sel + 1, copy);
        sel++;
        Changed(true); RebuildProps(); commitTimer.Stop(); Commit();
    }

    void DeleteSel()
    {
        if (draft == null || sel < 0) return;
        draft.Widgets.RemoveAt(sel);
        sel = -1;
        Changed(true); RebuildProps(); commitTimer.Stop(); Commit();
    }

    void SyncXYWH()
    {
        if (draft == null || sel < 0) return;
        fieldsQuiet = true;
        var w = draft.Widgets[sel];
        if (fx != null) fx.Text = w.X.ToString("0.#", CultureInfo.InvariantCulture);
        if (fy != null) fy.Text = w.Y.ToString("0.#", CultureInfo.InvariantCulture);
        if (fw != null) fw.Text = w.W.ToString("0.#", CultureInfo.InvariantCulture);
        if (fh != null) fh.Text = w.H.ToString("0.#", CultureInfo.InvariantCulture);
        fieldsQuiet = false;
    }

    // ---------- full property panel ----------

    void RebuildProps()
    {
        Props.Children.Clear();
        fx = fy = fw = fh = null;
        if (draft == null) return;
        if (sel < 0 || sel >= draft.Widgets.Count) { ThemeProps(); return; }

        var w = draft.Widgets[sel];
        Props.Children.Add(new TextBlock { Text = T(TypeNames.GetValueOrDefault(w.Type, w.Type)), FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        PropTextRow(T("Layer name"), () => w.Name, v => { w.Name = string.IsNullOrWhiteSpace(v) ? null : v; RebuildLayers(); });

        Props.Children.Add(PropCaption(T("Position")));
        bool box = BoxTypes.Contains(w.Type);
        var pos = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*"), RowDefinitions = new RowDefinitions("Auto,6,Auto") };
        fx = PropNumField(pos, 0, 0, "X", w.X, v => w.X = v);
        fy = PropNumField(pos, 0, 2, "Y", w.Y, v => w.Y = v);
        if (box || w.Type == "text")
        {
            fw = PropNumField(pos, 2, 0, w.Type == "text" ? T("Max width") : T("Width"), w.W, v => w.W = Math.Max(0, v));
            if (box) fh = PropNumField(pos, 2, 2, T("Height"), w.H, v => w.H = Math.Max(0, v));
        }
        Props.Children.Add(pos);
        Props.Children.Add(Switch(T("Lock"), T("The mouse ignores it on the canvas"), w.Locked == true, v => { w.Locked = v ? true : null; Changed(true); }));

        switch (w.Type)
        {
            case "text":
                Props.Children.Add(PropCaption(T("Content")));
                var tb = PropTextRow(null, () => w.Text, v => w.Text = v, mono: true);
                Props.Children.Add(new TextBlock { Text = T("Put live values in braces: {cpu.temp:0}, {net.down:rate}, {time:HH:mm}, {date:dddd}"), Classes = { "sub" }, FontSize = 11 });
                var ins = Btn(T("Insert a value"), false, () => { });
                ins.Click += (_, _) => new SensorPickerFlyout(ins, false, s =>
                {
                    if (s == null) return;
                    string tok = "{" + s.Key + (DefaultFormat(s) is string f ? ":" + f : "") + "}";
                    var cur = tb.Text ?? "";
                    int at = Math.Clamp(tb.CaretIndex, 0, cur.Length);
                    tb.Text = cur.Insert(at, tok);
                    tb.CaretIndex = at + tok.Length;
                    if (w.Sensor == null && s.Unit.Length > 0 && !s.Key.StartsWith("time", StringComparison.Ordinal)) w.Sensor = s.Key;
                });
                Props.Children.Add(ins);
                FontRows(w);
                ColorRows(w, "text", T("Color"));
                PropSlider(T("Glow"), 0, 24, w.Glow ?? 0, v => w.Glow = v > 0 ? (float)v : null);
                PropSlider(T("Opacity"), 0.05, 1, w.Opacity ?? 1, v => w.Opacity = v < 0.999 ? (float)v : null, "0.00");
                Thresholds(w, T("Sensor for the color thresholds"));
                Flags(w, ("upper", T("Uppercase")), ("blink", T("Blink")), ("ellipsis", "Ellipsis"));
                break;

            case "icon":
                Props.Children.Add(PropCaption(T("Icon")));
                GlyphGrid(w);
                PropSlider(T("Size"), 8, 120, w.Size ?? 20, v => w.Size = (float)Math.Round(v));
                ColorRows(w, "a1", T("Color"));
                PropSlider(T("Glow"), 0, 24, w.Glow ?? 0, v => w.Glow = v > 0 ? (float)v : null);
                PropSlider(T("Opacity"), 0.05, 1, w.Opacity ?? 1, v => w.Opacity = v < 0.999 ? (float)v : null, "0.00");
                Thresholds(w, T("Sensor for the color thresholds"));
                break;

            case "rect":
                ColorRows(w, "card", T("Fill"), allowNone: true);
                PropSlider(T("Corner radius"), 0, 80, w.Radius ?? 0, v => w.Radius = v > 0 ? (float)Math.Round(v) : null);
                Props.Children.Add(PropCaption(T("Outline")));
                ColorButton(T("Outline color"), () => w.Stroke, v => w.Stroke = v, true);
                PropSlider(T("Outline width"), 0.5, 8, w.StrokeWidth ?? 1, v => w.StrokeWidth = Math.Abs(v - 1) > 0.01 ? (float)v : null, "0.0");
                Props.Children.Add(PropCaption(T("Shadow")));
                ColorButton(T("Shadow color"), () => w.Shadow, v => w.Shadow = v, true);
                PropSlider(T("Blur"), 0, 40, w.Glow ?? 0, v => w.Glow = v > 0 ? (float)Math.Round(v) : null);
                PropSlider(T("Opacity"), 0.05, 1, w.Opacity ?? 1, v => w.Opacity = v < 0.999 ? (float)v : null, "0.00");
                Flags(w, ("radial", T("Radial gradient")));
                break;

            case "glow":
                Props.Children.Add(PropCaption(T("Color")));
                ColorButton(T("Color"), () => w.Color, v => w.Color = v ?? "a1/30", false);
                PropSlider(T("Opacity"), 0.05, 1, w.Opacity ?? 1, v => w.Opacity = v < 0.999 ? (float)v : null, "0.00");
                break;

            case "image":
                Props.Children.Add(PropCaption(T("Image")));
                if (w.Src == "@art") Props.Children.Add(new TextBlock { Text = T("The cover of what Spotify is playing."), Classes = { "sub" } });
                else
                {
                    PropTextRow(T("File, relative to the themes folder"), () => w.Src, v => w.Src = v);
                    Props.Children.Add(Btn(T("Use the album cover"), false, () => { w.Src = "@art"; Changed(true); RebuildProps(); }));
                }
                PropSlider(T("Corner radius"), 0, 80, w.Radius ?? 0, v => w.Radius = v > 0 ? (float)Math.Round(v) : null);
                PropSlider(T("Opacity"), 0.05, 1, w.Opacity ?? 1, v => w.Opacity = v < 0.999 ? (float)v : null, "0.00");
                break;

            case "bar":
                DataRows(w, 100);
                ColorRows(w, "a1", T("Color"));
                ColorButton(T("Track"), () => w.Track, v => w.Track = v, true, "track");
                PropSlider(T("Corner radius"), 0, 40, w.Radius ?? Math.Min(w.W, w.H) / 2, v => w.Radius = (float)Math.Round(v, 1));
                PropSlider(T("Segments (0 = solid)"), 0, 60, w.Segments ?? 0, v => w.Segments = v >= 1 ? (int)v : null);
                PropSlider(T("Segment gap"), 0, 10, w.Gap ?? 2, v => w.Gap = (float)Math.Round(v, 1), "0.0");
                PropSlider(T("Glow"), 0, 24, w.Glow ?? 0, v => w.Glow = v > 0 ? (float)v : null);
                PropSlider(T("Smoothing (s)"), 0, 1.5, w.Smooth ?? 0.35, v => w.Smooth = (float)Math.Round(v, 2), "0.00");
                Thresholds(w, null);
                Flags(w, ("vertical", T("Vertical")));
                break;

            case "gauge":
                DataRows(w, 100);
                ColorRows(w, "a1", T("Color"));
                ColorButton(T("Track"), () => w.Track, v => w.Track = v, true, "track");
                Props.Children.Add(PropCaption(T("Shape")));
                PropSlider(T("Thickness"), 1, 40, w.Thickness ?? 10, v => w.Thickness = (float)Math.Round(v));
                PropSlider(T("Start angle"), -180, 360, w.Start ?? 135, v => w.Start = (float)Math.Round(v));
                PropSlider(T("Sweep"), 10, 360, w.Sweep ?? 270, v => w.Sweep = (float)Math.Round(v));
                PropSlider(T("Segments (0 = solid)"), 0, 60, w.Segments ?? 0, v => w.Segments = v >= 1 ? (int)v : null);
                PropSlider(T("Segment gap (°)"), 0, 12, w.Gap ?? 3, v => w.Gap = (float)Math.Round(v, 1), "0.0");
                PropSlider(T("Glow"), 0, 24, w.Glow ?? 0, v => w.Glow = v > 0 ? (float)v : null);
                PropSlider(T("Tick count"), 2, 60, w.Points ?? 10, v => w.Points = (int)v);
                PropSlider(T("Smoothing (s)"), 0, 1.5, w.Smooth ?? 0.35, v => w.Smooth = (float)Math.Round(v, 2), "0.00");
                Thresholds(w, null);
                Flags(w, ("dot", T("Dot at the tip")), ("flat", T("Flat ends")), ("ticks", T("Ticks")), ("alternate", T("Clock: fill, then empty")));
                break;

            case "graph":
                DataRows(w, 0, T("Max (0 = auto)"));
                ColorRows(w, "a1", T("Color"));
                ColorButton(T("Grid lines"), () => w.Track, v => w.Track = v, true, "track");
                PropSlider(T("Samples"), 10, Snapshot.HistoryLength, w.Points ?? 60, v => w.Points = (int)v);
                PropSlider(T("Line width"), 0.5, 6, w.Thickness ?? 2, v => w.Thickness = (float)Math.Round(v, 1), "0.0");
                PropSlider(T("Glow"), 0, 16, w.Glow ?? 0, v => w.Glow = v > 0 ? (float)v : null);
                Flags(w, ("sweep", T("Sweep like a scope")), ("dot", T("Glowing dot")), ("grid", T("Grid")), ("sharp", T("Sharp corners")), ("nofill", T("No fill")));
                break;

            case "cores":
                Props.Children.Add(PropCaption(T("Data")));
                PropTextRow(T("Sensor prefix (cpu.t = threads)"), () => w.Sensor, v => w.Sensor = v);
                ColorRows(w, "a1", T("Color (bottom up)"));
                ColorButton(T("Track"), () => w.Track, v => w.Track = v, true, "track");
                PropSlider(T("Gap"), 0, 20, w.Gap ?? 3, v => w.Gap = (float)Math.Round(v));
                PropSlider(T("Corner radius"), 0, 20, w.Radius ?? 3, v => w.Radius = (float)Math.Round(v));
                PropSlider(T("Smoothing (s)"), 0, 1.5, w.Smooth ?? 0.35, v => w.Smooth = (float)Math.Round(v, 2), "0.00");
                Flags(w, ("horizontal", T("Horizontal")));
                break;
        }

        var del = Btn(T("Delete layer"), false, DeleteSel);
        del.Margin = new Thickness(0, 14, 0, 6);
        Props.Children.Add(del);
    }

    static string? DefaultFormat(SensorInfo s) => s.Key switch
    {
        "time" => "HH:mm", "date" => "dddd, d MMMM",
        "claude.block.left" => "hmm", "spotify.pos" or "spotify.dur" => "mss",
        _ when s.Unit == "B/s" => "rate",
        _ when s.Unit == "$" => "usd",
        _ when s.Unit == "tok" => "tok",
        _ when s.Unit == "×" => "0.0",
        _ when s.Unit is "GB" or "V" or "A" => "0.0",
        _ when s.Unit.Length == 0 => null,
        _ => "0",
    };

    static Control PropCaption(string text) => new TextBlock { Text = text, Classes = { "head" }, Margin = new Thickness(0, 10, 0, 4) };

    TextBox PropNumField(Grid g, int row, int col, string label, float value, Action<float> set)
    {
        var sp = new StackPanel { Spacing = 2 };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = SubBrush });
        var tb = new TextBox { Text = value.ToString("0.#", CultureInfo.InvariantCulture) };
        tb.TextChanged += (_, _) =>
        {
            if (fieldsQuiet) return;
            if (float.TryParse((tb.Text ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) { set(v); Changed(); }
        };
        sp.Children.Add(tb);
        Grid.SetRow(sp, row);
        Grid.SetColumn(sp, col);
        g.Children.Add(sp);
        return tb;
    }

    TextBox PropTextRow(string? label, Func<string?> get, Action<string?> set, bool mono = false)
    {
        if (label != null) Props.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = SubBrush, Margin = new Thickness(0, 4, 0, 0) });
        var tb = new TextBox { Text = get() ?? "" };
        if (mono) tb.FontFamily = new FontFamily("JetBrains Mono, Liberation Mono, monospace");
        tb.TextChanged += (_, _) => { set(tb.Text); Changed(); UpdateEditorSub(); };
        Props.Children.Add(tb);
        return tb;
    }

    void PropSlider(string label, double min, double max, double value, Action<double> set, string fmt = "0")
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        g.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = SubBrush });
        var val = new TextBlock { Text = value.ToString(fmt, CultureInfo.InvariantCulture), FontSize = 12 };
        Grid.SetColumn(val, 1);
        g.Children.Add(val);
        Props.Children.Add(g);
        var s = new Slider { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max) };
        s.ValueChanged += (_, e) => { val.Text = e.NewValue.ToString(fmt, CultureInfo.InvariantCulture); set(e.NewValue); Changed(); };
        Props.Children.Add(s);
    }

    void FontRows(Widget w)
    {
        Props.Children.Add(PropCaption(T("Font")));
        fontNames ??= SKFontManager.Default.FontFamilies.Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var items = new List<(string, string)> { ("", L.F("Theme font ({0})", draft!.Font)) };
        items.AddRange(fontNames.Select(n => (n, n)));
        var cb = Combo(items, w.Font ?? "", v => { w.Font = v.Length == 0 ? null : v; Changed(); });
        cb.HorizontalAlignment = HorizontalAlignment.Stretch;
        Props.Children.Add(cb);
        PropSlider(T("Size"), 6, 160, w.Size ?? 16, v => w.Size = (float)Math.Round(v, 1), "0.#");
        Props.Children.Add(new TextBlock { Text = T("Weight"), FontSize = 12, Foreground = SubBrush });
        Props.Children.Add(Chips(new[] { (300, T("Light")), (400, T("Regular")), (600, T("Semibold")), (700, T("Bold")) }, w.Weight ?? 400, v => { w.Weight = v == 400 ? null : v; Changed(); }));
        Props.Children.Add(new TextBlock { Text = T("Width"), FontSize = 12, Foreground = SubBrush });
        Props.Children.Add(Chips(new[] { (3, T("Condensed")), (4, T("Semi-condensed")), (5, T("Normal")) }, w.Stretch ?? 5, v => { w.Stretch = v == 5 ? null : v; Changed(); }));
        Props.Children.Add(new TextBlock { Text = T("Alignment to X"), FontSize = 12, Foreground = SubBrush });
        Props.Children.Add(Chips(new[] { ("left", T("Left")), ("center", T("Center")), ("right", T("Right")) }, w.Align ?? "left", v => { w.Align = v == "left" ? null : v; Changed(); }));
        PropSlider(T("Letter spacing"), -2, 10, w.Spacing ?? 0, v => w.Spacing = Math.Abs(v) > 0.01 ? (float)Math.Round(v, 1) : null, "0.0");
    }

    void ColorRows(Widget w, string fallback, string title, bool allowNone = false)
    {
        Props.Children.Add(PropCaption(title));
        bool gradient = w.Colors is { Length: > 1 };
        var toggle = new CheckBox { Content = T("Gradient"), IsChecked = gradient };
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (toggle.IsChecked == true) { w.Colors = [w.Color ?? fallback, "a2"]; w.Color = null; }
            else { w.Color = w.Colors?.FirstOrDefault() ?? fallback; w.Colors = null; }
            Changed(); RebuildProps();
        };
        Props.Children.Add(toggle);
        if (!gradient)
        {
            ColorButton(T("Color"), () => w.Color, v => w.Color = v, allowNone, fallback);
            return;
        }
        for (int i = 0; i < w.Colors!.Length; i++)
        {
            int idx = i;
            ColorButton(L.F("Color {0}", i + 1), () => w.Colors[idx], v => { if (v != null) w.Colors[idx] = v; }, false);
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (w.Colors.Length < 4) row.Children.Add(Btn(T("Add a color"), false, () => { w.Colors = [.. w.Colors, w.Colors[^1]]; Changed(); RebuildProps(); }));
        if (w.Colors.Length > 2) row.Children.Add(Btn("−", false, () => { w.Colors = w.Colors[..^1]; Changed(); RebuildProps(); }, T("Remove the last one")));
        Props.Children.Add(row);
        if (w.Type is "rect" or "text" or "icon")
            PropSlider(T("Gradient angle (°)"), 0, 360, w.Angle ?? 90, v => w.Angle = (float)Math.Round(v));
    }

    void ColorButton(string label, Func<string?> get, Action<string?> set, bool allowNone, string? fallback = null)
    {
        var fill = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(6), BorderBrush = Br("#454545"), BorderThickness = new Thickness(1) };
        var text = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        void Refresh()
        {
            var spec = get();
            var c = Renderer.Resolve(draft!, spec ?? fallback, SKColors.Transparent);
            fill.Background = spec == null && fallback == null ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
            text.Text = spec ?? (fallback != null ? $"({fallback})" : T("none"));
            text.Foreground = spec == null ? DimBrush : TextBrush;
        }
        Refresh();
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        g.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = SubBrush, VerticalAlignment = VerticalAlignment.Center });
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { fill, text } };
        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        var b = new Border { Child = g, Padding = new Thickness(6, 4), CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        b.PointerEntered += (_, _) => b.Background = Br("#383838");
        b.PointerExited += (_, _) => b.Background = Brushes.Transparent;
        b.PointerPressed += (_, _) => new ColorPickerFlyout(b, draft!, get(), allowNone, v => { set(v); Refresh(); Changed(); });
        Props.Children.Add(b);
    }

    void DataRows(Widget w, double defMax, string? maxLabel = null)
    {
        Props.Children.Add(PropCaption(T("Data")));
        SensorButton(w);
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
        g.Children.Add(PropNullableField(0, T("Min"), w.Min ?? 0, v => w.Min = v == 0 ? null : v));
        var mx = PropNullableField(2, maxLabel ?? T("Max"), w.Max ?? defMax, v => w.Max = v == defMax && defMax != 0 ? null : v);
        g.Children.Add(mx);
        Props.Children.Add(g);
    }

    void Thresholds(Widget w, string? sensorLabel)
    {
        Props.Children.Add(PropCaption(T("Color thresholds")));
        if (sensorLabel != null) SensorButton(w, sensorLabel, true);
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
        g.Children.Add(PropNullableField(0, T("Warning from"), w.Warn, v => w.Warn = v, true));
        g.Children.Add(PropNullableField(2, T("Alarm from"), w.Crit, v => w.Crit = v, true));
        Props.Children.Add(g);
        Props.Children.Add(new TextBlock { Text = T("Uses the warn and crit colors from the palette. Leave empty for no threshold."), Classes = { "sub" }, FontSize = 11 });
    }

    Control PropNullableField(int col, string label, double? value, Action<double?> set, bool nullable = false)
    {
        var sp = new StackPanel { Spacing = 2 };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = SubBrush });
        var tb = new TextBox { Text = value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "" };
        tb.TextChanged += (_, _) =>
        {
            var t = (tb.Text ?? "").Trim().Replace(',', '.');
            if (t.Length == 0 && nullable) { set(null); Changed(); }
            else if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) { set(v); Changed(); }
        };
        sp.Children.Add(tb);
        Grid.SetColumn(sp, col);
        return sp;
    }

    void SensorButton(Widget w, string? label = null, bool allowNone = false)
    {
        var all = SensorCatalog.All.Concat(LinuxApp.Sensors.Raw);
        string Describe() => w.Sensor == null ? T("choose…") : all.FirstOrDefault(s => s.Key == w.Sensor) is { } i ? $"{T(i.Group)} {T(i.Label).ToLower(L.Culture)}" : w.Sensor;
        var main = new TextBlock { Text = Describe(), TextTrimming = TextTrimming.CharacterEllipsis };
        var key = new TextBlock { Text = w.Sensor ?? "", FontSize = 11.5, Foreground = DimBrush };
        var b = new Border
        {
            Child = new StackPanel { Children = { main, key } },
            Background = Br("#2B2B2B"), BorderBrush = Br("#454545"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6), Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.PointerPressed += (_, _) => new SensorPickerFlyout(b, allowNone, s => { w.Sensor = s?.Key; main.Text = Describe(); key.Text = w.Sensor ?? ""; Changed(); });
        Props.Children.Add(new TextBlock { Text = label ?? T("Sensor"), FontSize = 12, Foreground = SubBrush });
        Props.Children.Add(b);
    }

    void Flags(Widget w, params (string Flag, string Label)[] flags)
    {
        Props.Children.Add(PropCaption(T("Options")));
        var wp = new WrapPanel();
        foreach (var (flag, label) in flags)
        {
            var cb = new CheckBox { Content = label, IsChecked = w.Has(flag), Margin = new Thickness(0, 0, 10, 4) };
            var f = flag;
            cb.IsCheckedChanged += (_, _) => { SetFlag(w, f, cb.IsChecked == true); Changed(); };
            wp.Children.Add(cb);
        }
        Props.Children.Add(wp);
    }

    static void SetFlag(Widget w, string flag, bool on)
    {
        var set = (w.Mode ?? "").Split(' ', ',', StringSplitOptions.RemoveEmptyEntries).ToList();
        set.Remove(flag);
        if (on) set.Add(flag);
        w.Mode = set.Count == 0 ? null : string.Join(' ', set);
    }

    void GlyphGrid(Widget w)
    {
        var wp = new WrapPanel();
        foreach (var (glyph, name) in Glyphs)
        {
            var g = glyph;
            var previewTheme = new Theme { Bg = "#00000000", Widgets = { new Widget { Type = "icon", X = 4, Y = 4, Size = 18, Glyph = g, Color = "#FFFFFF" } } };
            using var sk = new SKBitmap(26, 26, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var r = new Renderer(previewTheme))
            using (var c = new SKCanvas(sk)) { c.Clear(SKColors.Transparent); r.Render(c, Snapshot.Empty, 0, 0); }
            var b = new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 4, 4),
                Cursor = new Cursor(StandardCursorType.Hand),
                Background = w.Glyph == glyph ? Br("#3A2E27") : Br("#2B2B2B"),
                BorderBrush = w.Glyph == glyph ? Br("#FFB88A") : Br("#454545"),
                BorderThickness = new Thickness(1),
                Child = new Image { Source = ToBitmap(sk), Width = 22, Height = 22 },
            };
            ToolTip.SetTip(b, T(name));
            b.PointerPressed += (_, _) => { w.Glyph = g; Changed(); RebuildProps(); };
            wp.Children.Add(b);
        }
        Props.Children.Add(wp);
        PropTextRow(T("Glyph code (Segoe Fluent Icons, hex)"), () => w.Glyph, v => w.Glyph = v, mono: true);
    }

    void ThemeProps()
    {
        var t = draft!;
        Props.Children.Add(new TextBlock { Text = T("Theme"), FontSize = 15, FontWeight = FontWeight.SemiBold });
        Props.Children.Add(new TextBlock { Text = T("Click something on the canvas to edit it."), Classes = { "sub" }, Margin = new Thickness(0, 0, 0, 6) });
        PropTextRow(T("Name"), () => t.Name, v => { t.Name = string.IsNullOrWhiteSpace(v) ? T("Untitled") : v; UpdateEditorSub(); });
        PropTextRow(T("Description"), () => t.Description, v => t.Description = string.IsNullOrWhiteSpace(v) ? null : v);

        Props.Children.Add(new TextBlock { Text = T("Theme font"), FontSize = 11, Foreground = SubBrush, Margin = new Thickness(0, 4, 0, 0) });
        fontNames ??= SKFontManager.Default.FontFamilies.Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var cb = Combo(fontNames.Select(n => (n, n)), t.Font, v => { t.Font = v; Changed(); });
        cb.HorizontalAlignment = HorizontalAlignment.Stretch;
        Props.Children.Add(cb);
        ColorButton(T("Background"), () => t.Bg, v => t.Bg = v ?? "#000000", false);

        Props.Children.Add(PropCaption(T("Accent presets")));
        var wp = new WrapPanel();
        foreach (var (name, a1, a2, a3) in Presets)
        {
            var b = new Border
            {
                Width = 64, Height = 28, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 6, 6),
                Cursor = new Cursor(StandardCursorType.Hand),
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(Color.Parse(a1), 0), new GradientStop(Color.Parse(a2), 1) }
                },
                Child = new TextBlock { Text = T(name), FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Br("#14100A"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            var (x1, x2, x3) = (a1, a2, a3);
            b.PointerPressed += (_, _) => { t.Palette["a1"] = x1; t.Palette["a2"] = x2; t.Palette["a3"] = x3; Changed(); RebuildProps(); };
            wp.Children.Add(b);
        }
        Props.Children.Add(wp);

        Props.Children.Add(PropCaption(T("Palette")));
        Props.Children.Add(new TextBlock { Text = T("Layers refer to these colors by name, like a1, or a1/30 for 30% opacity. Changing one here changes the whole theme."), Classes = { "sub" }, FontSize = 11 });
        foreach (var name in t.Palette.Keys.ToList())
        {
            var n = name;
            ColorButton(n, () => t.Palette.GetValueOrDefault(n), v => { if (v != null && v != n) t.Palette[n] = v; }, false);
        }
        var add = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        var nameBox = new TextBox { Watermark = T("Name of the new color"), FontFamily = new FontFamily("JetBrains Mono, Liberation Mono, monospace") };
        var addBtn = Btn(T("Add"), false, () =>
        {
            var n = (nameBox.Text ?? "").Trim();
            if (n.Length == 0 || n.StartsWith('#') || n.Contains('/') || t.Palette.ContainsKey(n)) { Toast(T("Pick a new name without # or /"), true); return; }
            t.Palette[n] = "#FFFFFF";
            Changed(); RebuildProps();
        });
        add.Children.Add(nameBox);
        Grid.SetColumn(addBtn, 2);
        add.Children.Add(addBtn);
        Props.Children.Add(add);
    }
}
