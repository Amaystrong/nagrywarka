using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// Warstwa rysunków nad podglądem nagrania: rysowanie (strzałka / ramka), zaznaczanie, przesuwanie, zmiana rozmiaru.
/// Pokazuje tylko rysunki widoczne w bieżącym czasie. Współrzędne przelicza na piksele wideo (Stretch=Uniform).
/// </summary>
public sealed class AnnotationLayer : FrameworkElement
{
    private const double HandleSize = 9;

    public List<Annotation> Items { get; set; } = new();
    public Size VideoSize { get; set; } = new(1920, 1080);
    /// <summary>null = narzędzie zaznaczania.</summary>
    public AnnotationKind? Tool { get; set; }
    public Color CurrentColor { get; set; } = Color.FromRgb(0xFF, 0x3B, 0x3B);
    public double CurrentThickness { get; set; } = 7;
    public Annotation? Selected { get; private set; }

    /// <summary>Wywoływane przed każdą zmianą (do „Cofnij”).</summary>
    public event Action? BeforeChange;
    public event Action? Changed;
    public event Action? SelectionChanged;
    /// <summary>Czas widoczności nowego rysunku (start, koniec).</summary>
    public Func<(double Start, double End)> NewTimes { get; set; } = () => (0, 3);

    private double _time;
    public double Time
    {
        get => _time;
        set { if (Math.Abs(_time - value) > 0.0005) { _time = value; InvalidateVisual(); } }
    }

    private enum Drag { None, Drawing, Moving, Handle }
    private Drag _drag;
    private int _handle;
    private Point _downVideo;
    private Annotation? _orig;

    public AnnotationLayer()
    {
        Focusable = false;
        ClipToBounds = true;
    }

