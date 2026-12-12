using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SkiaSharp;

namespace Ember;

public partial class MainWindow : Window
{
    const int W = TuringProtocol.Width, H = TuringProtocol.Height;
    static readonly IBrush TextBrush = Br("#FFFFFF"), SubBrush = Br("#C5C5C5"), DimBrush = Br("#9A9A9A"),
        OkBrush = Br("#6CCB5F"), BadBrush = Br("#FF99A4"), EmberBrush = Br("#FFB88A");

    readonly DispatcherTimer timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    readonly WriteableBitmap screenBmp = new(new PixelSize(W, H), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
    readonly byte[] screenBuf = new byte[W * H * 4];
    int previewSeen = -1, tick;
    string page = "screen";
    bool closeConfirmed;
    DispatcherTimer? saveTimer, toastTimer;

    static string T(string en) => L.T(en);
    static IBrush Br(string hex) => new SolidColorBrush(Color.Parse(hex));

    public MainWindow()
    {
        InitializeComponent();
        ApplyTranslations();
        using (var logo = Icons.Logo(32)) Logo.Source = ToBitmap(logo);
        using (var icon = Icons.Logo(64))
        {
            using var data = icon.Encode(SKEncodedImageFormat.Png, 100);
            using var ms = new MemoryStream(data.ToArray());
            Icon = new WindowIcon(ms);
        }
        ScreenImage.Source = screenBmp;

        foreach (var (tab, name) in new[] { (NavScreen, "screen"), (NavThemes, "themes"), (NavEditor, "editor"), (NavSensors, "sensors"), (NavApps, "apps"), (NavSettings, "settings") })
            tab.IsCheckedChanged += (_, _) => { if (tab.IsChecked == true) Show(name); };

        InitScreenPage();
        InitEditor();
        SensorSearch.TextChanged += (_, _) => FilterSensors();
        timer.Tick += (_, _) => Tick();
        timer.Start();

        Closing += async (_, e) =>
        {
            if (EditorDirty && !closeConfirmed)
            {
                e.Cancel = true;
                if (await Confirm(T("Unsaved changes"), T("The theme in the editor has unsaved changes. Close the window and lose them?"), T("Discard"), T("Back to the editor")))
                {
                    closeConfirmed = true;
                    Close();
                }
                else NavEditor.IsChecked = true;
            }
        };
        Closed += (_, _) =>
        {
            timer.Stop();
            LinuxApp.Engine.PreviewWanted = false;
            LinuxApp.Engine.HoldTheme = false;
            AppWatch.Editing = null;
            StopLiveEdit();
            DisposeGallery();
            DisposeEditor();
        };
        KeyDown += (_, e) => { if (page == "editor") EditorKey(e); };
        Show("screen");
    }

    void ApplyTranslations()
    {
        NavScreen.Content = T("Screen");
        NavThemes.Content = T("Themes");
        NavEditor.Content = T("Editor");
        NavSensors.Content = T("Sensors");
        NavApps.Content = T("Apps");
        NavSettings.Content = T("Settings");
        LblTheme.Text = T("Theme");
        BrowseThemes.Content = T("All themes");
        LblBrightness.Text = T("Brightness");
        FlipSwitch.Content = T("Rotate 180°");
        SleepSwitch.Content = T("Sleep with the monitors");
        BlankSwitch.Content = T("Turn the screen off");
        TrafficSwitch.Content = T("Show traffic");
        LblSensors.Text = T("Sensors");
        LblAdd.Text = T("Add");
        LblLayers.Text = T("Layers");
        EditHint.Text = T("Drag to move. Arrows nudge 1 px, Shift+arrows 10 px. Hold Alt to stop snapping.");
        SensorSearch.Watermark = T("Search");
        LblCopyHint.Text = T("Click a row to copy its key.");
    }

    public void GoTo(string name) =>
        (name switch { "themes" => NavThemes, "editor" => NavEditor, "sensors" => NavSensors, "apps" => NavApps, "settings" => NavSettings, _ => NavScreen }).IsChecked = true;

    void Show(string name)
    {
        if (page == "editor" && name != "editor") StopLiveEdit();
        page = name;
        PageScreen.IsVisible = name == "screen";
        PageThemes.IsVisible = name == "themes";
        PageEditor.IsVisible = name == "editor";
        PageSensors.IsVisible = name == "sensors";
        PageApps.IsVisible = name == "apps";
        PageSettings.IsVisible = name == "settings";

        TopActions.Children.Clear();
        LinuxApp.Engine.PreviewWanted = name == "screen";
        LinuxApp.Engine.HoldTheme = name == "editor";
        PageTitle.Text = name switch { "themes" => T("Themes"), "editor" => T("Editor"), "sensors" => T("Sensors"), "apps" => T("Apps"), "settings" => T("Settings"), _ => T("Screen") };
        switch (name)
        {
            case "themes":
                TopActions.Children.Add(Btn(T("Import"), false, () => _ = ImportTheme()));
                TopActions.Children.Add(Btn(T("Open folder"), false, () => LinuxApp.OpenFolder(Themes.UserDir)));
                TopActions.Children.Add(Btn(T("New theme"), true, () => NewTheme()));
                BuildGallery();
                break;
            case "editor":
                ShowEditorActions();
                break;
            case "sensors":
                BuildSensors();
                break;
            case "apps":
                BuildApps();
                break;
            case "settings":
                BuildSettings();
                break;
        }
        if (name != "themes") DisposeGallery();
    }

    void Tick()
    {
        tick++;
        switch (page)
        {
            case "screen":
                if (LinuxApp.Engine.CopyPreview(screenBuf, ref previewSeen))
                    WriteBmp(screenBmp, screenBuf);
                break;
            case "themes":
                if (tick % 4 == 0) TickGallery();
                break;
            case "editor":
                TickEditor();
                break;
            case "sensors":
                if (tick % 30 == 0) UpdateSensors();
                break;
            case "apps":
                if (tick % 30 == 0) UpdateApps();
                break;
        }
        if (tick % 10 == 0) UpdateScreenStatus();
    }

    static void WriteBmp(WriteableBitmap bmp, byte[] buf)
    {
        using var fb = bmp.Lock();
        Marshal.Copy(buf, 0, fb.Address, buf.Length);
    }

    static void WriteBmp(WriteableBitmap bmp, SKBitmap sk)
    {
        using var fb = bmp.Lock();
        var span = sk.GetPixelSpan();
        Marshal.Copy(span.ToArray(), 0, fb.Address, span.Length);
    }

    public static Bitmap ToBitmap(SKBitmap sk)
    {
        var bmp = new WriteableBitmap(new PixelSize(sk.Width, sk.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        WriteBmp(bmp, sk);
        return bmp;
    }

    void SaveSoon()
    {
        if (saveTimer == null)
        {
            saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            saveTimer.Tick += (_, _) => { saveTimer.Stop(); LinuxApp.Cfg.Save(); };
        }
        saveTimer.Stop();
        saveTimer.Start();
    }

    // ---------- helpers ----------

    public Button Btn(string text, bool primary, Action click, string? tip = null)
    {
        var b = new Button { Content = text, Classes = { primary ? "primary" : "ghost" } };
        if (tip != null) ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    public CheckBox Switch(string title, string? sub, bool value, Action<bool> changed)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title });
        if (sub != null) sp.Children.Add(new TextBlock { Text = sub, Classes = { "sub" }, Margin = new Thickness(0, 2, 0, 0) });
        var cb = new CheckBox { Content = sp, IsChecked = value, Margin = new Thickness(0, 4, 0, 8) };
        cb.IsCheckedChanged += (_, _) => changed(cb.IsChecked == true);
        return cb;
    }

    public ComboBox Combo(IEnumerable<(string Value, string Label)> items, string selected, Action<string> changed)
    {
        var cb = new ComboBox();
        foreach (var (v, l) in items) cb.Items.Add(new ComboBoxItem { Content = l, Tag = v });
        cb.SelectedItem = cb.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == selected) ?? (cb.Items.Count > 0 ? cb.Items[0] : null);
        cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is ComboBoxItem i && i.Tag is string s) changed(s); };
        return cb;
    }

    public Border Chips<TV>(IEnumerable<(TV Value, string Label)> items, TV selected, Action<TV> changed)
    {
        var wp = new WrapPanel();
        string group = Guid.NewGuid().ToString();
        foreach (var (v, l) in items)
        {
            var rb = new RadioButton { Content = l, GroupName = group, IsChecked = EqualityComparer<TV>.Default.Equals(v, selected), Margin = new Thickness(4, 2) };
            var val = v;
            rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true) changed(val); };
            wp.Children.Add(rb);
        }
        return new Border { Child = wp, Background = Br("#2B2B2B"), BorderBrush = Br("#454545"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Left };
    }

    public void Toast(string text, bool bad = false)
    {
        ToastText.Text = text;
        ToastHost.Background = bad ? Br("#442726") : Br("#2C2C2C");
        ToastHost.IsVisible = true;
        toastTimer?.Stop();
        toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ToastHost.IsVisible = false; };
        toastTimer.Start();
    }

    public Task<bool> Confirm(string title, string text, string yes, string no)
    {
        var tcs = new TaskCompletionSource<bool>();
        ModalTitle.Text = title;
        ModalBody.Text = text;
        ModalYes.Content = yes;
        ModalNo.Content = no;
        void Done(bool v) { ModalHost.IsVisible = false; tcs.TrySetResult(v); }
        ModalYes.Click += (_, _) => Done(true);
        ModalNo.Click += (_, _) => Done(false);
        ModalHost.IsVisible = true;
        return tcs.Task;
    }

    // ---------- screen page ----------

    void InitScreenPage()
    {
        BrightSlider.Value = LinuxApp.Cfg.Brightness;
        BrightText.Text = $"{LinuxApp.Cfg.Brightness}%";
        BrightSlider.ValueChanged += (_, e) =>
        {
            LinuxApp.Cfg.Brightness = (int)Math.Round(e.NewValue);
            BrightText.Text = $"{LinuxApp.Cfg.Brightness}%";
            LinuxApp.Engine.Poke();
            SaveSoon();
        };
        FlipSwitch.IsChecked = LinuxApp.Cfg.Flip;
        FlipSwitch.IsCheckedChanged += (_, _) => { LinuxApp.Cfg.Flip = FlipSwitch.IsChecked == true; LinuxApp.Cfg.Save(); LinuxApp.Engine.Poke(); };
        SleepSwitch.IsChecked = LinuxApp.Cfg.SleepWithMonitors;
        SleepSwitch.IsCheckedChanged += (_, _) => { LinuxApp.Cfg.SleepWithMonitors = SleepSwitch.IsChecked == true; LinuxApp.Cfg.Save(); LinuxApp.Engine.Poke(); };
        TrafficSwitch.IsChecked = LinuxApp.Engine.ShowTraffic;
        TrafficSwitch.IsCheckedChanged += (_, _) => LinuxApp.Engine.ShowTraffic = TrafficSwitch.IsChecked == true;
        BlankSwitch.IsChecked = LinuxApp.Engine.Blank;
        BlankSwitch.IsCheckedChanged += (_, _) => LinuxApp.Engine.Blank = BlankSwitch.IsChecked == true;
        PrevTheme.Click += (_, _) => StepTheme(-1);
        NextTheme.Click += (_, _) => StepTheme(1);
        BrowseThemes.Click += (_, _) => NavThemes.IsChecked = true;
        UpdateThemeCard();
        UpdateScreenStatus();
    }

    void StepTheme(int d)
    {
        var list = LinuxApp.AllThemes;
        int i = list.FindIndex(t => t.Id == LinuxApp.Engine.Theme.Id);
        LinuxApp.SetTheme(list[((i < 0 ? 0 : i) + d + list.Count) % list.Count]);
        UpdateThemeCard();
    }

    void UpdateThemeCard()
    {
        ThemeName.Text = T(LinuxApp.Engine.Theme.Name);
        ThemeDesc.Text = LinuxApp.Engine.Theme.Description is { } d ? T(d) : "";
    }

    int lastStatusHash;

    void UpdateScreenStatus()
    {
        var e = LinuxApp.Engine;
        ConnText.Text = e.Status;
        ConnDot.Fill = e.Connected ? OkBrush : e.Searching ? DimBrush : BadBrush;
        FpsText.Text = L.F("{0:0} fps", e.Fps);
        BwText.Text = string.Format(L.Culture, "{0:0} KB/s ({1:0}%)", e.KBps, e.KBps * 1024 / FrameDiff.Bandwidth * 100);
        if (BlankSwitch.IsChecked != e.Blank) BlankSwitch.IsChecked = e.Blank;

        var s = LinuxApp.Sensors.Current;
        double cpuT = s.Get("cpu.temp");
        int hash = HashCode.Combine(double.IsNaN(cpuT), double.IsNaN(s.Get("gpu.temp")), s.Str("gpu.name"), L.Lang);
        if (hash == lastStatusHash) return;
        lastStatusHash = hash;
        SensorStatus.Children.Clear();
        StatusRow(T("CPU temperature"), !double.IsNaN(cpuT), double.IsNaN(cpuT) ? T("unavailable") : T("reading"));
        StatusRow(T("Graphics card"), !double.IsNaN(s.Get("gpu.temp")), s.Str("gpu.name") ?? T("none"));
    }

    void StatusRow(string label, bool ok, string value)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        g.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = ok ? OkBrush : BadBrush, VerticalAlignment = VerticalAlignment.Center });
        var l = new TextBlock { Text = label, Margin = new Thickness(11, 0, 0, 0) };
        Grid.SetColumn(l, 1);
        g.Children.Add(l);
        var v = new TextBlock { Text = value, Foreground = SubBrush, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(v, 2);
        g.Children.Add(v);
        SensorStatus.Children.Add(g);
    }

    // ---------- gallery ----------

    sealed class Thumb
    {
        public required Theme Theme;
        public required Renderer R;
        public byte[]? Last;
        public required SKBitmap Frame;
        public required WriteableBitmap Bmp;
        public required Border Bezel;
        public required Border State;
    }

    readonly List<Thumb> thumbs = new();

    void BuildGallery()
    {
        DisposeGallery();
        Gallery.Children.Clear();
        LinuxApp.AllThemes = Themes.LoadAll();
        var snap = SnapForPreview();
        foreach (var t in LinuxApp.AllThemes)
        {
            var frame = new SKBitmap(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
            var r = new Renderer(t);
            using (var c = new SKCanvas(frame)) r.Render(c, snap, 0, Clock.Now);
            var bmp = new WriteableBitmap(new PixelSize(W, H), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            WriteBmp(bmp, frame);
            Gallery.Children.Add(ThemeCard(t, r, frame, bmp));
        }
        MarkActive();
    }

    static Snapshot SnapForPreview() => LinuxApp.Sensors.Current.Seq > 1 ? LinuxApp.Sensors.Current : Snapshot.Demo(Clock.Now);

    void TickGallery()
    {
        var snap = SnapForPreview();
        double now = Clock.Now;
        foreach (var th in thumbs)
        {
            using (var c = new SKCanvas(th.Frame)) th.R.Render(c, snap, 0.133, now);
            var px = th.Frame.GetPixelSpan();
            if (th.Last != null && px.SequenceEqual(th.Last)) continue;
            th.Last ??= new byte[px.Length];
            px.CopyTo(th.Last);
            WriteBmp(th.Bmp, th.Frame);
        }
    }

    void DisposeGallery()
    {
        foreach (var t in thumbs) { t.R.Dispose(); t.Frame.Dispose(); }
        thumbs.Clear();
    }

    Control ThemeCard(Theme t, Renderer r, SKBitmap frame, WriteableBitmap bmp)
    {
        var img = new Image { Source = bmp, Width = 270, Height = 180, Stretch = Stretch.Fill };
        var shot = new Border { CornerRadius = new CornerRadius(4), Child = img, Background = Brushes.Black, Cursor = new Cursor(StandardCursorType.Hand), ClipToBounds = true };
        ToolTip.SetTip(shot, T("Show on the screen"));

        var state = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 3), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var head = new Grid { Margin = new Thickness(2, 10, 2, 0) };
        head.Children.Add(new TextBlock { Text = T(t.Name), FontWeight = FontWeight.SemiBold });
        head.Children.Add(state);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        actions.Children.Add(Btn(T("Edit"), false, () => OpenEditor(t)));
        actions.Children.Add(Btn("❐", false, () => DuplicateTheme(t), T("Duplicate")));
        if (!t.BuiltIn) actions.Children.Add(Btn("✕", false, () => _ = DeleteTheme(t), T("Delete")));

        var sp = new StackPanel();
        sp.Children.Add(shot);
        sp.Children.Add(head);
        sp.Children.Add(new TextBlock { Text = t.Description is { } d ? T(d) : T("Your theme"), Classes = { "sub" }, Margin = new Thickness(2, 4, 2, 0), Height = 34, TextTrimming = TextTrimming.WordEllipsis });
        sp.Children.Add(actions);

        var card = new Border { Classes = { "card" }, Padding = new Thickness(12), Margin = new Thickness(0, 0, 12, 12), Width = 296, Child = sp, BorderThickness = new Thickness(2) };
        void Use() { LinuxApp.SetTheme(t); MarkActive(); UpdateThemeCard(); Toast(L.F("{0} is on the screen", T(t.Name))); }
        shot.PointerPressed += (_, _) => Use();
        head.PointerPressed += (_, _) => Use();
        thumbs.Add(new Thumb { Theme = t, R = r, Frame = frame, Bmp = bmp, Bezel = card, State = state });
        return card;
    }

    void MarkActive()
    {
        foreach (var th in thumbs)
        {
            bool active = th.Theme.Id == LinuxApp.Engine.Theme.Id;
            th.Bezel.BorderBrush = active ? Br("#FFA066") : Br("#1C1C1C");
            th.State.Background = active ? Br("#FFA066") : th.Theme.BuiltIn ? Brushes.Transparent : Br("#3A3A3A");
            th.State.Child = new TextBlock { Text = active ? T("On the screen") : th.Theme.BuiltIn ? "" : T("Yours"), FontSize = 12, Foreground = active ? Brushes.Black : SubBrush };
        }
    }

    void DuplicateTheme(Theme t)
    {
        var copy = t.Clone();
        copy.Name = L.F("{0} copy", T(t.Name));
        copy.Id = Themes.NewId(copy.Name, LinuxApp.AllThemes);
        Themes.Save(copy);
        BuildGallery();
        Toast(L.F("Saved as {0}", copy.Name));
    }

    async Task DeleteTheme(Theme t)
    {
        if (!await Confirm(T("Delete this theme?"), L.F("{0} will be deleted from the themes folder.", t.Name), T("Delete"), T("Keep"))) return;
        Themes.Delete(t);
        if (LinuxApp.Engine.Theme.Id == t.Id) LinuxApp.SetTheme(Themes.LoadAll()[0]);
        BuildGallery();
        UpdateThemeCard();
    }

    async Task ImportTheme()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("Import theme"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(T("Ember theme")) { Patterns = ["*.json"] }],
        });
        if (files.Count == 0) return;
        try
        {
            var path = files[0].TryGetLocalPath();
            if (path == null) return;
            var t = Ember.Theme.Parse(File.ReadAllText(path));
            t.Id = Themes.NewId(t.Name, LinuxApp.AllThemes);
            Themes.Save(t);
            BuildGallery();
            Toast(L.F("Imported {0}", t.Name));
        }
        catch (Exception e) { Toast(T("Not an Ember theme: ") + e.Message, true); }
    }

    // ---------- sensors page ----------

    readonly List<(SensorInfo Info, TextBlock Value, Control Row)> sensorRows = new();
    readonly List<(StackPanel Panel, StackPanel Rows)> sensorGroups = new();

    void BuildSensors()
    {
        SensorList.Children.Clear();
        sensorRows.Clear();
        sensorGroups.Clear();
        var all = SensorCatalog.All.Concat(LinuxApp.Sensors.Raw).ToList();
        foreach (var group in all.GroupBy(x => x.Group))
        {
            var header = new TextBlock { Text = T(group.Key), Classes = { "head" }, Margin = new Thickness(2, 0, 0, 6) };
            var rows = new StackPanel();
            foreach (var info in group)
            {
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("320,*,160") };
                var b = new Border { Padding = new Thickness(12, 7), Child = g, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), CornerRadius = new CornerRadius(4) };
                b.PointerEntered += (_, _) => b.Background = Br("#0BFFFFFF");
                b.PointerExited += (_, _) => b.Background = Brushes.Transparent;
                var key = info.Key;
                b.PointerPressed += async (_, _) =>
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
                    {
                        await cb.SetTextAsync(key);
                        Toast(L.F("Copied {0}", key));
                    }
                };
                g.Children.Add(new TextBlock { Text = T(info.Label), TextTrimming = TextTrimming.CharacterEllipsis });
                var k = new TextBlock { Text = info.Key, FontSize = 12, Foreground = DimBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(k, 1);
                g.Children.Add(k);
                var v = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, Foreground = TextBrush };
                Grid.SetColumn(v, 2);
                g.Children.Add(v);
                rows.Children.Add(b);
                sensorRows.Add((info, v, b));
            }
            var panel = new StackPanel { Spacing = 6, Children = { header, new Border { Classes = { "card" }, Padding = new Thickness(4), Child = rows } } };
            SensorList.Children.Add(panel);
            sensorGroups.Add((panel, rows));
        }
        UpdateSensors();
        FilterSensors();
    }

    void UpdateSensors()
    {
        if (sensorRows.Count == 0) return;
        if (LinuxApp.Sensors.Raw.Length + SensorCatalog.All.Length != sensorRows.Count) { BuildSensors(); return; }
        var s = LinuxApp.Sensors.Current;
        var now = DateTime.Now;
        var cu = L.Culture;
        foreach (var (info, value, _) in sensorRows)
        {
            string text = info.Key switch
            {
                "time" => now.ToString("HH:mm", cu),
                "date" => now.ToString("dddd, d MMMM", cu),
                "time.sec" => now.Second.ToString(),
                "time.min" => now.Minute.ToString(),
                "time.hour" => (now.Hour % 12).ToString(),
                _ => s.Str(info.Key) ?? Fmt(s.Get(info.Key), info.Unit),
            };
            if (value.Text != text) value.Text = text;
        }
    }

    static string Fmt(double v, string unit)
    {
        if (double.IsNaN(v)) return "-";
        var cu = L.Culture;
        return unit switch
        {
            "B/s" => Renderer.Format(v, "rate"),
            "$" => Renderer.Format(v, "usd"),
            "tok" => Renderer.Format(v, "tok"),
            "MHz" => v.ToString("0", cu) + " MHz",
            "%" or "°C" or "W" or "RPM" => v.ToString(v < 10 ? "0.0" : "0", cu) + " " + unit,
            _ => v.ToString(Math.Abs(v) < 10 ? "0.00" : "0.0", cu) + (unit.Length > 0 ? " " + unit : ""),
        };
    }

    void FilterSensors()
    {
        var q = (SensorSearch.Text ?? "").Trim();
        foreach (var (info, _, row) in sensorRows)
            row.IsVisible = q.Length == 0 || T(info.Label).Contains(q, StringComparison.OrdinalIgnoreCase) || info.Key.Contains(q, StringComparison.OrdinalIgnoreCase) || T(info.Group).Contains(q, StringComparison.OrdinalIgnoreCase);
        foreach (var (panel, rows) in sensorGroups)
            panel.IsVisible = rows.Children.Any(c => c.IsVisible);
    }

    // ---------- settings page ----------

    StackPanel? section;

    void Section(string title, Panel? into = null)
    {
        into ??= SettingsPanel;
        section = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 18) };
        into.Children.Add(new TextBlock { Text = title, Classes = { "head" }, Margin = new Thickness(2, 0, 0, 6) });
        into.Children.Add(section);
    }

    void Row(string label, string? hint, Control control)
    {
        var g = new Grid { MinHeight = 38, ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
        left.Children.Add(new TextBlock { Text = label });
        if (hint != null) left.Children.Add(new TextBlock { Text = hint, Classes = { "sub" }, Margin = new Thickness(0, 2, 0, 0) });
        g.Children.Add(left);
        control.VerticalAlignment = VerticalAlignment.Center;
        if (control is ComboBox) control.Width = 260;
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        section!.Children.Add(new Border { Classes = { "card" }, Padding = new Thickness(16, 10), Child = g });
    }

    static CheckBox Toggle(bool value, Action<bool> changed)
    {
        var cb = new CheckBox { IsChecked = value };
        cb.IsCheckedChanged += (_, _) => changed(cb.IsChecked == true);
        return cb;
    }

    void BuildSettings()
    {
        SettingsPanel.Children.Clear();
        var cfg = LinuxApp.Cfg;

        Section(T("Screen"));
        var ports = new List<(string, string)> { ("auto", T("Automatic")) };
        var found = new LinuxTuringLcd().FindPorts();
        foreach (var p in LinuxTuringLcd.SerialPortNames()) ports.Add((p, found.Contains(p) ? L.F("{0} (Turing screen)", p) : p));
        Row(T("Port"), null, Combo(ports, cfg.Port, v => { cfg.Port = v; cfg.Save(); LinuxApp.Engine.Reconnect(); }));
        Row(T("Frame rate limit"), T("Small animations reach this. Large changes take longer, the USB link moves about 157 KB/s."),
            Chips(new[] { (15, "15"), (24, "24"), (30, "30"), (45, "45"), (60, "60") }, cfg.Fps, v => { cfg.Fps = v; cfg.Save(); }));
        Row(T("Intro when Ember starts"), T("Logo, version and link on the screen for a few seconds."), Toggle(cfg.Intro, v => { cfg.Intro = v; cfg.Save(); }));
        Row(T("Connection"), null, new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { Btn(T("Redraw"), false, () => { LinuxApp.Engine.Redraw(); Toast(T("Redrawing the screen")); }), Btn(T("Reconnect"), false, () => LinuxApp.Engine.Reconnect()) },
        });

        Section(T("Screen colors"));
        Control Tune(double min, double max, double value, double step, string fmt, Action<double> set)
        {
            var val = new TextBlock { Width = 48, TextAlignment = TextAlignment.Right, Foreground = SubBrush, VerticalAlignment = VerticalAlignment.Center, Text = value.ToString(fmt, L.Culture) };
            var s = new Slider { Minimum = min, Maximum = max, Value = value, Width = 220, SmallChange = step, LargeChange = step * 5, TickFrequency = step, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
            s.ValueChanged += (_, e) => { val.Text = e.NewValue.ToString(fmt, L.Culture); set(e.NewValue); LinuxApp.Engine.Poke(); SaveSoon(); };
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { s, val } };
        }
        Row(T("Color temperature"), T("Only changes the panel. Move it right if the screen looks blue."), Tune(-50, 50, cfg.ColorTemp, 1, "+0;-0;0", v => cfg.ColorTemp = (int)Math.Round(v)));
        Row(T("Gamma"), T("Above 1 darkens the midtones, below 1 lifts them."), Tune(0.6, 1.8, cfg.Gamma, 0.05, "0.00", v => cfg.Gamma = Math.Round(v, 2)));
        Row(T("Red"), null, Tune(50, 100, cfg.GainR, 1, "0'%'", v => cfg.GainR = (int)Math.Round(v)));
        Row(T("Green"), null, Tune(50, 100, cfg.GainG, 1, "0'%'", v => cfg.GainG = (int)Math.Round(v)));
        Row(T("Blue"), null, Tune(50, 100, cfg.GainB, 1, "0'%'", v => cfg.GainB = (int)Math.Round(v)));
        Row(T("Reset colors"), null, Btn(T("Reset"), false, () =>
        {
            cfg.ColorTemp = 0; cfg.Gamma = 1; cfg.GainR = cfg.GainG = cfg.GainB = 100;
            cfg.Save(); LinuxApp.Engine.Poke(); BuildSettings();
        }));

        Section(T("Sensors"));
        Row(T("Refresh"), null, Chips(new[] { (500, L.F("{0} s", 0.5)), (1000, "1 s"), (2000, "2 s") }, cfg.Interval, v => { cfg.Interval = v; cfg.Save(); }));
        var gpus = new List<(string, string)> { ("auto", T("Automatic (dedicated card)")) };
        foreach (var (id, name) in SensorCatalog.GpuChoices(LinuxApp.Sensors.Current)) gpus.Add((id, name));
        Row(T("Graphics card"), null, Combo(gpus, cfg.Gpu, v => { cfg.Gpu = v; cfg.Save(); }));
        var nets = new List<(string, string)> { ("auto", T("Automatic (busiest)")) };
        foreach (var n in LinuxSensors.NetworkNames()) nets.Add((n, n));
        Row(T("Network adapter"), null, Combo(nets, cfg.Net, v => { cfg.Net = v; cfg.Save(); }));

        Section(T("Startup"));
        Row(T("Start with desktop"), T("Creates ~/.config/autostart/ember.desktop"), Toggle(LinuxAutostart.Exists(), v =>
        {
            bool ok = v ? LinuxAutostart.Enable() : LinuxAutostart.Disable();
            if (ok) { LinuxApp.Cfg.Autostart = v; LinuxApp.Cfg.Save(); }
            Toast(ok ? (v ? "Autostart enabled" : "Autostart disabled") : "Could not update autostart", !ok);
        }));

        Section(T("Language"));
        Row(T("Interface and built-in themes"), null, Chips(new[] { ("en", "English"), ("pl", "Polski") }, L.Lang, v =>
        {
            cfg.Language = v; cfg.Save(); App.ApplyLanguage();
        }));

        Section(T("About"));
        Row(L.F("Ember {0}", AppPaths.Version), T("Made by cybvlsky for the Turing Smart Screen 3.5\" (revision A)."), new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { Btn("GitHub", false, () => LinuxApp.OpenUrl(AppPaths.RepoUrl)), Btn(T("Log"), false, () => LinuxApp.OpenFolder(AppPaths.StateDir)), Btn(T("Quit Ember"), false, LinuxApp.Quit) },
        });
    }

    // ---------- apps page ----------

    readonly List<(string Id, Image Preview, TextBlock Status)> appCards = new();

    void BuildApps()
    {
        AppsPanel.Children.Clear();
        appCards.Clear();
        var cfg = LinuxApp.Cfg;
        AppCard("claude", "Claude Code", T("Takes turns with the theme while Claude Code or the Claude app is open. Usage comes from Claude Code's logs on this PC, priced at API rates."),
            cfg.ClaudeApp, v => { cfg.ClaudeApp = v; cfg.Save(); LinuxApp.Engine.Poke(); UpdateApps(); });
        Row(T("Plan"), T("The month's usage is compared with its price."),
            Combo(ClaudeUsage.Plans.Select(p => (p.Id, $"{p.Name} (${p.Price:0})")), cfg.ClaudePlan, v => { cfg.ClaudePlan = v; cfg.Save(); }));
        AppCard("spotify", "Spotify", "Takes turns with the theme while music is playing via D-Bus MPRIS2.",
            cfg.SpotifyApp, v => { cfg.SpotifyApp = v; cfg.Save(); LinuxApp.Engine.Poke(); UpdateApps(); });

        Section(T("Switching"), AppsPanel);
        Row(T("Next screen shortcut"), "Bind a desktop shortcut to run: ember --next-screen", new TextBlock { Text = "ember --next-screen", FontFamily = new FontFamily("JetBrains Mono, monospace"), Foreground = SubBrush });
        Row(T("Switch on its own"), T("Off: app screens only come up with the shortcut."), Toggle(cfg.AutoRotate, v => { cfg.AutoRotate = v; cfg.Save(); }));
        Row(T("Theme"), T("How long the theme stays between app screens."),
            Chips(new[] { (10, "10 s"), (15, "15 s"), (30, "30 s"), (60, "60 s") }, cfg.ThemeSecs, v => { cfg.ThemeSecs = v; cfg.Save(); }));
        Row(T("Each app"), null, Chips(new[] { (5, "5 s"), (10, "10 s"), (15, "15 s"), (30, "30 s") }, cfg.AppSecs, v => { cfg.AppSecs = v; cfg.Save(); }));
        UpdateApps();
    }

    void AppCard(string id, string name, string hint, bool on, Action<bool> changed)
    {
        Section(name, AppsPanel);
        var img = new Image { Width = 240, Height = 160 };
        var status = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var right = new StackPanel { Margin = new Thickness(20, 2, 0, 0), Spacing = 6 };
        right.Children.Add(status);
        right.Children.Add(new TextBlock { Text = hint, Classes = { "sub" } });
        right.Children.Add(Switch(T("Show on the screen"), null, on, changed));
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        g.Children.Add(img);
        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        section!.Children.Add(new Border { Classes = { "card" }, Child = g });
        appCards.Add((id, img, status));
    }

    void UpdateApps()
    {
        var s = LinuxApp.Sensors.Current;
        foreach (var (id, img, status) in appCards)
        {
            bool live = s.Get(id + ".active") > 0;
            using (var bmp = Renderer.Still(Themes.Screen(id, LinuxApp.Engine.Theme), live ? s : Snapshot.Demo(100)))
                img.Source = ToBitmap(bmp);
            bool enabled = id == "claude" ? LinuxApp.Cfg.ClaudeApp : LinuxApp.Cfg.SpotifyApp;
            status.Text = !enabled ? T("Off. The preview shows sample data.")
                : !live ? (id == "claude" ? T("Not running") : T("Nothing playing"))
                : id == "claude" ? L.F("In use, {0} in this session", Renderer.Format(s.Get("claude.block.cost"), "usd"))
                : $"{s.Str("spotify.title")} - {s.Str("spotify.artist")}";
        }
    }
}
