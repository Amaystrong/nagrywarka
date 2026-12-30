using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nagrywarka;

/// <summary>Czerwona ramka wokół nagrywanego obszaru. Przezroczysta dla myszy i niewidoczna na nagraniu.</summary>
public sealed class RegionBorderWindow : Window
{
    private const int Pad = 4;
    private readonly CaptureRegion _region;

    public RegionBorderWindow(CaptureRegion region)
    {
        _region = region;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0; Top = 0; Width = 100; Height = 100;
        Content = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(232, 17, 35)),
            StrokeThickness = 2,
            StrokeDashArray = new DoubleCollection { 3, 2 },
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            Native.ExcludeFromCapture(hwnd);
            Place();
        };
        Loaded += (_, _) => Place();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Place);
        // 1.9.0: nagrywane okno – ramka jedzie za oknem (co 100 ms), znika, gdy okno jest zminimalizowane
        if (region.IsWindow)
        {
            _follow = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Place(), Dispatcher);
            Closed += (_, _) => _follow.Stop();
        }
    }

    private readonly DispatcherTimer? _follow;
    private (int, int, int, int, bool) _last;

    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int x = _region.X, y = _region.Y, w = _region.Width, h = _region.Height;
        bool hide = false;
        if (_region.IsWindow)
        {
            var t = WindowTarget.Refresh(_region.Window);
            if (t == null || t.Minimized) hide = true;
            else { x = t.Client.Left; y = t.Client.Top; w = t.ClientWidth; h = t.ClientHeight; }
        }
        if (_last == (x, y, w, h, hide)) return;
        _last = (x, y, w, h, hide);
        if (hide) { Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, -30000, -30000, 10, 10, Native.SWP_NOACTIVATE); return; }
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x - Pad, y - Pad, w + 2 * Pad, h + 2 * Pad, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }
}

/// <summary>
/// Pasek nagrywania: [Start] [X] → odliczanie 2-1 → [● 00:12] [■ Stop] [Usuń].
/// Zawsze u góry na środku monitora; nie trafia do nagrania (SetWindowDisplayAffinity).
/// </summary>
public sealed class RecordingToolbar : Window
{
    private readonly CaptureRegion _region;
    private readonly StackPanel _panel;
    private readonly TextBlock _status;
    private readonly Button _stopBtn, _cancelBtn;
    private readonly Ellipse _dot;
    private readonly TextBlock _hint, _note;
    private AudioPanel? _audio;
    private WindowOcclusion.State _windowState = WindowOcclusion.State.Visible;
    private int _windowTicks;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Func<TimeSpan>? _elapsed;
    private int _ticks;
    private bool _counting, _countdownCancelled;

    /// <summary>true = zatrzymaj i zachowaj, false = odrzuć nagranie.</summary>
    public event Action<bool>? StopRequested;

    public RecordingToolbar(CaptureRegion region)
    {
        _region = region;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -10000; Top = -10000;

        _dot = new Ellipse { Width = 12, Height = 12, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x4B, 0x55)), Margin = new Thickness(6, 0, 8, 0), Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        _status = new TextBlock { Foreground = Brushes.White, FontSize = 15, FontFamily = new FontFamily("Segoe UI Semibold"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 0), MinWidth = 60, Text = $"{region.Width}×{region.Height}" };
        _stopBtn = MakeButton("", "Stop", Color.FromRgb(0xED, 0x42, 0x45));
        _cancelBtn = MakeButton("", null, Color.FromRgb(0x2A, 0x2B, 0x33));
        _cancelBtn.ToolTip = "Anuluj (Esc)";
        _stopBtn.Visibility = Visibility.Collapsed;

        _stopBtn.Click += (_, _) => StopRequested?.Invoke(true);
        _cancelBtn.Click += (_, _) =>
        {
            if (_counting) _countdownCancelled = true;
            else StopRequested?.Invoke(false);
        };

