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
    }

    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, _region.X - Pad, _region.Y - Pad,
            _region.Width + 2 * Pad, _region.Height + 2 * Pad, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }
}

/// <summary>
/// Pasek nad zaznaczeniem: [Start] [X] → odliczanie 3-2-1 → [● 00:12] [■ Stop] [Usuń].
/// Nie trafia do nagrania (SetWindowDisplayAffinity), więc może leżeć nawet na nagrywanym obszarze.
/// </summary>
public sealed class RecordingToolbar : Window
{
    private readonly CaptureRegion _region;
    private readonly StackPanel _panel;
    private readonly TextBlock _status;
    private readonly Button _startBtn, _stopBtn, _cancelBtn;
    private readonly Ellipse _dot;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Func<TimeSpan>? _elapsed;
    private TaskCompletionSource<bool>? _startTcs;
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
        _startBtn = MakeButton("", "Start", Color.FromRgb(0x58, 0x65, 0xF2));
        _stopBtn = MakeButton("", "Stop", Color.FromRgb(0xED, 0x42, 0x45));
        _cancelBtn = MakeButton("", null, Color.FromRgb(0x2A, 0x2B, 0x33));
        _cancelBtn.ToolTip = "Anuluj (Esc)";
        _stopBtn.Visibility = Visibility.Collapsed;

        _startBtn.Click += (_, _) => _startTcs?.TrySetResult(true);
        _stopBtn.Click += (_, _) => StopRequested?.Invoke(true);
        _cancelBtn.Click += (_, _) =>
        {
            if (_startTcs is { Task.IsCompleted: false }) _startTcs.TrySetResult(false);
            else if (_counting) _countdownCancelled = true;
            else StopRequested?.Invoke(false);
        };

        _panel = new StackPanel { Orientation = Orientation.Horizontal };
        _panel.Children.Add(_dot);
        _panel.Children.Add(_status);
        _panel.Children.Add(_startBtn);
        _panel.Children.Add(_stopBtn);
        _panel.Children.Add(_cancelBtn);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(245, 0x1E, 0x1F, 0x25)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)),
            BorderThickness = new Thickness(1),
            Child = _panel,
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) _cancelBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (e.Key == Key.Enter && _startTcs is { Task.IsCompleted: false }) _startTcs.TrySetResult(true);
        };
        MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border or StackPanel or TextBlock) try { DragMove(); } catch { } };

        SourceInitialized += (_, _) => Native.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => Place();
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

    private static Button MakeButton(string glyph, string? text, Color color)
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
    /// <summary>Ustawia pasek nad zaznaczeniem (albo pod nim / w środku, gdy brak miejsca).</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        int h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        // Obszar roboczy monitora (bez paska zadań) – żeby Stop nie chował się pod paskiem.
        var m = _region.Monitor;
        int left = m.WorkLeft + 8, top = m.WorkTop + 8, right = m.WorkRight - 8, bottom = m.WorkBottom - 8;
        int x = Math.Clamp(_region.X + (_region.Width - w) / 2, left, Math.Max(left, right - w));
        int y = _region.Y - h - 14;
        if (y < top) y = _region.Bottom + 14;
        if (y + h > bottom) y = Math.Max(top, _region.Y + 14); // w środku – i tak nie widać go na nagraniu
        if (y + h > bottom) y = bottom - h;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
    }

    /// <summary>Czeka na kliknięcie Start (true) albo anulowanie (false).</summary>
    public Task<bool> WaitForStartAsync()
    {
        _startTcs = new TaskCompletionSource<bool>();
        Activate();
        return _startTcs.Task;
    }

    /// <summary>Odliczanie 3-2-1; false = anulowano przyciskiem ✕ / Esc.</summary>
    public async Task<bool> CountdownAsync(int seconds)
    {
        _startBtn.Visibility = Visibility.Collapsed;
        _counting = true;
        _countdownCancelled = false;
        try
        {
            for (int i = seconds; i > 0; i--)
            {
                _status.Text = $"Start za {i}…";
                for (int k = 0; k < 10; k++)
                {
                    await Task.Delay(100);
                    if (_countdownCancelled) return false;
                }
            }
        }
        finally { _counting = false; }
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

    public void ShowSaving()
    {
        _timer.Stop();
        _stopBtn.Visibility = Visibility.Collapsed;
        _cancelBtn.Visibility = Visibility.Collapsed;
        _dot.Visibility = Visibility.Collapsed;
        _status.Text = "Zapisywanie nagrania…";
    }

    private void UpdateTime()
    {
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
