using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Nagrywarka;

/// <summary>Oś czasu z dwoma uchwytami (początek / koniec), znacznikiem odtwarzania i (2.1.0) wyciętymi fragmentami.</summary>
public sealed class TrimSlider : Grid
{
    private const double Pad = 8;       // margines, żeby uchwyty nie wychodziły poza kontrolkę
    private const double MinLength = 0.3; // minimalna długość wyciętego fragmentu (s)

    private readonly Canvas _canvas = new() { Background = Brushes.Transparent, ClipToBounds = false };
    private readonly Rectangle _track = new() { Fill = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)), RadiusX = 7, RadiusY = 7 };
    private readonly Rectangle _selected = new() { Fill = new SolidColorBrush(Color.FromRgb(0x58, 0x65, 0xF2)), RadiusX = 7, RadiusY = 7 };
    private readonly Rectangle _playhead = new() { Fill = Brushes.White, Width = 2, RadiusX = 1, RadiusY = 1, IsHitTestVisible = false };
    // główka znacznika – widać, że da się go chwycić i przeciągnąć
    private readonly Rectangle _playheadKnob = new() { Fill = Brushes.White, Width = 10, Height = 8, RadiusX = 3, RadiusY = 3, IsHitTestVisible = false };
    private const double GrabZone = 6; // ± px wokół znacznika, w których kursor pokazuje „przeciągnij”
    private bool _dragging;
    private readonly Thumb _startThumb, _endThumb;

    private double _duration = 1, _start, _end = 1, _position;

    public event Action? RangeChanged;
    /// <summary>2.1.0: kliknięto ↺ (albo „Przywróć” w menu) na wyciętym fragmencie.</summary>
    public event Action<TimeRange>? CutRestoreRequested;
    /// <summary>Użytkownik przeciąga uchwyt – argument to czas, który warto pokazać w podglądzie.</summary>
    public event Action<double>? ScrubRequested;
    public event Action<double>? SeekRequested;
    /// <summary>Przeciąganie znacznika odtwarzania: start, kolejne pozycje (s), koniec.</summary>
    public event Action? PlayheadDragStarted;
    public event Action<double>? PlayheadDragged;
    public event Action? PlayheadDragEnded;
    public bool IsDraggingPlayhead => _dragging;

    public double Duration
    {
        get => _duration;
        set { _duration = Math.Max(0.01, value); _start = 0; _end = _duration; Layout(); }
    }
    public double Start => _start;
    public double End => _end;
    public double Position
    {
        get => _position;
        set { _position = Math.Clamp(value, 0, _duration); Layout(); }
    }

    public TrimSlider()
    {
        Height = 40;
        _startThumb = MakeThumb();
        _endThumb = MakeThumb();
        _canvas.Children.Add(_track);
        _canvas.Children.Add(_selected);
        _canvas.Children.Add(_cutLayer);
        _canvas.Children.Add(_pendingLine);
        _canvas.Children.Add(_playhead);
        _canvas.Children.Add(_playheadKnob);
        _canvas.Children.Add(_startThumb);
        _canvas.Children.Add(_endThumb);
        Children.Add(_canvas);

        _startThumb.DragDelta += (_, e) =>
        {
            _start = Ranges.ClampLow(_start + e.HorizontalChange / Scale, 0, _end - MinLength);
            Layout();
            RangeChanged?.Invoke();
            ScrubRequested?.Invoke(_start);
        };
        _endThumb.DragDelta += (_, e) =>
        {
            _end = Ranges.ClampHigh(_end + e.HorizontalChange / Scale, _start + MinLength, _duration);
            Layout();
            RangeChanged?.Invoke();
            ScrubRequested?.Invoke(_end);
        };
        // kliknięcie w dowolnym miejscu osi (poza uchwytami przycinania – mają pierwszeństwo) przenosi znacznik
        // i od razu zaczyna przeciąganie; ruch myszy przewija podgląd na żywo, puszczenie kończy
        _canvas.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is Thumb || IsInsideThumb(e.OriginalSource as DependencyObject) || IsInsideRestore(e.OriginalSource as DependencyObject)) return;
            _dragging = true;
            _canvas.CaptureMouse();
            _canvas.Cursor = Cursors.SizeWE;
            PlayheadDragStarted?.Invoke();
            DragTo(e.GetPosition(_canvas).X);
            e.Handled = true;
        };
        _canvas.MouseMove += (_, e) =>
        {
            double x = e.GetPosition(_canvas).X;
            if (_dragging) { DragTo(x); return; }
            if (e.OriginalSource is Thumb || IsInsideThumb(e.OriginalSource as DependencyObject)) return;
            _canvas.Cursor = Math.Abs(x - X(_position)) <= GrabZone ? Cursors.SizeWE : Cursors.Hand;
        };
        _canvas.MouseLeftButtonUp += (_, e) => { if (_dragging) { _canvas.ReleaseMouseCapture(); e.Handled = true; } };
        _canvas.LostMouseCapture += (_, _) =>
        {
            if (!_dragging) return;
            _dragging = false;
            _canvas.Cursor = null;
            PlayheadDragEnded?.Invoke();
        };
        SizeChanged += (_, _) => Layout();
    }

