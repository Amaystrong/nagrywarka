using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Nagrywarka;

/// <summary>Oś czasu z dwoma uchwytami (początek / koniec) i znacznikiem odtwarzania.</summary>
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
        _canvas.Children.Add(_playhead);
        _canvas.Children.Add(_playheadKnob);
        _canvas.Children.Add(_startThumb);
        _canvas.Children.Add(_endThumb);
        Children.Add(_canvas);

        _startThumb.DragDelta += (_, e) =>
        {
            _start = Math.Clamp(_start + e.HorizontalChange / Scale, 0, _end - MinLength);
            Layout();
            RangeChanged?.Invoke();
            ScrubRequested?.Invoke(_start);
        };
        _endThumb.DragDelta += (_, e) =>
        {
            _end = Math.Clamp(_end + e.HorizontalChange / Scale, _start + MinLength, _duration);
            Layout();
            RangeChanged?.Invoke();
            ScrubRequested?.Invoke(_end);
        };
        // kliknięcie w dowolnym miejscu osi (poza uchwytami przycinania – mają pierwszeństwo) przenosi znacznik
        // i od razu zaczyna przeciąganie; ruch myszy przewija podgląd na żywo, puszczenie kończy
        _canvas.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is Thumb || IsInsideThumb(e.OriginalSource as DependencyObject)) return;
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

    public void SetStart(double t) { _start = Math.Clamp(t, 0, _end - MinLength); Layout(); RangeChanged?.Invoke(); }
    public void SetEnd(double t) { _end = Math.Clamp(t, _start + MinLength, _duration); Layout(); RangeChanged?.Invoke(); }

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

        Canvas.SetLeft(_playhead, X(_position) - 1); Canvas.SetTop(_playhead, 2);
        _playhead.Height = h - 4;
        Canvas.SetLeft(_playheadKnob, X(_position) - _playheadKnob.Width / 2); Canvas.SetTop(_playheadKnob, 0);
    }
}
