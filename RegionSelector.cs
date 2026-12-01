using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace Nagrywarka;

/// <summary>
/// Przyciemniona nakładka na każdym monitorze, na której przeciąga się prostokąt – jak w Narzędziu Wycinanie.
/// Kliknięcie bez przeciągania = cały monitor. Esc / prawy przycisk = anuluj.
/// </summary>
public static class RegionSelector
{
    public static Task<CaptureRegion?> SelectAsync()
    {
        var tcs = new TaskCompletionSource<CaptureRegion?>();
        var windows = new List<OverlayWindow>();

        void Finish(CaptureRegion? region)
        {
            foreach (var w in windows) w.Close();
            windows.Clear();
            tcs.TrySetResult(region);
        }

        foreach (var monitor in MonitorInfo.GetAll())
        {
            var w = new OverlayWindow(monitor, Finish);
            windows.Add(w);
            w.Show();
        }
        // okno pod kursorem dostaje fokus (Esc)
        windows.LastOrDefault()?.Activate();
        return tcs.Task;
    }

    private sealed class OverlayWindow : Window
    {
        private readonly MonitorInfo _monitor;
        private readonly Action<CaptureRegion?> _finish;
        private readonly Path _dim;
        private readonly Rectangle _selection;
        private readonly Border _sizeLabel;
        private readonly TextBlock _sizeText;
        private Point? _start;
        private bool _done;

        public OverlayWindow(MonitorInfo monitor, Action<CaptureRegion?> finish)
        {
            _monitor = monitor;
            _finish = finish;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0; Top = 0; Width = 200; Height = 200;
            // alfa 1 zamiast 0 – inaczej kliknięcia "przelatywałyby" przez okno
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            Cursor = Cursors.Cross;

            _dim = new Path { Fill = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), IsHitTestVisible = false };
            _selection = new Rectangle
            {
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            _sizeText = new TextBlock { Foreground = Brushes.White, FontSize = 12 };
            _sizeLabel = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(200, 20, 20, 20)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Child = _sizeText,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            var hint = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 32, 32, 32)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 8, 14, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 24, 0, 0),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Foreground = Brushes.White,
                    FontSize = 14,
                    Text = "Przeciągnij, aby zaznaczyć obszar nagrania  ·  kliknij = cały ekran  ·  Esc = anuluj",
                },
            };

            var canvas = new Canvas { IsHitTestVisible = false };
            canvas.Children.Add(_dim);
            canvas.Children.Add(_selection);
            canvas.Children.Add(_sizeLabel);

            var root = new Grid();
            root.Children.Add(canvas);
            root.Children.Add(hint);
            Content = root;

            SourceInitialized += (_, _) => PlaceOnMonitor();
            Loaded += (_, _) => { PlaceOnMonitor(); UpdateDim(null); };
            DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceOnMonitor);
            SizeChanged += (_, _) => UpdateDim(CurrentRect());
            MouseLeftButtonDown += OnDown;
            MouseMove += OnMove;
            MouseLeftButtonUp += OnUp;
            MouseRightButtonUp += (_, _) => Cancel();
            PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Cancel(); };
        }

        private void PlaceOnMonitor()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height,
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        }

        private void Cancel()
        {
            if (_done) return;
            _done = true;
            _finish(null);
        }

        private void OnDown(object sender, MouseButtonEventArgs e)
        {
            _start = e.GetPosition(this);
            CaptureMouse();
            _selection.Visibility = Visibility.Visible;
            _sizeLabel.Visibility = Visibility.Visible;
            UpdateSelection(_start.Value);
        }

        private void OnMove(object sender, MouseEventArgs e)
        {
            if (_start == null) return;
            UpdateSelection(e.GetPosition(this));
        }

        private Point _current;

        private Rect? CurrentRect()
        {
            if (_start is not { } s) return null;
            var x1 = Math.Clamp(Math.Min(s.X, _current.X), 0, ActualWidth);
            var y1 = Math.Clamp(Math.Min(s.Y, _current.Y), 0, ActualHeight);
            var x2 = Math.Clamp(Math.Max(s.X, _current.X), 0, ActualWidth);
            var y2 = Math.Clamp(Math.Max(s.Y, _current.Y), 0, ActualHeight);
            return new Rect(x1, y1, x2 - x1, y2 - y1);
        }

        private void UpdateSelection(Point p)
        {
            _current = p;
            var r = CurrentRect()!.Value;
            Canvas.SetLeft(_selection, r.X);
            Canvas.SetTop(_selection, r.Y);
            _selection.Width = r.Width;
            _selection.Height = r.Height;
            var px = ToPixels(r);
            _sizeText.Text = $"{px.W} × {px.H}";
            Canvas.SetLeft(_sizeLabel, r.X);
            Canvas.SetTop(_sizeLabel, r.Y > 26 ? r.Y - 24 : r.Bottom + 4);
            UpdateDim(r);
        }

        private void UpdateDim(Rect? hole)
        {
            var full = new RectangleGeometry(new Rect(0, 0, Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1)));
            _dim.Data = hole is { } h
                ? new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(h))
                : full;
        }

        private (int X, int Y, int W, int H) ToPixels(Rect r)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int x = (int)Math.Round(r.X * dpi.DpiScaleX);
            int y = (int)Math.Round(r.Y * dpi.DpiScaleY);
            int w = (int)Math.Round(r.Width * dpi.DpiScaleX);
            int h = (int)Math.Round(r.Height * dpi.DpiScaleY);
            x = Math.Clamp(x, 0, _monitor.Width);
            y = Math.Clamp(y, 0, _monitor.Height);
            w = Math.Min(w, _monitor.Width - x);
            h = Math.Min(h, _monitor.Height - y);
            // wymiary parzyste – wymagane przez yuv420p
            return (x, y, w & ~1, h & ~1);
        }

        private void OnUp(object sender, MouseButtonEventArgs e)
        {
            if (_start == null || _done) return;
            _current = e.GetPosition(this);
            ReleaseMouseCapture();
            var rect = CurrentRect()!.Value;
            var px = ToPixels(rect);

            CaptureRegion region;
            if (px.W < 8 && px.H < 8)
            {
                // samo kliknięcie – cały monitor
                region = new CaptureRegion(_monitor, _monitor.Left, _monitor.Top, _monitor.Width & ~1, _monitor.Height & ~1);
            }
            else
            {
                if (px.W < 32 || px.H < 32)
                {
                    // za mały obszar – zaczynamy od nowa
                    _start = null;
                    _selection.Visibility = Visibility.Collapsed;
                    _sizeLabel.Visibility = Visibility.Collapsed;
                    UpdateDim(null);
                    return;
                }
                region = new CaptureRegion(_monitor, _monitor.Left + px.X, _monitor.Top + px.Y, px.W, px.H);
            }
            _done = true;
            _finish(region);
        }
    }
}
