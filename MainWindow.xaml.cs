using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Media.Control;

namespace DynamicIsland;

public record ClipItem(string Text)
{
    public string Line => Text.ReplaceLineEndings(" ").Trim();
}

public partial class MainWindow : Window
{
    static readonly CultureInfo Ci = CultureInfo.CurrentCulture;

    readonly Dictionary<FrameworkElement, (double W, double H, double R)> _sizes;
    FrameworkElement _current;

    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _expand = new() { Interval = TimeSpan.FromMilliseconds(120) };   // hover intent
    readonly DispatcherTimer _collapse = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer _trim = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer _fast = new() { Interval = TimeSpan.FromMilliseconds(250) }; // progress + lyrics, music view only
    IntPtr _hwnd;

    List<(TimeSpan At, string Text)> _lyrics = new();
    bool _lyricsSynced;
    int _lyricLine = -1;
    string _lyricsKey = "";

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "DynamicIsland";

    readonly SysStats _stats = new();
    readonly Queue<double> _cpuHist = new(), _ramHist = new(), _netHist = new();
    readonly ObservableCollection<ClipItem> _clips = new();
    DateTime _calMonth;

    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    GlobalSystemMediaTransportControlsSession? _session;
    string _title = "";
    bool _playing;

    public MainWindow()
    {
        InitializeComponent();
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;

        _sizes = new()
        {
            [PillView] = (220, 36, 18),
            [HomeView] = (720, 196, 28),
            [MusicView] = (720, 196, 28),
            [CalendarView] = (720, 270, 28),
            [MonitorView] = (720, 220, 28),
        };
        _current = PillView;
        ClipList.ItemsSource = _clips;
        SetMedia("Nada en reproducción", "", null, false);
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            StartupItem.IsChecked = run?.GetValue(RunName) != null;

        _tick.Tick += (_, _) => Tick();
        _fast.Tick += (_, _) => UpdateTimeline();
        _expand.Tick += (_, _) =>
        {
            _expand.Stop();
            if (_current != PillView) return;
            CaptureBackdrop();
            ShowView(HomeView);
        };
        _collapse.Tick += (_, _) => { _collapse.Stop(); ShowView(PillView); _trim.Start(); };
        _trim.Tick += (_, _) => { _trim.Stop(); if (_current == PillView) TrimMemory(); };
        _trim.Start();
        _tick.Start();
        Tick();
        _ = InitMediaAsync();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = _hwnd = new WindowInteropHelper(this).Handle;
        // WS_EX_TOOLWINDOW (hide from Alt+Tab) | WS_EX_NOACTIVATE (clicks don't steal focus from your app)
        Native.SetWindowLong(hwnd, -20, Native.GetWindowLong(hwnd, -20) | 0x80 | 0x08000000);
        HwndSource.FromHwnd(hwnd).AddHook(WndProc);
        Native.AddClipboardFormatListener(hwnd);
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        if (StartupItem.IsChecked) run.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else run.DeleteValue(RunName, false);
    }

    // ---------------- Views & animation ----------------

