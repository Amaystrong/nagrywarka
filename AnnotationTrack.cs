using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// Czasy widoczności rysunków pod osią czasu: każdy rysunek to kolorowy pasek (osobny wiersz) z uchwytami
/// początku i końca. Kliknięcie zaznacza, przeciągnięcie uchwytu zmienia czas, przeciągnięcie środka przesuwa.
/// Wyrównany z TrimSlider (ten sam margines).
/// </summary>
public sealed class AnnotationTrack : FrameworkElement
{
    private const double Pad = 8;       // jak w TrimSlider
    private const double Lane = 14, Gap = 4, Edge = 7, MinLen = 0.2;

    public List<Annotation> Items { get; set; } = new();
    public Annotation? Selected { get; set; }
    private double _duration = 1;
    public double Duration { get => _duration; set { _duration = Math.Max(0.01, value); Refresh(); } }

    public event Action? BeforeChange;
    public event Action? Changed;
    public event Action<Annotation?>? SelectRequested;

    private enum Drag { None, Start, End, Move }
    private Drag _drag;
    private Annotation? _target;
    private double _downT, _origStart, _origEnd;

    public void Refresh()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size available)
    {
        double h = Items.Count == 0 ? 0 : Items.Count * (Lane + Gap) + Gap;
        return new Size(0, h);
    }

    private double Usable => Math.Max(1, ActualWidth - 2 * Pad);
    private double X(double t) => Pad + t / _duration * Usable;
    private double T(double x) => Math.Clamp((x - Pad) / Usable * _duration, 0, _duration);
    private Rect BarRect(int i) { var a = Items[i]; return new Rect(X(a.Start), Gap + i * (Lane + Gap), Math.Max(4, X(a.End) - X(a.Start)), Lane); }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var label = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
        for (int i = 0; i < Items.Count; i++)
        {
            var a = Items[i];
            var r = BarRect(i);
            bool sel = a == Selected;
            var col = a.Kind == AnnotationKind.Blur ? Color.FromRgb(0x8A, 0x8F, 0xA3) : a.Color;
            var fill = new SolidColorBrush(Color.FromArgb(sel ? (byte)230 : (byte)150, col.R, col.G, col.B));
            dc.DrawRoundedRectangle(fill, sel ? new Pen(Brushes.White, 1.5) : null, r, 4, 4);
            // uchwyty początku / końca
            var hb = new SolidColorBrush(Color.FromArgb(sel ? (byte)255 : (byte)170, 255, 255, 255));
            dc.DrawRoundedRectangle(hb, null, new Rect(r.Left, r.Top + 2, 3, r.Height - 4), 1, 1);
            dc.DrawRoundedRectangle(hb, null, new Rect(r.Right - 3, r.Top + 2, 3, r.Height - 4), 1, 1);
            var name = (a.Kind switch { AnnotationKind.Arrow => "Strzałka", AnnotationKind.Box => "Ramka", AnnotationKind.Pen => "Pędzel", AnnotationKind.Blur => "Rozmycie", _ => "„" + (a.Text.Length > 18 ? a.Text[..18] + "…" : a.Text).Replace("\n", " ") + "”" }) + $"  {a.Start:0.0}–{a.End:0.0} s";
            var ft = new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, label,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            if (ft.Width + 12 < r.Width) dc.DrawText(ft, new Point(r.Left + 6, r.Top + (r.Height - ft.Height) / 2));
        }
    }

    private (int Index, Drag Kind) HitTest(Point p)
    {
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            var r = BarRect(i);
            if (p.Y < r.Top - 1 || p.Y > r.Bottom + 1) continue;
            if (Math.Abs(p.X - r.Left) <= Edge) return (i, Drag.Start);
            if (Math.Abs(p.X - r.Right) <= Edge) return (i, Drag.End);
            if (p.X > r.Left && p.X < r.Right) return (i, Drag.Move);
        }
        return (-1, Drag.None);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var p = e.GetPosition(this);
        var (i, kind) = HitTest(p);
        if (i < 0) { SelectRequested?.Invoke(null); return; }
        _target = Items[i];
        SelectRequested?.Invoke(_target);
        BeforeChange?.Invoke();
        _drag = kind;
        _downT = T(p.X);
        _origStart = _target.Start;
        _origEnd = _target.End;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_drag == Drag.None || _target == null)
        {
            var (_, k) = HitTest(p);
            Cursor = k is Drag.Start or Drag.End ? Cursors.SizeWE : k == Drag.Move ? Cursors.SizeAll : Cursors.Arrow;
            return;
        }
        double t = T(p.X);
        switch (_drag)
        {
            case Drag.Start: _target.Start = Ranges.ClampLow(t, 0, _target.End - MinLen); break;
            case Drag.End: _target.End = Ranges.ClampHigh(t, _target.Start + MinLen, _duration); break;
            case Drag.Move:
                double len = _origEnd - _origStart;
                double s = Ranges.ClampLow(_origStart + (t - _downT), 0, _duration - len);
                _target.Start = s;
                _target.End = s + len;
                break;
        }
        InvalidateVisual();
        Changed?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == Drag.None) return;
        _drag = Drag.None;
        _target = null;
        ReleaseMouseCapture();
        Changed?.Invoke();
    }
}