#if DEBUG
    // do testów bez prawdziwej myszy – te same zdarzenia, co przy przeciąganiu
    internal void TestDragThumb(bool end, double t)
    {
        var th = end ? _endThumb : _startThumb;
        double from = end ? _end : _start;
        th.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        int steps = 8;
        for (int k = 0; k < steps; k++)
            th.RaiseEvent(new DragDeltaEventArgs((t - from) * Scale / steps, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        th.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
    }
    internal void TestBeginPlayheadDrag() { _dragging = true; PlayheadDragStarted?.Invoke(); }
    internal void TestMovePlayhead(double t) => DragTo(X(t));
    internal void TestEndPlayheadDrag() { _dragging = false; PlayheadDragEnded?.Invoke(); }
    internal void TestRaiseSeek(double t) => SeekRequested?.Invoke(t);
    internal void TestDragPlayhead(double t)
    {
        _dragging = true;
        PlayheadDragStarted?.Invoke();
        for (int k = 1; k <= 8; k++) DragTo(X(_position + (t - _position) * k / 8.0));
        _dragging = false;
        PlayheadDragEnded?.Invoke();
    }
#endif

    private void DragTo(double x)
    {
        var t = Math.Clamp((x - Pad) / Scale, 0, _duration);
        Position = t;
        PlayheadDragged?.Invoke(t);
    }

    public void SetStart(double t) { _start = Ranges.ClampLow(t, 0, _end - MinLength); Layout(); RangeChanged?.Invoke(); }
    public void SetEnd(double t) { _end = Ranges.ClampHigh(t, _start + MinLength, _duration); Layout(); RangeChanged?.Invoke(); }

    // ---------- 2.1.0: wycięte fragmenty ----------

    private readonly Canvas _cutLayer = new() { IsHitTestVisible = true };
    private readonly Rectangle _pendingLine = new() { Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x5A, 0x5F)), Width = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private IReadOnlyList<TimeRange> _cuts = Array.Empty<TimeRange>();
    private double? _pendingCut;
    private readonly List<Button> _restoreButtons = new();

    /// <summary>Wycięte fragmenty (oś źródła) – czerwone paski na osi, każdy z przyciskiem ↺.</summary>
    public IReadOnlyList<TimeRange> Cuts
    {
        get => _cuts;
        set { _cuts = value.ToList(); BuildCuts(); Layout(); }
    }

    /// <summary>Zaznaczony początek wycięcia (czeka na drugie kliknięcie ✂).</summary>
    public double? PendingCut
    {
        get => _pendingCut;
        set { _pendingCut = value; Layout(); }
    }

    internal IReadOnlyList<Button> RestoreButtons => _restoreButtons;

    private static readonly Brush CutBrush = MakeCutBrush();

    private static Brush MakeCutBrush()
    {
        // ukośne paski: wyraźnie „tego nie będzie w filmie”, a pod spodem nadal widać oś
        var b = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(7, 7), SpreadMethod = GradientSpreadMethod.Repeat };
        var red = Color.FromRgb(0xE5, 0x48, 0x4D); var dark = Color.FromRgb(0x5A, 0x1E, 0x22);
        b.GradientStops.Add(new GradientStop(red, 0)); b.GradientStops.Add(new GradientStop(red, 0.5));
        b.GradientStops.Add(new GradientStop(dark, 0.5)); b.GradientStops.Add(new GradientStop(dark, 1));
        b.Freeze();
        return b;
    }

    private void BuildCuts()
    {
        _cutLayer.Children.Clear();
        _restoreButtons.Clear();
        foreach (var c in _cuts)
        {
            var cut = c;
            var tip = $"Wycięte {FmtT(c.Start)}–{FmtT(c.End)} ({c.Length.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture)} s) – tego nie będzie w filmie";
            var rect = new Rectangle { Fill = CutBrush, RadiusX = 3, RadiusY = 3, Opacity = 0.9, ToolTip = tip, Tag = c };
            var menu = new ContextMenu();
            var restoreItem = new MenuItem { Header = "Przywróć ten fragment" };
            restoreItem.Click += (_, _) => CutRestoreRequested?.Invoke(cut);
            menu.Items.Add(restoreItem);
            rect.ContextMenu = menu;
            _cutLayer.Children.Add(rect);
            var btn = MakeRestoreButton();
            btn.ToolTip = "Przywróć ten fragment (" + FmtT(c.Start) + "–" + FmtT(c.End) + ")";
            btn.Click += (_, _) => CutRestoreRequested?.Invoke(cut);
            btn.Tag = c;
            _restoreButtons.Add(btn);
            _cutLayer.Children.Add(btn);
        }
    }

    private static string FmtT(double t) => TimeSpan.FromSeconds(Math.Max(0, t)).ToString(t >= 3600 ? @"h\:mm\:ss\.f" : @"mm\:ss\.f");

    private static Button MakeRestoreButton()
    {
        var tpl = new ControlTemplate(typeof(Button));
        var b = new FrameworkElementFactory(typeof(Border));
        b.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1C)));
        b.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        b.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)));
        b.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));
        var t = new FrameworkElementFactory(typeof(TextBlock));
        t.SetValue(TextBlock.TextProperty, "↺");
        t.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        t.SetValue(TextBlock.FontSizeProperty, 11.0);
        t.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        t.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        t.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        t.SetValue(MarginProperty, new Thickness(0, -2, 0, 0));
        b.AppendChild(t);
        tpl.VisualTree = b;
        return new Button { Template = tpl, Width = 16, Height = 16, Cursor = Cursors.Hand, Focusable = false };
    }

    private bool IsInsideRestore(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is Button b && _restoreButtons.Contains(b)) return true;
            d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private void LayoutCuts(double h, double trackTop)
    {
        int bi = 0;
        foreach (var child in _cutLayer.Children)
        {
            if (child is Rectangle r && r.Tag is TimeRange c)
            {
                double x0 = X(Math.Clamp(c.Start, 0, _duration)), x1 = X(Math.Clamp(c.End, 0, _duration));
                Canvas.SetLeft(r, x0); Canvas.SetTop(r, trackTop - 2);
                r.Width = Math.Max(3, x1 - x0); r.Height = 18;
            }
            else if (child is Button b && b.Tag is TimeRange bc)
            {
                double xm = (X(Math.Clamp(bc.Start, 0, _duration)) + X(Math.Clamp(bc.End, 0, _duration))) / 2;
                Canvas.SetLeft(b, xm - b.Width / 2); Canvas.SetTop(b, h / 2 - b.Height / 2);
                bi++;
            }
        }
        if (_pendingCut is { } p)
        {
            _pendingLine.Visibility = Visibility.Visible;
            Canvas.SetLeft(_pendingLine, X(p) - 1); Canvas.SetTop(_pendingLine, 0);
            _pendingLine.Height = h;
        }
        else _pendingLine.Visibility = Visibility.Collapsed;
    }

    private bool IsInsideThumb(DependencyObject? d)
    {
        while (d != null)
        {
            if (d == _startThumb || d == _endThumb) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private static Thumb MakeThumb()
    {
        var tpl = new ControlTemplate(typeof(Thumb));
        var b = new FrameworkElementFactory(typeof(Border));
        b.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x9A, 0xA2, 0xFF)));
        b.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        b.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1C)));
        b.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
        // dwie pionowe kreski – „uchwyt”
        var grip = new FrameworkElementFactory(typeof(TextBlock));
        grip.SetValue(TextBlock.TextProperty, "‖");
        grip.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0x3B, 0x42, 0xA8)));
        grip.SetValue(TextBlock.FontSizeProperty, 11.0);
        grip.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        grip.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        b.AppendChild(grip);
        tpl.VisualTree = b;
        return new Thumb { Template = tpl, Width = 14, Height = 34, Cursor = Cursors.SizeWE };
    }

    private double Usable => Math.Max(1, ActualWidth - 2 * Pad);
    private double Scale => Usable / _duration;
    private double X(double t) => Pad + t / _duration * Usable;

    private void Layout()
    {
        if (ActualWidth <= 0) return;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        double trackTop = h / 2 - 7;

        Canvas.SetLeft(_track, Pad); Canvas.SetTop(_track, trackTop);
        _track.Width = Usable; _track.Height = 14;

        Canvas.SetLeft(_selected, X(_start)); Canvas.SetTop(_selected, trackTop);
        _selected.Width = Math.Max(0, X(_end) - X(_start)); _selected.Height = 14;

        Canvas.SetLeft(_startThumb, X(_start) - _startThumb.Width / 2); Canvas.SetTop(_startThumb, h / 2 - _startThumb.Height / 2);
        Canvas.SetLeft(_endThumb, X(_end) - _endThumb.Width / 2); Canvas.SetTop(_endThumb, h / 2 - _endThumb.Height / 2);

        LayoutCuts(h, trackTop);

        Canvas.SetLeft(_playhead, X(_position) - 1); Canvas.SetTop(_playhead, 2);
        _playhead.Height = h - 4;
        Canvas.SetLeft(_playheadKnob, X(_position) - _playheadKnob.Width / 2); Canvas.SetTop(_playheadKnob, 0);
    }
}
