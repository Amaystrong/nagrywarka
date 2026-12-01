using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// Warstwa rysunków nad podglądem nagrania: rysowanie (strzałka / ramka / tekst), zaznaczanie, przesuwanie
/// (za linię / krawędź – przy KAŻDYM narzędziu), zmiana rozmiaru uchwytami. Pokazuje tylko rysunki widoczne
/// w bieżącym czasie. Współrzędne przelicza na piksele wideo (podgląd ma Stretch=Uniform).
/// </summary>
public sealed class AnnotationLayer : FrameworkElement
{
    private const double HandleSize = 10;
    private const double EdgeTolerance = 8; // px ekranu wokół linii / krawędzi

    public List<Annotation> Items { get; set; } = new();
    public Size VideoSize { get; set; } = new(1920, 1080);
    /// <summary>null = narzędzie zaznaczania (kursor).</summary>
    public AnnotationKind? Tool { get; set; }
    public Color CurrentColor { get; set; } = Color.FromRgb(0xFF, 0x3B, 0x3B);
    public double CurrentThickness { get; set; } = 7;
    public string CurrentFont { get; set; } = "Montserrat";
    public double CurrentTextSize { get; set; } = 0.065;
    public bool CurrentTextBackground { get; set; }
    public Annotation? Selected { get; private set; }

    /// <summary>Wywoływane przed każdą zmianą (do „Cofnij”).</summary>
    public event Action? BeforeChange;
    public event Action? Changed;
    public event Action? SelectionChanged;
    /// <summary>Edycja tekstu w miejscu (rysunek, czy to nowy tekst).</summary>
    public event Action<Annotation, bool>? TextEditRequested;
    /// <summary>Podpowiedź dla użytkownika (np. „przeciągnij, aby narysować”).</summary>
    public event Action<string>? Hint;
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
        IsHitTestVisible = true;
        SizeChanged += (_, _) => InvalidateVisual();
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

    /// <summary>Prostokąt rysunku we współrzędnych tej warstwy (np. do ustawienia pola edycji tekstu).</summary>
    public Rect ScreenRect(Annotation a)
    {
        var b = a.Bounds(VideoSize.Height);
        return new Rect(ToScreen(b.TopLeft), ToScreen(b.BottomRight));
    }

    public double ScreenScale => Scale;
    public Point VideoToLayer(Point v) => ToScreen(v);

    // ---------- rysowanie ----------

