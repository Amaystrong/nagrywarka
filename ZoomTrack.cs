using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// 1.9.0: bloki płynnego przybliżenia pod osią czasu (jeden wiersz, wyrównany z TrimSlider).
/// Kliknięcie zaznacza, przeciągnięcie końca zmienia długość, przeciągnięcie środka przesuwa. Bloki nie nachodzą na siebie.
/// </summary>
public sealed class ZoomTrack : FrameworkElement
{
    private const double Pad = 8, Lane = 16, Edge = 7, MinLen = 1.0;

    public List<ZoomBlock> Items { get; set; } = new();
    public ZoomBlock? Selected { get; set; }
    private double _duration = 1;
    public double Duration { get => _duration; set { _duration = Math.Max(0.01, value); InvalidateVisual(); } }

    public event Action? BeforeChange;
    public event Action? Changed;
    public event Action<ZoomBlock?>? SelectRequested;

    private enum Drag { None, Start, End, Move }
    private Drag _drag;
    private ZoomBlock? _target;
    private double _downT, _origStart, _origEnd;
    private List<ZoomFocus>? _origFocus;

    public ZoomTrack() { Height = Lane + 6; }

    private double Usable => Math.Max(1, ActualWidth - 2 * Pad);
    private double X(double t) => Pad + t / _duration * Usable;
    private double T(double x) => Math.Clamp((x - Pad) / Usable * _duration, 0, _duration);
    private Rect BarRect(ZoomBlock b) => new(X(b.Start), 3, Math.Max(4, X(b.End) - X(b.Start)), Lane);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), null, new Rect(Pad, 3 + Lane / 2 - 1, Usable, 2), 1, 1);
        var label = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255));
        foreach (var b in Items)
        {
            var r = BarRect(b);
            bool sel = b == Selected;
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(sel ? (byte)235 : (byte)160, 0x58, 0x65, 0xF2)), sel ? new Pen(Brushes.White, 1.5) : null, r, 4, 4);
            var hb = new SolidColorBrush(Color.FromArgb(sel ? (byte)255 : (byte)170, 255, 255, 255));
            dc.DrawRoundedRectangle(hb, null, new Rect(r.Left, r.Top + 2, 3, r.Height - 4), 1, 1);
            dc.DrawRoundedRectangle(hb, null, new Rect(r.Right - 3, r.Top + 2, 3, r.Height - 4), 1, 1);
            var text = $"{b.Level.ToString("0.#", CultureInfo.CurrentCulture)}×" + (b.Focus.Count > 1 ? $" · {b.Focus.Count} klik." : "");
            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, label, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            if (ft.Width + 12 < r.Width) dc.DrawText(ft, new Point(r.Left + 6, r.Top + (r.Height - ft.Height) / 2));
        }
    }

    private (ZoomBlock? Block, Drag Kind) HitTest(Point p)
    {
        foreach (var b in Items.AsEnumerable().Reverse())
        {
            var r = BarRect(b);
            if (p.Y < r.Top - 2 || p.Y > r.Bottom + 2) continue;
            if (Math.Abs(p.X - r.Left) <= Edge) return (b, Drag.Start);
            if (Math.Abs(p.X - r.Right) <= Edge) return (b, Drag.End);
            if (p.X > r.Left && p.X < r.Right) return (b, Drag.Move);
        }
        return (null, Drag.None);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        HandleDown(e.GetPosition(this));
        if (_drag != Drag.None) CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_drag == Drag.None)
        {
            var (_, k) = HitTest(p);
            Cursor = k is Drag.Start or Drag.End ? Cursors.SizeWE : k == Drag.Move ? Cursors.SizeAll : Cursors.Arrow;
            return;
        }
        HandleMove(p);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        HandleUp();
        ReleaseMouseCapture();
    }

#if DEBUG
    internal void TestDown(double t, double y = 10) => HandleDown(new Point(X(t), y));
    internal void TestMove(double t) => HandleMove(new Point(X(t), 10));
    internal void TestUp() => HandleUp();
    internal double TestX(double t) => X(t);
    internal void TestSelectNone() => SelectRequested?.Invoke(null);
#endif

    private void HandleDown(Point p)
    {
        var (b, kind) = HitTest(p);
        if (b == null) { SelectRequested?.Invoke(null); return; }
        _target = b;
        SelectRequested?.Invoke(b);
        BeforeChange?.Invoke();
        _drag = kind;
        _downT = T(p.X);
        _origStart = b.Start;
        _origEnd = b.End;
        _origFocus = b.Focus.ToList();
    }

    private void HandleMove(Point p)
    {
        if (_drag == Drag.None || _target == null) return;
        double t = T(p.X);
        // sąsiedzi – bloki nie mogą na siebie nachodzić
        double lo = Items.Where(o => o != _target && o.End <= _origStart + 1e-6).Select(o => o.End).DefaultIfEmpty(0).Max();
        double hi = Items.Where(o => o != _target && o.Start >= _origEnd - 1e-6).Select(o => o.Start).DefaultIfEmpty(_duration).Min();
        switch (_drag)
        {
            case Drag.Start: _target.Start = Ranges.ClampLow(t, lo, _target.End - MinLen); break;
            case Drag.End: _target.End = Ranges.ClampHigh(t, _target.Start + MinLen, hi); break;
            case Drag.Move:
                double len = _origEnd - _origStart;
                double s = Math.Clamp(_origStart + (t - _downT), lo, Math.Max(lo, hi - len));
                double d = s - _origStart;
                _target.Start = s;
                _target.End = s + len;
                // punkty kliknięć jadą razem z blokiem
                _target.Focus = _origFocus!.Select(f => f with { T = f.T + d }).ToList();
                break;
        }
        InvalidateVisual();
        Changed?.Invoke();
    }

    private void HandleUp()
    {
        if (_drag == Drag.None) return;
        _drag = Drag.None;
        _target = null;
        Changed?.Invoke();
    }
}

