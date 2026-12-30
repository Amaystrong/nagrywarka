using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nagrywarka;

/// <summary>
/// 1.8.1: mały pasek nagrywania samego dźwięku: [🎙 Dźwięk 00:12] [■ Stop] [🗑]. U góry na środku monitora z kursorem,
/// nie bierze fokusu, nie trafia do nagrań ekranu. Można go przesunąć myszą.
/// </summary>
public sealed class SoundBar : Window
{
    /// <summary>Tylko testy: pasek poza ekranem.</summary>
    internal static bool TestOffscreen;
    /// <summary>Do testów: zmyślony monitor (poza ekranem) zamiast tego pod kursorem.</summary>
    internal static MonitorInfo? TestMonitor;

    private readonly TextBlock _time;
    private readonly Ellipse _dot;
    private readonly Button _stopBtn, _cancelBtn;
    private readonly StackPanel _panel;
    private readonly TextBlock _note;
    private AudioPanel? _audio;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Func<TimeSpan> _elapsed;
    private readonly MonitorInfo _monitor;
    private bool _placed;

    /// <summary>true = zatrzymaj i zapisz, false = odrzuć.</summary>
    public event Action<bool>? StopRequested;

    public SoundBar(Func<TimeSpan> elapsed, string source)
    {
        _elapsed = elapsed;
        var all = MonitorInfo.GetAll();
        var p = System.Windows.Forms.Cursor.Position;
        _monitor = TestMonitor ?? all.FirstOrDefault(m => p.X >= m.Left && p.X < m.Right && p.Y >= m.Top && p.Y < m.Bottom) ?? all.First();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -30000; Top = -30000;

        _dot = new Ellipse { Width = 12, Height = 12, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x4B, 0x55)), Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var icon = new TextBlock { Text = "\uE720", FontFamily = (FontFamily)Application.Current.Resources["IconFont"], FontSize = 14, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        _time = new TextBlock { Foreground = Brushes.White, FontSize = 15, FontFamily = new FontFamily("Segoe UI Semibold"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), MinWidth = 48, Text = "00:00" };
        _stopBtn = RecordingToolbar.MakeButton("\ue71a", "Stop", Color.FromRgb(0xED, 0x42, 0x45));
        _stopBtn.ToolTip = "Zatrzymaj i skopiuj MP3 do schowka";
        _cancelBtn = RecordingToolbar.MakeButton("\ue711", null, Color.FromRgb(0x2A, 0x2B, 0x33));
        _cancelBtn.Content = new TextBlock { Text = "🗑", Foreground = Brushes.White, FontSize = 14 };
        _cancelBtn.ToolTip = "Odrzuć nagranie";
        _stopBtn.Click += (_, _) => StopRequested?.Invoke(true);
        _cancelBtn.Click += (_, _) => StopRequested?.Invoke(false);

        var panel = _panel = new StackPanel { Orientation = Orientation.Horizontal, ToolTip = "Nagrywanie dźwięku: " + source };
        _note = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xC4, 0xFF)), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380, Margin = new Thickness(6, 6, 6, 0), Visibility = Visibility.Collapsed };
        panel.Children.Add(_dot);
        panel.Children.Add(icon);
        panel.Children.Add(_time);
        panel.Children.Add(_stopBtn);
        panel.Children.Add(_cancelBtn);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(245, 0x1E, 0x1F, 0x25)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { panel, _note } },
        };

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(h, Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
            Native.ExcludeFromCapture(h);
            HwndSource.FromHwnd(h)?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (msg == 0x0021 /* WM_MOUSEACTIVATE */) { handled = true; return new IntPtr(3 /* MA_NOACTIVATE */); }
                return IntPtr.Zero;
            });
        };
        MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border or StackPanel or TextBlock) try { DragMove(); } catch { } };
        Loaded += (_, _) => Place();
        OwnBars.Track(this);
        _timer.Tick += (_, _) => UpdateTime();
        _timer.Start();
        UpdateTime();
    }

    private void Place()
    {
        if (_placed || TestOffscreen) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _placed = true; // potem zostaje tam, gdzie go przesunięto
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        int x = (_monitor.WorkLeft + _monitor.WorkRight - w) / 2;
        int y = _monitor.WorkTop + (int)Math.Round(12 * dpi.DpiScaleY);
        // 2.2.2: nie na pasku nagrywania obrazu (oba mogą działać naraz)
        int h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        var work = new Rect(new Point(_monitor.WorkLeft, _monitor.WorkTop), new Point(_monitor.WorkRight, _monitor.WorkBottom));
        if (OwnBars.Avoid(new Point(x, y), new Size(w, h), work, OwnBars.Taken(this), Math.Round(8 * dpi.DpiScaleY)) is { } q) { x = (int)q.X; y = (int)q.Y; }
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    /// <summary>2.2.0: wskaźniki dźwięku i „bez odsłuchu” – przed Stop.</summary>
    public void AttachAudio(AudioPanel p)
    {
        _audio = p;
        _panel.Children.Insert(_panel.Children.IndexOf(_stopBtn), p);
        p.Note += t => { _note.Text = t ?? ""; _note.Visibility = t == null ? Visibility.Collapsed : Visibility.Visible; };
    }

    internal string? NoteText => _note.Visibility == Visibility.Visible ? _note.Text : null;
    internal AudioPanel? TestAudio => _audio;

    public void ShowSaving()
    {
        _timer.Stop();
        if (_audio != null) _audio.Visibility = Visibility.Collapsed;
        _note.Visibility = Visibility.Collapsed;
        _stopBtn.Visibility = Visibility.Collapsed;
        _cancelBtn.Visibility = Visibility.Collapsed;
        _dot.Visibility = Visibility.Collapsed;
        _time.Text = "Zapisywanie MP3…";
    }

    private void UpdateTime()
    {
        _audio?.Update();
        var t = _elapsed();
        _time.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
        _dot.Opacity = t.Milliseconds < 500 ? 1 : 0.35;
    }

#if DEBUG
    internal Button TestStop => _stopBtn;
    internal Button TestCancel => _cancelBtn;
#endif

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