    void ShowView(FrameworkElement view)
    {
        _current = view;
        foreach (var v in _sizes.Keys) v.Visibility = v == view ? Visibility.Visible : Visibility.Collapsed;
        BlurLayer.Visibility = view == PillView ? Visibility.Collapsed : Visibility.Visible;
        if (view == PillView) Backdrop.Source = null; // let the snapshot be freed before the memory trim

        var (w, h, r) = _sizes[view];
        var dur = TimeSpan.FromMilliseconds(420);
        var ease = new BackEase { Amplitude = 0.2, EasingMode = EasingMode.EaseOut };
        Island.BeginAnimation(WidthProperty, new DoubleAnimation(w, dur) { EasingFunction = ease });
        Island.BeginAnimation(HeightProperty, new DoubleAnimation(h, dur) { EasingFunction = ease });
        Island.CornerRadius = new CornerRadius(r);
        view.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)));

        if (view == HomeView) RefreshHomeDate();
        if (view == CalendarView) { _calMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1); BuildCalendar(); }
        if (view == MusicView) { _lyricLine = -1; _fast.Start(); } else _fast.Stop();
        UpdateLive();
    }

    // While collapsed the island only redraws a clock, so hand idle pages back to Windows.
    // Task Manager's "Memory" column (private working set) drops to a few MB; pages fault back in on hover.
    static void TrimMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Native.EmptyWorkingSet(Process.GetCurrentProcess().Handle);
    }

    void Island_MouseEnter(object sender, MouseEventArgs e)
    {
        _collapse.Stop();
        if (_current != PillView) return;
        // Hide the pill from captures during the 120 ms hover delay, so the snapshot shows what is behind it.
        // Only for this instant: the rest of the time the island appears normally in your screenshots/recordings.
        Native.SetWindowDisplayAffinity(_hwnd, 0x11);
        _expand.Start();
    }

    void Island_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_expand.IsEnabled) { _expand.Stop(); Native.SetWindowDisplayAffinity(_hwnd, 0); }
        if (_current != PillView && Island.ContextMenu?.IsOpen != true) _collapse.Start();
    }

    // ponytail: static snapshot, refreshed on every expand; anything moving behind the open island won't update.
    void CaptureBackdrop()
    {
        Native.GetWindowRect(_hwnd, out var r);
        var dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        var pad = (int)Math.Round(40 * dpi); // matches Backdrop's extra 80x40 DIP in the XAML
        Backdrop.Source = Native.CaptureScreen(r.Left - pad, r.Top, r.Right - r.Left + 2 * pad, r.Bottom - r.Top + pad);
        Native.SetWindowDisplayAffinity(_hwnd, 0);
    }

    void OpenMusic(object sender, RoutedEventArgs e) => ShowView(MusicView);
    void OpenCalendar(object sender, RoutedEventArgs e) => ShowView(CalendarView);
    void OpenMonitor(object sender, RoutedEventArgs e) => ShowView(MonitorView);
    void Back_Click(object sender, RoutedEventArgs e) => ShowView(HomeView);
    void Exit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    // ---------------- Live data (1 s tick) ----------------

    void Tick()
    {
        _stats.Sample(_tick.Interval.TotalSeconds);
        Push(_cpuHist, _stats.Cpu);
        Push(_ramHist, _stats.Ram);
        Push(_netHist, _stats.Down);
        UpdateLive();
    }

    void UpdateLive()
    {
        var now = DateTime.Now;
        PillClock.Text = now.ToString("HH:mm");
        PillTitle.Text = _playing ? _title : now.ToString("ddd d MMM", Ci);

        if (_current == HomeView)
        {
            HomeClock.Text = now.ToString("HH:mm");
            TileCpu.Text = $"{_stats.Cpu:0}%";
            TileRam.Text = $"{_stats.Ram:0}%";
            TileCpuBar.RenderTransform = new ScaleTransform(_stats.Cpu / 100, 1);
            TileRamBar.RenderTransform = new ScaleTransform(_stats.Ram / 100, 1);
        }
        else if (_current == MonitorView)
        {
            MonCpu.Text = $"{_stats.Cpu:0}%";
            MonCpuSub.Text = $"{Environment.ProcessorCount} hilos";
            MonRam.Text = $"{_stats.Ram:0}%";
            MonRamSub.Text = $"{_stats.UsedGb:0.0} / {_stats.TotalGb:0.0} GB";
            MonDown.Text = "↓ " + SysStats.Rate(_stats.Down);
            MonUp.Text = "↑ " + SysStats.Rate(_stats.Up);
            CpuLine.Points = Spark(_cpuHist, 100);
            RamLine.Points = Spark(_ramHist, 100);
            NetLine.Points = Spark(_netHist, Math.Max(_netHist.Max(), 1024));
            UpdateProcesses();
        }
    }

    // Top 5 apps by RAM, summing all processes of the same app (e.g. every chrome.exe).
    // Uses the system snapshot only, so no per-process handles or access-denied errors.
    void UpdateProcesses()
    {
        var byApp = new Dictionary<string, long>();
        foreach (var p in Process.GetProcesses())
            using (p) byApp[p.ProcessName] = byApp.GetValueOrDefault(p.ProcessName) + p.WorkingSet64;

        var dim = (Brush)FindResource("Dim");
        ProcPanel.Children.Clear();
        foreach (var (name, bytes) in byApp.OrderByDescending(a => a.Value).Take(5))
        {
            var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
            var mb = new TextBlock { Text = $"{bytes / 1048576.0:0} MB", Foreground = dim, FontSize = 11 };
            DockPanel.SetDock(mb, Dock.Right);
            row.Children.Add(mb);
            row.Children.Add(new TextBlock { Text = name, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 6, 0) });
            ProcPanel.Children.Add(row);
        }
    }

    const int HistLen = 40;
    static void Push(Queue<double> q, double v) { q.Enqueue(v); if (q.Count > HistLen) q.Dequeue(); }

    static PointCollection Spark(Queue<double> q, double max, double w = 150, double h = 40)
    {
        var pts = new PointCollection(q.Count);
        int i = 0;
        foreach (var v in q) pts.Add(new Point(i++ * w / (HistLen - 1), h - Math.Min(v / max, 1) * h));
        return pts;
    }

    static string Cap(string s) => Ci.TextInfo.ToTitleCase(s);

    void RefreshHomeDate()
    {
        var today = DateTime.Today;
        TileWeekday.Text = Cap(today.ToString("ddd", Ci)).TrimEnd('.');
        TileDay.Text = today.Day.ToString();
        TileMonth.Text = Cap(today.ToString("MMMM", Ci));
    }

    // ---------------- Calendar ----------------

    void BuildCalendar()
    {
        var today = DateTime.Today;
        var fmt = Ci.DateTimeFormat;
        CalBigDay.Text = today.Day.ToString();
        CalWeekday.Text = Cap(today.ToString("dddd", Ci));
        CalMonthYear.Text = Cap(today.ToString("MMMM yyyy", Ci));
        CalTitle.Text = Cap(_calMonth.ToString("MMMM yyyy", Ci));

        var dim = (Brush)FindResource("Dim");
        CalDayNames.Children.Clear();
        for (int i = 0; i < 7; i++)
            CalDayNames.Children.Add(new TextBlock
            {
                Text = fmt.ShortestDayNames[((int)fmt.FirstDayOfWeek + i) % 7],
                Foreground = dim, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
            });

        var accent = (Brush)FindResource("Accent");
        var start = _calMonth.AddDays(-SysStats.MonthOffset(_calMonth, fmt.FirstDayOfWeek));
        CalDays.Children.Clear();
        for (int i = 0; i < 42; i++)
        {
            var d = start.AddDays(i);
            CalDays.Children.Add(new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
                Background = d == today ? accent : null,
                Child = new TextBlock
                {
                    Text = d.Day.ToString(), FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Opacity = d.Month == _calMonth.Month ? 1 : 0.3,
                },
            });
        }
    }

    void CalPrev_Click(object sender, RoutedEventArgs e) { _calMonth = _calMonth.AddMonths(-1); BuildCalendar(); }
    void CalNext_Click(object sender, RoutedEventArgs e) { _calMonth = _calMonth.AddMonths(1); BuildCalendar(); }

    // ---------------- Quick tools ----------------

    void Tool_Click(object sender, RoutedEventArgs e)
    {
        var target = (string)((FrameworkElement)sender).Tag;
        try
        {
            if (target == "lock") Native.LockWorkStation();
            else Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Win32Exception) { } // e.g. UAC prompt for Task Manager cancelled
        ShowView(PillView);
    }

    // ---------------- Clipboard history ----------------

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg != 0x031D) return IntPtr.Zero; // WM_CLIPBOARDUPDATE
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
        catch (System.Runtime.InteropServices.COMException) { } // clipboard locked by another app
        if (string.IsNullOrWhiteSpace(text)) return IntPtr.Zero;

        var old = _clips.FirstOrDefault(c => c.Text == text);
        if (old != null) _clips.Remove(old);
        _clips.Insert(0, new ClipItem(text));
        while (_clips.Count > 3) _clips.RemoveAt(3);
        ClipEmpty.Visibility = Visibility.Collapsed;
        return IntPtr.Zero;
    }

    void Clip_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText((string)((FrameworkElement)sender).Tag); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    // ---------------- Media (whatever Windows is playing: Spotify, browser, etc.) ----------------

    async Task InitMediaAsync()
    {
        try
        {
            _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _mgr.CurrentSessionChanged += (_, _) => Dispatcher.InvokeAsync(AttachSession);
            AttachSession();
        }
        catch (Exception) { } // media API missing (e.g. Windows N editions): island works without music
    }

    void AttachSession()
    {
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnMediaChanged;
            _session.PlaybackInfoChanged -= OnPlaybackChanged;
        }
        _session = _mgr?.GetCurrentSession();
        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnMediaChanged;
            _session.PlaybackInfoChanged += OnPlaybackChanged;
        }
        _ = RefreshMediaAsync();
    }

    void OnMediaChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => Dispatcher.InvokeAsync(RefreshMediaAsync);
    void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => Dispatcher.InvokeAsync(RefreshMediaAsync);

    async Task RefreshMediaAsync()
    {
        var s = _session;
        if (s == null) { SetMedia("Nada en reproducción", "", null, false); _ = LoadLyricsAsync("", ""); return; }
        try
        {
            var p = await s.TryGetMediaPropertiesAsync();
            var playing = s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var title = string.IsNullOrWhiteSpace(p.Title) ? "Sin título" : p.Title;
            SetMedia(title, p.Artist, await LoadArtAsync(p.Thumbnail), playing);
            _ = LoadLyricsAsync(p.Title ?? "", p.Artist ?? "");
        }
        catch (Exception) { } // session closed mid-read or undecodable art: keep last state
    }

    async Task LoadLyricsAsync(string title, string artist)
    {
        var key = title + "\n" + artist;
        if (key == _lyricsKey) return; // play/pause also fires here: same song, keep lyrics
        _lyricsKey = key;
        if (string.IsNullOrWhiteSpace(title)) { ShowLyrics(new(), false, ""); return; }

        ShowLyrics(new(), false, "Buscando letra…");
        var (lines, synced) = await Lyrics.FetchAsync(title, artist);
        if (key != _lyricsKey) return; // song changed while downloading
        ShowLyrics(lines, synced, lines.Count == 0 ? "Sin letra" : "");
    }

    void ShowLyrics(List<(TimeSpan At, string Text)> lines, bool synced, string status)
    {
        (_lyrics, _lyricsSynced, _lyricLine) = (lines, synced, -1);
        LyricsStatus.Text = status;
        LyricsPanel.Children.Clear();
        foreach (var (_, text) in lines)
            LyricsPanel.Children.Add(new TextBlock
            {
                Text = synced && text.Length == 0 ? "♪" : text,
                TextWrapping = TextWrapping.Wrap, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 3, 0, 3), Opacity = synced ? 0.35 : 0.8,
            });
        LyricsScroll.ScrollToTop();
    }

    void UpdateLyricLine(TimeSpan pos)
    {
        if (!_lyricsSynced || _lyrics.Count == 0) return;
        var idx = Lyrics.LineAt(_lyrics, pos);
        if (idx == _lyricLine) return;
        if (_lyricLine >= 0) LyricsPanel.Children[_lyricLine].Opacity = 0.35;
        _lyricLine = idx;
        if (idx < 0) { LyricsScroll.ScrollToTop(); return; }

        var line = (FrameworkElement)LyricsPanel.Children[idx];
        line.Opacity = 1;
        var y = line.TranslatePoint(new Point(), LyricsPanel).Y;
        LyricsScroll.ScrollToVerticalOffset(y - LyricsScroll.ViewportHeight / 2 + line.ActualHeight / 2);
    }

    static async Task<BitmapImage?> LoadArtAsync(global::Windows.Storage.Streams.IRandomAccessStreamReference? thumb)
    {
        if (thumb == null) return null;
        using var ras = await thumb.OpenReadAsync();
        using var stream = ras.AsStream();
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.DecodePixelWidth = 240; // decode small: big album art = big RAM
        img.StreamSource = stream;
        img.EndInit();
        img.Freeze();
        return img;
    }

    void SetMedia(string title, string artist, ImageSource? art, bool playing)
    {
        (_title, _playing) = (title, playing);
        Resources["MTitle"] = title;
        Resources["MArtist"] = artist;
        Resources["MArt"] = art == null
            ? new SolidColorBrush(Color.FromArgb(0x22, 255, 255, 255))
            : new ImageBrush(art) { Stretch = Stretch.UniformToFill };
        Resources["MPlay"] = playing ? "" : ""; // pause / play glyphs
        PillArt.Visibility = playing && art != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateLive();
    }

    void UpdateTimeline()
    {
        try
        {
            var t = _session?.GetTimelineProperties();
            var end = t == null ? TimeSpan.Zero : t.EndTime - t.StartTime;
            if (t == null || end <= TimeSpan.Zero)
            {
                PosText.Text = EndText.Text = "";
                PosBar.RenderTransform = new ScaleTransform(0, 1);
                return;
            }
            // Apps report position rarely; extrapolate while playing.
            var pos = t.Position;
            if (_playing && t.LastUpdatedTime.Year > 2000) pos += DateTimeOffset.Now - t.LastUpdatedTime;
            pos = pos < TimeSpan.Zero ? TimeSpan.Zero : pos > end ? end : pos;
            PosText.Text = Fmt(pos);
            EndText.Text = Fmt(end);
            PosBar.RenderTransform = new ScaleTransform(pos / end, 1);
            UpdateLyricLine(pos);
        }
        catch (Exception) { } // session vanished
    }

    static string Fmt(TimeSpan t) => t.ToString(t.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");

    async void Media(Func<GlobalSystemMediaTransportControlsSession, global::Windows.Foundation.IAsyncOperation<bool>> op)
    {
        try { if (_session is { } s) await op(s); }
        catch (Exception) { } // session vanished
    }

    void PlayPause_Click(object sender, RoutedEventArgs e) => Media(s => s.TryTogglePlayPauseAsync());
    void Next_Click(object sender, RoutedEventArgs e) => Media(s => s.TrySkipNextAsync());
    void Prev_Click(object sender, RoutedEventArgs e) => Media(s => s.TrySkipPreviousAsync());
}