        // 2.1.1: nagrywanie okna – krótka wskazówka, gdy okno jest całkiem zasłonięte albo zminimalizowane
        _hint = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD2, 0x6E)), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380, Margin = new Thickness(6, 6, 6, 0), Visibility = Visibility.Collapsed };
        _note = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xC4, 0xFF)), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380, Margin = new Thickness(6, 6, 6, 0), Visibility = Visibility.Collapsed };
        _panel = new StackPanel { Orientation = Orientation.Horizontal };
        _panel.Children.Add(_dot);
        _panel.Children.Add(_status);
        _panel.Children.Add(_stopBtn);
        _panel.Children.Add(_cancelBtn);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(245, 0x1E, 0x1F, 0x25)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { _panel, _hint, _note } },
        };

        // Pasek nie bierze fokusu ani klawiszy (Esc ma trafić do gry, np. żeby zamknąć jej menu przed startem);
        // odliczanie / nagranie anuluje się tylko przyciskiem ✕ / 🗑.
        ShowActivated = false;
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(h, Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
            HwndSource.FromHwnd(h)?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (msg == 0x0021 /* WM_MOUSEACTIVATE */) { handled = true; return new IntPtr(3 /* MA_NOACTIVATE */); }
                return IntPtr.Zero;
            });
        };
        MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border or StackPanel or TextBlock) try { DragMove(); } catch { } };

        SourceInitialized += (_, _) => Native.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => Place();
        SizeChanged += (_, _) => Place(); // szerokość zmienia się (Start → odliczanie → nagrywanie) – zostaje na środku
        // 2.2.2: nie nachodzi na pasek nagrywania samego dźwięku (oba mogą działać naraz)
        OwnBars.Track(this);
        Action other = () => { if (IsVisible) Place(); };
        OwnBars.Changed += other;
        Closed += (_, _) => OwnBars.Changed -= other;
        _timer.Tick += (_, _) =>
        {
            UpdateTime();
            if (++_ticks % 5 == 0) KeepOnTop(); // kliknięcie paska zadań wynosi go ponad okna "topmost"
        };
    }

    private void KeepOnTop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    internal static Button MakeButton(string glyph, string? text, Color color)
    {
        var tpl = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border)) { Name = "Bd" };
        border.SetValue(Border.BackgroundProperty, new SolidColorBrush(color));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetValue(Border.PaddingProperty, text == null ? new Thickness(11, 8, 11, 8) : new Thickness(14, 7, 16, 7));
        border.SetValue(Border.MarginProperty, new Thickness(3, 0, 3, 0));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        tpl.VisualTree = border;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85, "Bd"));
        tpl.Triggers.Add(hover);

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock
        {
            Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["IconFont"], FontSize = 13,
            Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
        });
        if (text != null)
            panel.Children.Add(new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 0) });
        return new Button { Content = panel, Template = tpl, Cursor = Cursors.Hand, Focusable = false };
    }
    /// <summary>Ustawia pasek u góry, na środku obszaru roboczego monitora z nagrywanym obszarem.</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        int h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        // Wyśrodkowany względem nagrywanego obszaru – tak samo jak pasek „● Nagraj” (nad obszarem / pod nim / w środku u góry),
        // zawsze w obszarze roboczym monitora. Pasek nie trafia do nagrania, więc może leżeć nawet na nagrywanym obszarze.
        var m = _region.Monitor;
        var pos = RegionSelector.BarPosition(new Rect(_region.X, _region.Y, _region.Width, _region.Height), new Size(w, h),
            new Rect(new Point(m.WorkLeft, m.WorkTop), new Point(m.WorkRight, m.WorkBottom)), Math.Round(12 * dpi.DpiScaleY));
        pos = OwnBars.Avoid(pos, new Size(w, h), new Rect(new Point(m.WorkLeft, m.WorkTop), new Point(m.WorkRight, m.WorkBottom)),
            OwnBars.Taken(this), Math.Round(8 * dpi.DpiScaleY)) ?? pos;
        int x = (int)pos.X, y = (int)pos.Y;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    /// <summary>Przerywa odliczanie (np. przy wyjściu z programu).</summary>
    public void CancelCountdown() { if (_counting) _countdownCancelled = true; }

    /// <summary>Odliczanie 2-1; false = anulowano przyciskiem ✕ / Esc.</summary>
    public async Task<bool> CountdownAsync(int seconds)
    {
        _counting = true;
        _countdownCancelled = false;
        // duża cyfra na środku zaznaczenia (jak w Narzędziu Wycinanie); niewidoczna na nagraniu, przezroczysta dla myszy
        var big = new CountdownWindow(_region);
        big.Show();
        try
        {
            for (int i = seconds; i > 0; i--)
            {
                _status.Text = $"Start za {i}…";
                big.ShowNumber(i);
                for (int k = 0; k < 10; k++)
                {
                    await Task.Delay(100);
                    if (_countdownCancelled) return false;
                }
            }
        }
        finally
        {
            _counting = false;
            big.Close(); // znika przed startem nagrania
        }
        _status.Text = "Uruchamianie…";
        return true;
    }

    public void ShowRecording(Func<TimeSpan> elapsed)
    {
        _elapsed = elapsed;
        _dot.Visibility = Visibility.Visible;
        _stopBtn.Visibility = Visibility.Visible;
        _cancelBtn.ToolTip = "Odrzuć nagranie";
        _cancelBtn.Content = new TextBlock { Text = "🗑", Foreground = Brushes.White, FontSize = 14 };
        UpdateTime();
        _timer.Start();
        Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
    }

    public void ShowSaving(string text = "Zapisywanie nagrania…")
    {
        _timer.Stop();
        if (_audio != null) _audio.Visibility = Visibility.Collapsed;
        _note.Visibility = Visibility.Collapsed;
        _stopBtn.Visibility = Visibility.Collapsed;
        _cancelBtn.Visibility = Visibility.Collapsed;
        _dot.Visibility = Visibility.Collapsed;
        _status.Text = text;
    }

    /// <summary>2.2.0: wskaźniki dźwięku i „bez odsłuchu” – między czasem a Stop.</summary>
    public void AttachAudio(AudioPanel p)
    {
        _audio = p;
        _panel.Children.Insert(_panel.Children.IndexOf(_stopBtn), p);
        p.Note += t =>
        {
            _note.Text = t ?? "";
            _note.Visibility = t == null ? Visibility.Collapsed : Visibility.Visible;
            Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
        };
        Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
    }

    internal string? NoteText => _note.Visibility == Visibility.Visible ? _note.Text : null;

    /// <summary>Wskazówka pod czasem (null = schowana).</summary>
    public void SetHint(string? text)
    {
        _hint.Text = text ?? "";
        _hint.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal string? HintText => _hint.Visibility == Visibility.Visible ? _hint.Text : null;

    /// <summary>Co 0,6 s: czy nagrywane okno jest widoczne (wpis w logu przy każdej zmianie, bez tytułu okna).</summary>
    private void CheckWindow()
    {
        if (!_region.IsWindow || ++_windowTicks % 3 != 0) return;
        WindowOcclusion.State s;
        try { s = WindowOcclusion.Check(_region.Window); } catch { return; }
        if (s == WindowOcclusion.State.Gone || s == _windowState) return;
        // całkiem zasłonięte / odsłonięte – do logu tylko stan i nazwa procesu
        var proc = WindowTarget.Refresh(_region.Window)?.ProcessName ?? "?";
        Log.Write($"nagrywanie okna ({proc}): {_windowState} → {s} po {_elapsed?.Invoke().TotalSeconds:0.0} s");
        _windowState = s;
        SetHint(WindowOcclusion.Hint(s));
        Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
    }

    private void UpdateTime()
    {
        CheckWindow();
        _audio?.Update();
        if (_elapsed == null) return;
        var t = _elapsed();
        _status.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
        _dot.Opacity = t.Milliseconds < 500 ? 1 : 0.35;
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}

/// <summary>
/// Duża cyfra odliczania na środku zaznaczonego obszaru (przy bardzo małym obszarze – na środku monitora).
/// Przezroczysta dla myszy, nie zabiera fokusu i nie trafia do nagrania.
/// </summary>
public sealed class CountdownWindow : Window
{
    private readonly CaptureRegion _region;
    private readonly TextBlock _digit;
    private readonly Border _box;
    private readonly ScaleTransform _scale = new(1, 1);

    public CountdownWindow(CaptureRegion region)
    {
        _region = region;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -10000; Top = -10000; Width = 160; Height = 160;
        _digit = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 88, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -6, 0, 0),
        };
        _box = new Border
        {
            Width = 140, Height = 140, CornerRadius = new CornerRadius(28),
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1E, 0x1E, 0x1E)), // ~90% krycia – cyfra czytelna też na jasnym tle
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _scale,
            Child = _digit,
        };
        Content = _box;
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(h, Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            Native.ExcludeFromCapture(h);
            Place();
        };
    }

    private void Place()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Round(160 * dpi.DpiScaleX), hh = (int)Math.Round(160 * dpi.DpiScaleY);
        // za mały obszar – środek monitora
        bool small = _region.Width < w + 40 || _region.Height < hh + 40;
        var m = _region.Monitor;
        int cx = small ? m.Left + m.Width / 2 : _region.X + _region.Width / 2;
        int cy = small ? m.Top + m.Height / 2 : _region.Y + _region.Height / 2;
        Native.SetWindowPos(h, Native.HWND_TOPMOST, cx - w / 2, cy - hh / 2, w, hh, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    /// <summary>Nowa cyfra: lekkie „wskoczenie” (skala 1,25 → 1) i pojawienie się.</summary>
    public void ShowNumber(int n)
    {
        _digit.Text = n.ToString();
        var d = TimeSpan.FromMilliseconds(260);
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new System.Windows.Media.Animation.DoubleAnimation(1.25, 1, d) { EasingFunction = ease });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(1.25, 1, d) { EasingFunction = ease });
        _box.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.3, 1, d));
    }
}