    protected override void OnRender(DrawingContext dc)
    {
        // przezroczyste tło na całej powierzchni – bez niego kliknięcia „przelatywałyby” do podglądu
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (Scale <= 0 || double.IsNaN(Scale) || double.IsInfinity(Scale)) return;
        foreach (var a in Items)
            if (a.VisibleAt(_time) || a == Selected && _drag != Drag.None)
                a.Draw(dc, ToScreen, Scale, VideoSize.Height);

        if (Selected is { } s && (s.VisibleAt(_time) || _drag != Drag.None))
        {
            var dark = new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1C));
            var r = ScreenRect(s);
            if (s.Kind != AnnotationKind.Arrow)
            {
                var rr = r; rr.Inflate(3, 3);
                dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)), 1) { DashStyle = DashStyles.Dash }, rr);
            }
            foreach (var h in Handles(s))
            {
                var c = ToScreen(h);
                dc.DrawRectangle(Brushes.White, new Pen(dark, 1), new Rect(c.X - HandleSize / 2, c.Y - HandleSize / 2, HandleSize, HandleSize));
            }
        }
    }

    /// <summary>Uchwyty zmiany rozmiaru: strzałka – początek i koniec; ramka – 4 rogi (LG, PG, PD, LD); tekst – brak.</summary>
    private Point[] Handles(Annotation a)
    {
        if (a.Kind == AnnotationKind.Arrow) return new[] { a.P1, a.P2 };
        if (a.Kind == AnnotationKind.Text) return Array.Empty<Point>();
        var r = a.Bounds(VideoSize.Height);
        return new[] { r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft };
    }

    private int HandleAt(Point screen)
    {
        if (Selected is not { } sel || !sel.VisibleAt(_time)) return -1;
        var hs = Handles(sel);
        for (int i = 0; i < hs.Length; i++)
            if ((ToScreen(hs[i]) - screen).Length <= HandleSize) return i;
        return -1;
    }

    /// <summary>Najwyżej leżący widoczny rysunek, którego linię / krawędź (tekst: cały) trafia punkt.</summary>
    private Annotation? ItemAt(Point screen)
    {
        var v = ToVideo(screen);
        double tol = EdgeTolerance / Scale;
        return Items.LastOrDefault(a => a.VisibleAt(_time) &&
            a.HitTest(v, Math.Max(tol, a.ThicknessPx(VideoSize.Height) / 2 + tol * 0.5), VideoSize.Height));
    }

    private Cursor HandleCursor(int i)
    {
        if (Selected?.Kind == AnnotationKind.Box) return i is 0 or 2 ? Cursors.SizeNWSE : Cursors.SizeNESW;
        if (Selected is { } a)
        {
            var d = a.P2 - a.P1;
            double ang = Math.Abs(Math.Atan2(d.Y, d.X) * 180 / Math.PI) % 180;
            return ang < 22.5 || ang > 157.5 ? Cursors.SizeWE : ang < 67.5 ? (d.X * d.Y > 0 ? Cursors.SizeNWSE : Cursors.SizeNESW)
                 : ang < 112.5 ? Cursors.SizeNS : (d.X * d.Y > 0 ? Cursors.SizeNWSE : Cursors.SizeNESW);
        }
        return Cursors.SizeAll;
    }

    // ---------- mysz ----------

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var screen = e.GetPosition(this);
        Log.Write($"rysunki: down {screen.X:0},{screen.Y:0} warstwa {ActualWidth:0}x{ActualHeight:0} wideo {VideoSize.Width}x{VideoSize.Height} skala {Scale:0.###} narzędzie {Tool?.ToString() ?? "kursor"} czas {_time:0.00} rysunków {Items.Count} kliknięć {e.ClickCount}");
        if (Scale <= 0 || double.IsNaN(Scale) || double.IsInfinity(Scale)) { Log.Write("rysunki: zła skala – pomijam"); return; }
        var v = ToVideo(screen);
        e.Handled = true;

        // 1) uchwyt zaznaczonego rysunku – zmiana rozmiaru (przy każdym narzędziu)
        int h = HandleAt(screen);
        if (h >= 0)
        {
            Log.Write($"rysunki: uchwyt {h}");
            StartDrag(Drag.Handle, v, Selected!);
            _handle = h;
            return;
        }

        // 2) linia / krawędź / tekst istniejącego rysunku – zaznacz i przesuwaj (przy każdym narzędziu);
        //    podwójne kliknięcie w tekst – edycja
        var hit = ItemAt(screen);
        if (hit != null)
        {
            Log.Write($"rysunki: trafiony {hit.Kind} → przesuwanie");
            Select(hit);
            if (e.ClickCount == 2 && hit.Kind == AnnotationKind.Text)
            {
                Dispatcher.BeginInvoke(() => TextEditRequested?.Invoke(hit, false), System.Windows.Threading.DispatcherPriority.Input);
                return;
            }
            StartDrag(Drag.Moving, v, hit);
            return;
        }

        // 3) puste miejsce: narzędzie rysowania tworzy nowy rysunek, kursor odznacza
        if (Tool is not { } kind)
        {
            Log.Write("rysunki: kursor, puste miejsce – odznaczenie");
            Select(null);
            return;
        }
        Log.Write($"rysunki: nowy {kind} w {v.X:0},{v.Y:0}");
        BeforeChange?.Invoke();
        var (start, end) = NewTimes();
        var a = new Annotation
        {
            Kind = kind, P1 = v, P2 = v, Color = CurrentColor, Thickness = CurrentThickness, Start = start, End = end,
            Font = CurrentFont, TextSize = CurrentTextSize, TextBackground = CurrentTextBackground,
        };
        Items.Add(a);
        Selected = a;
        SelectionChanged?.Invoke();
        if (kind == AnnotationKind.Text)
        {
            InvalidateVisual();
            // edycję otwieramy po zakończeniu obsługi kliknięcia – inaczej puszczenie przycisku zabiera fokus polu tekstu
            Dispatcher.BeginInvoke(() => TextEditRequested?.Invoke(a, true), System.Windows.Threading.DispatcherPriority.Input);
            return;
        }
        _drag = Drag.Drawing;
        _downVideo = v;
        CaptureMouse();
        InvalidateVisual();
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
        if (_drag == Drag.None)
        {
            int h = HandleAt(screen);
            Cursor = h >= 0 ? HandleCursor(h)
                : ItemAt(screen) != null ? Cursors.SizeAll       // przesuwanie za linię / krawędź
                : Tool == AnnotationKind.Text ? Cursors.IBeam
                : Tool != null ? Cursors.Cross
                : Cursors.Arrow;
            return;
        }
        var v = ToVideo(screen);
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
                var r = _orig.Bounds(VideoSize.Height);
                d.X = Math.Clamp(d.X, -r.Left, Math.Max(-r.Left, VideoSize.Width - r.Right));
                d.Y = Math.Clamp(d.Y, -r.Top, Math.Max(-r.Top, VideoSize.Height - r.Bottom));
                sel.P1 = _orig.P1 + d;
                sel.P2 = _orig.P2 + d;
                break;
            }
            case Drag.Handle when _orig != null:
                if (sel.Kind == AnnotationKind.Arrow)
                {
                    if (_handle == 0) sel.P1 = v; else sel.P2 = v;
                }
                else if (sel.Kind == AnnotationKind.Box)
                {
                    var r = _orig.Bounds(VideoSize.Height);
                    // przeciwległy róg zostaje na miejscu
                    sel.P1 = _handle switch { 0 => r.BottomRight, 1 => r.BottomLeft, 2 => r.TopLeft, _ => r.TopRight };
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
        Log.Write($"rysunki: up tryb {_drag} rysunek {sel?.Kind} ({sel?.P1.X:0},{sel?.P1.Y:0})→({sel?.P2.X:0},{sel?.P2.Y:0}) rysunków {Items.Count}");
        if (_drag == Drag.Drawing && sel != null && (sel.P2 - sel.P1).Length * Scale < 6)
        {
            Items.Remove(sel); // za mały – to było tylko kliknięcie
            Selected = null;
            SelectionChanged?.Invoke();
            Hint?.Invoke(sel.Kind == AnnotationKind.Arrow
                ? "Strzałkę rysujesz przeciągnięciem: wciśnij przycisk myszy na początku i puść na końcu."
                : "Ramkę rysujesz przeciągnięciem od jednego rogu do drugiego.");
        }
        else if (sel?.Kind == AnnotationKind.Box)
        {
            var r = sel.Bounds(VideoSize.Height); // ramka zawsze jako lewy-górny → prawy-dolny
            sel.P1 = r.TopLeft;
            sel.P2 = r.BottomRight;
        }
        _drag = Drag.None;
        _orig = null;
        InvalidateVisual();
        Changed?.Invoke();
    }
}