/// <summary>
/// 1.9.0: ustawianie miejsca przybliżenia na podglądzie (gdy blok jest zaznaczony): jasny prostokąt = to, co będzie widać.
/// Przeciągnij, żeby przesunąć; kółko myszy = mocniej / słabiej.
/// </summary>
public sealed class ZoomLayer : FrameworkElement
{
    public Size VideoSize { get; set; } = new(1920, 1080);
    public Rect Frame { get; set; } = Rect.Empty;
    public ZoomBlock? Block { get; set; }
    public double Time { get; set; }
    public event Action? BeforeChange;
    public event Action? Changed;

    private Point? _down;
    private List<ZoomFocus>? _orig;

    public ZoomLayer() { Visibility = Visibility.Collapsed; Cursor = Cursors.SizeAll; }

    private double Scale => Math.Min(ActualWidth / VideoSize.Width, ActualHeight / VideoSize.Height);
    private Vector Offset => new((ActualWidth - VideoSize.Width * Scale) / 2, (ActualHeight - VideoSize.Height * Scale) / 2);
    private Rect FrameRect => Frame.IsEmpty ? new Rect(0, 0, VideoSize.Width, VideoSize.Height) : Frame;

    /// <summary>Prostokąt widoku zaznaczonego bloku (piksele źródła) – w chwili Time albo w pierwszym punkcie bloku.</summary>
    public Rect ViewRect()
    {
        if (Block == null) return Rect.Empty;
        var f = FrameRect;
        var path = new ZoomPath(new[] { Block }, f);
        double t = Time > Block.Start + ZoomPath.Ramp && Time < Block.End - ZoomPath.Ramp ? Time
            : Block.Focus.Count > 0 ? (Block.End - Block.Start > 2 * ZoomPath.Ramp ? Math.Clamp(Block.Focus[0].T, Block.Start + ZoomPath.Ramp, Block.End - ZoomPath.Ramp) : (Block.Start + Block.End) / 2) : (Block.Start + Block.End) / 2;
        var v = path.At(t);
        return new Rect(f.X + v.X, f.Y + v.Y, v.W, v.W * f.Height / f.Width);
    }

    public void Refresh() => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (Block == null || Scale <= 0) return;
        var r = ViewRect();
        var o = Offset; double s = Scale;
        var sr = new Rect(o.X + r.X * s, o.Y + r.Y * s, r.Width * s, r.Height * s);
        var full = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
        dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)), null, new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(sr)));
        dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(0x8C, 0x95, 0xFF)), 2), sr);
        var ft = new FormattedText($"Przybliżenie {Block.Level.ToString("0.#", CultureInfo.CurrentCulture)}× – przeciągnij, kółko myszy = siła",
            CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var lr = new Rect(sr.X, Math.Max(0, sr.Y - 22), ft.Width + 12, 20);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(220, 0x16, 0x17, 0x1C)), null, lr, 4, 4);
        dc.DrawText(ft, new Point(lr.X + 6, lr.Y + 2));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        HandleDown(e.GetPosition(this));
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_down != null) HandleMove(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
        HandleUp();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        StepLevel(e.Delta > 0 ? 0.25 : -0.25);
        e.Handled = true;
    }

    public void StepLevel(double d)
    {
        if (Block == null) return;
        BeforeChange?.Invoke();
        Block.Level = Math.Clamp(Math.Round((Block.Level + d) * 4) / 4, 1.25, 4);
        InvalidateVisual();
        Changed?.Invoke();
    }

#if DEBUG
    internal void TestDrag(Point from, Point to) { HandleDown(from); HandleMove(to); HandleUp(); }
    internal Point VideoToLayer(Point v) => new(Offset.X + v.X * Scale, Offset.Y + v.Y * Scale);
#endif

    private void HandleDown(Point p)
    {
        if (Block == null) return;
        BeforeChange?.Invoke();
        _down = p;
        _orig = Block.Focus.Count > 0 ? Block.Focus.ToList()
            : new List<ZoomFocus> { new((Block.Start + Block.End) / 2, FrameRect.X + FrameRect.Width / 2, FrameRect.Y + FrameRect.Height / 2) };
    }

    private void HandleMove(Point p)
    {
        if (Block == null || _down == null || _orig == null || Scale <= 0) return;
        var d = (p - _down.Value) / Scale;
        var f = FrameRect;
        Block.Focus = _orig.Select(o => o with { X = Math.Clamp(o.X + d.X, f.Left, f.Right), Y = Math.Clamp(o.Y + d.Y, f.Top, f.Bottom) }).ToList();
        InvalidateVisual();
        Changed?.Invoke();
    }

    private void HandleUp()
    {
        if (_down == null) return;
        _down = null;
        _orig = null;
        Changed?.Invoke();
    }
}