    public void Select(Annotation? a)
    {
        if (Selected == a) return;
        Selected = a;
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public void Refresh() => InvalidateVisual();

    // ---------- przeliczanie współrzędnych ----------

    private double Scale => Math.Min(ActualWidth / VideoSize.Width, ActualHeight / VideoSize.Height);
    private Vector Offset => new((ActualWidth - VideoSize.Width * Scale) / 2, (ActualHeight - VideoSize.Height * Scale) / 2);
    private Point ToScreen(Point v) => new(Offset.X + v.X * Scale, Offset.Y + v.Y * Scale);
    private Point ToVideo(Point s) => new(
        Math.Clamp((s.X - Offset.X) / Scale, 0, VideoSize.Width),
        Math.Clamp((s.Y - Offset.Y) / Scale, 0, VideoSize.Height));

    // ---------- rysowanie ----------

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // łapie mysz
        if (Scale <= 0 || double.IsNaN(Scale)) return;
        foreach (var a in Items)
            if (a.VisibleAt(_time) || a == Selected && _drag != Drag.None)
                a.Draw(dc, ToScreen, Scale, VideoSize.Height);

        if (Selected is { } s && (s.VisibleAt(_time) || _drag != Drag.None))
        {
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1C)), 1);
            foreach (var h in Handles(s))
            {
                var c = ToScreen(h);
                dc.DrawRectangle(Brushes.White, pen, new Rect(c.X - HandleSize / 2, c.Y - HandleSize / 2, HandleSize, HandleSize));
            }
            if (s.Kind == AnnotationKind.Box)
            {
                var r = new Rect(ToScreen(s.P1), ToScreen(s.P2));
                dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), 1) { DashStyle = DashStyles.Dash }, r);
            }
        }
    }

    /// <summary>Uchwyty: strzałka – początek i koniec; ramka – 4 rogi (LG, PG, PD, LD).</summary>
    private static Point[] Handles(Annotation a)
    {
        if (a.Kind == AnnotationKind.Arrow) return new[] { a.P1, a.P2 };
        var r = a.Bounds;
        return new[] { r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft };
    }

    // ---------- mysz ----------

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var screen = e.GetPosition(this);
        var v = ToVideo(screen);
        double tol = 8 / Scale;

        // uchwyt zaznaczonego rysunku
        if (Selected is { } sel && sel.VisibleAt(_time))
        {
            var hs = Handles(sel);
            for (int i = 0; i < hs.Length; i++)
                if ((ToScreen(hs[i]) - screen).Length <= HandleSize)
                {
                    StartDrag(Drag.Handle, v, sel);
                    _handle = i;
                    e.Handled = true;
                    return;
                }
        }

        if (Tool is { } kind)
        {
            BeforeChange?.Invoke();
            var (start, end) = NewTimes();
            var a = new Annotation { Kind = kind, P1 = v, P2 = v, Color = CurrentColor, Thickness = CurrentThickness, Start = start, End = end };
            Items.Add(a);
            Selected = a;
            SelectionChanged?.Invoke();
            _drag = Drag.Drawing;
            _downVideo = v;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // zaznaczanie: najwyżej leżący widoczny rysunek pod kursorem
        var hit = Items.LastOrDefault(a => a.VisibleAt(_time) && a.HitTest(v, Math.Max(tol, a.ThicknessPx(VideoSize.Height))));
        Select(hit);
        if (hit != null) StartDrag(Drag.Moving, v, hit);
        e.Handled = true;
    }

    private void StartDrag(Drag d, Point v, Annotation a)
    {
        BeforeChange?.Invoke();
        _drag = d;
        _downVideo = v;
        _orig = a.Clone();
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var screen = e.GetPosition(this);
        var v = ToVideo(screen);
        if (_drag == Drag.None)
        {
            Cursor = Tool != null ? Cursors.Cross
                : Selected is { } s && s.VisibleAt(_time) && Handles(s).Any(h => (ToScreen(h) - screen).Length <= HandleSize) ? Cursors.SizeAll
                : Items.Any(a => a.VisibleAt(_time) && a.HitTest(v, Math.Max(8 / Scale, a.ThicknessPx(VideoSize.Height)))) ? Cursors.Hand
                : Cursors.Arrow;
            return;
        }
        var sel = Selected;
        if (sel == null) return;
        switch (_drag)
        {
            case Drag.Drawing:
                sel.P2 = v;
                break;
            case Drag.Moving when _orig != null:
            {
                var d = v - _downVideo;
                var r = _orig.Bounds;
                d.X = Math.Clamp(d.X, -r.Left, VideoSize.Width - r.Right);
                d.Y = Math.Clamp(d.Y, -r.Top, VideoSize.Height - r.Bottom);
                sel.P1 = _orig.P1 + d;
                sel.P2 = _orig.P2 + d;
                break;
            }
            case Drag.Handle when _orig != null:
                if (sel.Kind == AnnotationKind.Arrow)
                {
                    if (_handle == 0) sel.P1 = v; else sel.P2 = v;
                }
                else
                {
                    var r = _orig.Bounds;
                    // przeciwległy róg zostaje na miejscu
                    var opposite = _handle switch { 0 => r.BottomRight, 1 => r.BottomLeft, 2 => r.TopLeft, _ => r.TopRight };
                    sel.P1 = opposite;
                    sel.P2 = v;
                }
                break;
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == Drag.None) return;
        ReleaseMouseCapture();
        var sel = Selected;
        if (_drag == Drag.Drawing && sel != null && (sel.P2 - sel.P1).Length < 6)
        {
            Items.Remove(sel); // za mały – to było tylko kliknięcie
            Selected = null;
            SelectionChanged?.Invoke();
        }
        else if (sel?.Kind == AnnotationKind.Box)
        {
            var r = sel.Bounds; // ramka zawsze zapisana jako lewy-górny → prawy-dolny
            sel.P1 = r.TopLeft;
            sel.P2 = r.BottomRight;
        }
        _drag = Drag.None;
        _orig = null;
        InvalidateVisual();
        Changed?.Invoke();
    }
}
