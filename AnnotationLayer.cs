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

    /// <summary>1.9.0: po każdym przerysowaniu – podgląd rozmycia jedzie razem z przesuwanym prostokątem.</summary>
    public event Action? BlurMoved;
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

    // W trakcie przeciągania przeliczanie jest „zamrożone” – gdyby podgląd zmienił rozmiar (np. przez nowy pasek
    // na osi), punkty nie przeskakują (to dawało haczyk „<” na początku pociągnięcia pędzla).
    private double? _frozenScale;
    private Vector? _frozenOffset;
    private double Scale => _frozenScale ?? Math.Min(ActualWidth / VideoSize.Width, ActualHeight / VideoSize.Height);
    private Vector Offset => _frozenOffset ?? new((ActualWidth - VideoSize.Width * Scale) / 2, (ActualHeight - VideoSize.Height * Scale) / 2);

    /// <summary>Tekst edytowany w miejscu – nie rysujemy go (pole edycji pokazuje go w tym samym wyglądzie).</summary>
    public Annotation? Editing { get; set; }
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

    private void Freeze()
    {
        _frozenScale = null; _frozenOffset = null;
        var s = Scale; var o = Offset;
        _frozenScale = s; _frozenOffset = o;
    }
    public Point VideoToLayer(Point v) => ToScreen(v);

    // ---------- rysowanie ----------

    protected override void OnRender(DrawingContext dc)
    {
        // przezroczyste tło na całej powierzchni – bez niego kliknięcia „przelatywałyby” do podglądu
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (Scale <= 0 || double.IsNaN(Scale) || double.IsInfinity(Scale)) return;
        foreach (var a in Items)
            if (a != Editing && (a.VisibleAt(_time) || a == Selected && _drag != Drag.None))
            {
                a.Draw(dc, ToScreen, Scale, VideoSize.Height);
                // rozmycie: cienka przerywana obwódka (samo rozmycie jest na warstwie pod spodem)
                if (a.Kind == AnnotationKind.Blur && a != Selected)
                    dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)), 1) { DashStyle = DashStyles.Dot }, ScreenRect(a));
            }
        BlurMoved?.Invoke();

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
        if (a.Kind == AnnotationKind.Pen) return Array.Empty<Point>(); // pędzel: tylko przesuwanie
        var r = a.Bounds(VideoSize.Height);
        // tekst: uchwyty po bokach – zmiana szerokości pola (tekst zawija się na krawędzi)
        if (a.Kind == AnnotationKind.Text) return new[] { new Point(r.Left, r.Top + r.Height / 2), new Point(r.Right, r.Top + r.Height / 2) };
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
        if (Selected?.Kind is AnnotationKind.Box or AnnotationKind.Blur) return i is 0 or 2 ? Cursors.SizeNWSE : Cursors.SizeNESW;
        if (Selected?.Kind == AnnotationKind.Text) return Cursors.SizeWE;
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
        if (HandleDown(e.GetPosition(this), e.ClickCount)) e.Handled = true;
    }

#if DEBUG
    /// <summary>Do testów: ta sama obsługa myszy co dla prawdziwych zdarzeń (pozycja w pikselach warstwy).</summary>
    internal void TestDown(Point p, int clicks = 1) => HandleDown(p, clicks);
    internal void TestMove(Point p) => HandleMove(p);
    internal void TestUp(Point p) => HandleUp(p);
