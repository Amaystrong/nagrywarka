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
    private readonly Rectangle _track = new() { Fill = new SolidColorBrush(Color.FromRgb(60, 60, 60)), RadiusX = 3, RadiusY = 3 };
    private readonly Rectangle _selected = new() { Fill = new SolidColorBrush(Color.FromArgb(160, 0, 120, 215)) };
    private readonly Rectangle _playhead = new() { Fill = Brushes.White, Width = 2, IsHitTestVisible = false };
    private readonly Thumb _startThumb, _endThumb;

    private double _duration = 1, _start, _end = 1, _position;

    public event Action? RangeChanged;
    /// <summary>Użytkownik przeciąga uchwyt – argument to czas, który warto pokazać w podglądzie.</summary>
    public event Action<double>? ScrubRequested;
    public event Action<double>? SeekRequested;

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
        Height = 48;
        _startThumb = MakeThumb();
        _endThumb = MakeThumb();
        _canvas.Children.Add(_track);
        _canvas.Children.Add(_selected);
        _canvas.Children.Add(_playhead);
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
        _canvas.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is Thumb || IsInsideThumb(e.OriginalSource as DependencyObject)) return;
            var t = (e.GetPosition(_canvas).X - Pad) / Scale;
            SeekRequested?.Invoke(Math.Clamp(t, 0, _duration));
        };
        SizeChanged += (_, _) => Layout();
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
        b.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(255, 200, 0)));
        b.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        b.SetValue(Border.BorderBrushProperty, Brushes.Black);
        b.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        tpl.VisualTree = b;
        return new Thumb { Template = tpl, Width = 12, Height = 44, Cursor = Cursors.SizeWE };
    }

    private double Usable => Math.Max(1, ActualWidth - 2 * Pad);
    private double Scale => Usable / _duration;
    private double X(double t) => Pad + t / _duration * Usable;

    private void Layout()
    {
        if (ActualWidth <= 0) return;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        double trackTop = h / 2 - 10;

        Canvas.SetLeft(_track, Pad); Canvas.SetTop(_track, trackTop);
        _track.Width = Usable; _track.Height = 20;

        Canvas.SetLeft(_selected, X(_start)); Canvas.SetTop(_selected, trackTop);
        _selected.Width = Math.Max(0, X(_end) - X(_start)); _selected.Height = 20;

        Canvas.SetLeft(_startThumb, X(_start) - _startThumb.Width / 2); Canvas.SetTop(_startThumb, h / 2 - _startThumb.Height / 2);
        Canvas.SetLeft(_endThumb, X(_end) - _endThumb.Width / 2); Canvas.SetTop(_endThumb, h / 2 - _endThumb.Height / 2);

        Canvas.SetLeft(_playhead, X(_position) - 1); Canvas.SetTop(_playhead, 0);
        _playhead.Height = h;
    }
}