#endif

    /// <returns>true = zdarzenie obsłużone.</returns>
    private bool HandleDown(Point screen, int clickCount)
    {
        var e = (ClickCount: clickCount, Handled: false);
        Log.Write($"rysunki: down {screen.X:0},{screen.Y:0} warstwa {ActualWidth:0}x{ActualHeight:0} wideo {VideoSize.Width}x{VideoSize.Height} skala {Scale:0.###} narzędzie {Tool?.ToString() ?? "kursor"} czas {_time:0.00} rysunków {Items.Count} kliknięć {e.ClickCount}");
        if (Scale <= 0 || double.IsNaN(Scale) || double.IsInfinity(Scale)) { Log.Write("rysunki: zła skala – pomijam"); return false; }
        var v = ToVideo(screen);

        // 1) uchwyt zaznaczonego rysunku – zmiana rozmiaru (przy każdym narzędziu)
        int h = HandleAt(screen);
        if (h >= 0)
        {
            Log.Write($"rysunki: uchwyt {h}");
            StartDrag(Drag.Handle, v, Selected!);
            _handle = h;
            return true;
        }

        // 2) linia / krawędź / tekst istniejącego rysunku – zaznacz i przesuwaj (przy każdym narzędziu);
        //    podwójne kliknięcie w tekst – edycja
        var hit = ItemAt(screen);
        // pędzlem można rysować także po innych rysunkach – przesuwa się tylko ten aktualnie zaznaczony
        if (hit != null && Tool == AnnotationKind.Pen && hit != Selected) hit = null;
        if (hit != null)
        {
            Log.Write($"rysunki: trafiony {hit.Kind} → przesuwanie");
            Select(hit);
            if (e.ClickCount == 2 && hit.Kind == AnnotationKind.Text)
            {
                Dispatcher.BeginInvoke(() => TextEditRequested?.Invoke(hit, false), System.Windows.Threading.DispatcherPriority.Input);
                return true;
            }
            StartDrag(Drag.Moving, v, hit);
            return true;
        }

        // 3) puste miejsce: narzędzie rysowania tworzy nowy rysunek, kursor odznacza
        if (Tool is not { } kind)
        {
            Log.Write("rysunki: kursor, puste miejsce – odznaczenie");
            Select(null);
            return true;
        }
        Log.Write($"rysunki: nowy {kind} w {v.X:0},{v.Y:0}");
        BeforeChange?.Invoke();
        var (start, end) = NewTimes();
        var a = new Annotation
        {
            Kind = kind, P1 = v, P2 = v, Color = CurrentColor, Thickness = CurrentThickness, Start = start, End = end,
            Font = CurrentFont, TextSize = CurrentTextSize, TextBackground = CurrentTextBackground,
        };
        if (kind == AnnotationKind.Pen) a.Points.Add(v);
        Items.Add(a);
        Selected = a;
        SelectionChanged?.Invoke();
        if (kind == AnnotationKind.Text)
        {
            InvalidateVisual();
            // edycję otwieramy po zakończeniu obsługi kliknięcia – inaczej puszczenie przycisku zabiera fokus polu tekstu
            Dispatcher.BeginInvoke(() => TextEditRequested?.Invoke(a, true), System.Windows.Threading.DispatcherPriority.Input);
            return true;
        }
        _drag = Drag.Drawing;
        _downVideo = v;
        Freeze();
        CaptureMouse();
        InvalidateVisual();
        return true;
    }

    private void StartDrag(Drag d, Point v, Annotation a)
    {
        BeforeChange?.Invoke();
        _drag = d;
        _downVideo = v;
        _orig = a.Clone();
        Freeze();
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        HandleMove(e.GetPosition(this));
    }

    private void HandleMove(Point screen)
    {
        if (_drag == Drag.None)
        {
            int h = HandleAt(screen);
            Cursor = h >= 0 ? HandleCursor(h)
                : ItemAt(screen) is { } over && (Tool != AnnotationKind.Pen || over == Selected) ? Cursors.SizeAll // przesuwanie za linię / krawędź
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
            case Drag.Drawing when sel.Kind == AnnotationKind.Pen:
                // pędzel: każdy ruch od naciśnięcia (bez progu kliknięcia); punkty co ≥ 1,5 px ekranu
                if (sel.Points.Count == 0 || (v - sel.Points[^1]).Length * Scale >= 1.5)
                {
                    sel.Points.Add(v);
                    sel.UpdatePenBounds();
                }
                break;
            case Drag.Drawing:
                sel.P2 = v;
                break;
            case Drag.Moving when _orig != null && sel.Kind == AnnotationKind.Pen:
            {
                var d = v - _downVideo;
                var r = _orig.Bounds(VideoSize.Height);
                d.X = Math.Clamp(d.X, -r.Left, Math.Max(-r.Left, VideoSize.Width - r.Right));
                d.Y = Math.Clamp(d.Y, -r.Top, Math.Max(-r.Top, VideoSize.Height - r.Bottom));
                sel.OffsetPoints(_orig.Points, d);
                break;
            }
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
                else if (sel.Kind == AnnotationKind.Text)
                {
                    var r = _orig.Bounds(VideoSize.Height);
                    double pad = _orig.TextPadding(VideoSize.Height);
                    double minW = Math.Max(40, _orig.TextSize * VideoSize.Height * 1.2);
                    if (_handle == 1)
                        sel.TextWidth = Math.Max(minW, v.X - r.Left - 2 * pad);
                    else
                    {
                        double right = r.Right;
                        double left = Math.Min(v.X, right - 2 * pad - minW);
                        sel.P1 = new Point(left, sel.P1.Y);
                        sel.TextWidth = right - left - 2 * pad;
                    }
                }
                else if (sel.Kind is AnnotationKind.Box or AnnotationKind.Blur)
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
        HandleUp(e.GetPosition(this));
    }

    private void HandleUp(Point screen)
    {
        if (_drag == Drag.None) return;
        ReleaseMouseCapture();
        var sel = Selected;
        Log.Write($"rysunki: up tryb {_drag} rysunek {sel?.Kind} ({sel?.P1.X:0},{sel?.P1.Y:0})→({sel?.P2.X:0},{sel?.P2.Y:0}) rysunków {Items.Count}");
        if (_drag == Drag.Drawing && sel?.Kind == AnnotationKind.Pen)
        {
            if (sel.Points.Count == 1)
            {
                sel.Points.Add(sel.Points[0]); // samo kliknięcie pędzlem – kropka
                sel.UpdatePenBounds();
            }
        }
        else if (_drag == Drag.Drawing && sel != null && (sel.P2 - sel.P1).Length * Scale < 20)
        {
            // samo kliknięcie (albo bardzo małe przeciągnięcie) – wstaw kształt domyślnej wielkości w tym miejscu
            double W = VideoSize.Width, H = VideoSize.Height;
            var c = sel.P1;
            if (sel.Kind == AnnotationKind.Arrow)
            {
                double d = W * 0.15 / Math.Sqrt(2); // ~15% szerokości, w dół-w prawo, grot w miejscu kliknięcia
                sel.P1 = new Point(Math.Max(0, c.X - d), Math.Max(0, c.Y - d));
                sel.P2 = c;
            }
            else
            {
                double w = W * 0.20, h = H * 0.15; // ~20% × 15%, wyśrodkowana w miejscu kliknięcia
                double x = Math.Clamp(c.X - w / 2, 0, Math.Max(0, W - w)), y = Math.Clamp(c.Y - h / 2, 0, Math.Max(0, H - h));
                sel.P1 = new Point(x, y);
                sel.P2 = new Point(x + w, y + h);
            }
            Hint?.Invoke("Wstawiono kształt – przeciągnij go, żeby przesunąć, albo uchwytami zmień rozmiar.");
        }
        else if (sel?.Kind is AnnotationKind.Box or AnnotationKind.Blur)
        {
            var r = sel.Bounds(VideoSize.Height); // ramka zawsze jako lewy-górny → prawy-dolny
            sel.P1 = r.TopLeft;
            sel.P2 = r.BottomRight;
        }
        _drag = Drag.None;
        _orig = null;
        _frozenScale = null;
        _frozenOffset = null;
        InvalidateVisual();
        Changed?.Invoke();
    }
}
