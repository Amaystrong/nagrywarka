using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nagrywarka;

public enum AnnotationKind { Arrow, Box, Text, Pen }

/// <summary>
/// Rysunek na nagraniu (strzałka / ramka / tekst). Współrzędne w pikselach WIDEO (niezależne od rozmiaru okna),
/// czasy w sekundach osi źródłowego nagrania (przed przycięciem i przyspieszeniem).
/// Tekst: P1 = lewy górny róg, rozmiar wynika z treści, czcionki i wielkości.
/// </summary>
public sealed class Annotation
{
    public AnnotationKind Kind { get; set; }
    public Point P1 { get; set; }
    public Point P2 { get; set; }
    public Color Color { get; set; } = Color.FromRgb(0xFF, 0x3B, 0x3B);
    /// <summary>Grubość linii przy wysokości filmu 1080 px (skalowana do rozdzielczości nagrania).</summary>
    public double Thickness { get; set; } = 7;
    public double Start { get; set; }
    public double End { get; set; }

    // tekst
    public string Text { get; set; } = "";
    /// <summary>"Montserrat" albo "Segoe".</summary>
    public string Font { get; set; } = "Montserrat";
    /// <summary>Wysokość liter jako część wysokości filmu (Mały 0,045 / Średni 0,065 / Duży 0,09).</summary>
    public double TextSize { get; set; } = 0.065;
    /// <summary>Zaokrąglone ciemne tło pod tekstem.</summary>
    public bool TextBackground { get; set; }
    /// <summary>Szerokość pola tekstu w pikselach wideo (bez marginesów); 0 = bez zawijania (szerokość wg treści).</summary>
    public double TextWidth { get; set; }

    /// <summary>Pędzel: punkty pociągnięcia (piksele wideo).</summary>
    public List<Point> Points { get; set; } = new();

    public Annotation Clone()
    {
        var c = (Annotation)MemberwiseClone();
        c.Points = new List<Point>(Points); // osobna kopia – przesuwanie / Cofnij
        return c;
    }

    /// <summary>Przesuwa pędzel o wektor (wszystkie punkty) i aktualizuje P1/P2.</summary>
    public void OffsetPoints(IReadOnlyList<Point> from, Vector d)
    {
        Points = from.Select(p => p + d).ToList();
        UpdatePenBounds();
    }

    public void UpdatePenBounds()
    {
        if (Points.Count == 0) return;
        P1 = new Point(Points.Min(p => p.X), Points.Min(p => p.Y));
        P2 = new Point(Points.Max(p => p.X), Points.Max(p => p.Y));
    }

    public bool VisibleAt(double t) => t >= Start - 0.001 && t <= End + 0.001;

    // ---------- czcionki ----------

    private static readonly FontFamily Montserrat = new(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Montserrat");
    private static readonly FontFamily Segoe = new("Segoe UI");

    private Typeface Typeface => Font == "Segoe"
        ? new Typeface(Segoe, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal)
        : new Typeface(Montserrat, FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal);

    private FormattedText Formatted(double videoHeight, double pixelsPerDip = 1)
    {
        var ft = new FormattedText(string.IsNullOrEmpty(Text) ? " " : Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface,
            Math.Max(8, TextSize * videoHeight), new SolidColorBrush(Color), pixelsPerDip);
        // stała szerokość pola → zawijanie na krawędzi; ta sama FormattedText w podglądzie i w PNG = identyczne zawijanie
        if (TextWidth > 1) ft.MaxTextWidth = TextWidth;
        return ft;
    }

    /// <summary>Margines tła tekstu (w pikselach wideo).</summary>
    private double TextPad(double videoHeight) => TextSize * videoHeight * 0.35;

    /// <summary>Prostokąt rysunku w pikselach wideo (dla tekstu – razem z tłem).</summary>
    public Rect Bounds(double videoHeight)
    {
        if (Kind != AnnotationKind.Text) return new Rect(P1, P2);
        var ft = Formatted(videoHeight);
        double pad = TextPad(videoHeight);
        double w = TextWidth > 1 ? TextWidth : ft.WidthIncludingTrailingWhitespace;
        return new Rect(P1.X, P1.Y, w + 2 * pad, ft.Height + 2 * pad);
    }

    // ---------- rysowanie (podgląd i eksport do PNG) ----------

    /// <summary>Grubość w pikselach wideo dla filmu o wysokości videoHeight.</summary>
    public double ThicknessPx(double videoHeight) => Math.Max(2, Thickness * videoHeight / 1080.0);

    /// <summary>Margines pola tekstu w pikselach wideo (do zmiany szerokości uchwytami).</summary>
    public double TextPadding(double videoHeight) => TextPad(videoHeight);

    /// <summary>
    /// Rysuje rysunek. map: punkt wideo → punkt docelowy; scale: ile docelowych pikseli na piksel wideo.
    /// Pod spodem półprzezroczysty ciemny obrys, żeby był widoczny na każdym tle.
    /// </summary>
    public void Draw(DrawingContext dc, Func<Point, Point> map, double scale, double videoHeight)
    {
        var outline = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
        var fill = new SolidColorBrush(Color);

        if (Kind == AnnotationKind.Text)
        {
            DrawText(dc, map, scale, videoHeight);
            return;
        }
        if (Kind == AnnotationKind.Pen)
        {
            DrawPen(dc, map, scale, videoHeight, outline, fill);
            return;
        }

        // w małym podglądzie linia nie może być cieńsza niż ~2,5 px – inaczej rysunek „znika”
        double th = Math.Max(scale < 1 ? 2.5 : 0, ThicknessPx(videoHeight) * scale);
        var a = map(P1);
        var b = map(P2);
        if (Kind == AnnotationKind.Box)
        {
            var r = new Rect(a, b);
            double radius = Math.Min(th * 2.2, Math.Min(r.Width, r.Height) / 2);
            dc.DrawRoundedRectangle(null, new Pen(outline, th + Math.Max(2, th * 0.6)) { LineJoin = PenLineJoin.Round }, r, radius, radius);
            dc.DrawRoundedRectangle(null, new Pen(fill, th) { LineJoin = PenLineJoin.Round }, r, radius, radius);
            return;
        }

        var geo = ArrowGeometry(a, b, th);
        if (geo == null) return;
        dc.DrawGeometry(null, new Pen(outline, Math.Max(2, th * 0.6)) { LineJoin = PenLineJoin.Round }, geo.Value.Head);
        dc.DrawLine(new Pen(outline, th + Math.Max(2, th * 0.6)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, a, geo.Value.LineEnd);
        dc.DrawLine(new Pen(fill, th) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, a, geo.Value.LineEnd);
        dc.DrawGeometry(fill, new Pen(fill, 1) { LineJoin = PenLineJoin.Round }, geo.Value.Head);
    }

    /// <summary>Tekst: kolor z ciemnym obrysem (czytelny na każdym tle), opcjonalnie na zaokrąglonym ciemnym tle.</summary>
    private void DrawText(DrawingContext dc, Func<Point, Point> map, double scale, double videoHeight)
    {
        var ft = Formatted(videoHeight);
        double pad = TextPad(videoHeight);
        var bounds = Bounds(videoHeight);
        if (TextBackground)
        {
            var r = new Rect(map(bounds.TopLeft), map(bounds.BottomRight));
            double rad = pad * scale * 0.9;
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200, 0x14, 0x14, 0x18)), null, r, rad, rad);
        }
        // Uwaga: pusty tekst daje zamrożone Geometry.Empty – dlatego przesunięcie/skala przez PushTransform,
        // a nie przez geo.Transform (ustawienie go na zamrożonej geometrii rzucało wyjątek przy nowym tekście).
        var geo = ft.BuildGeometry(new Point(0, 0));
        var origin = map(new Point(P1.X + pad, P1.Y + pad));
        dc.PushTransform(new TranslateTransform(origin.X, origin.Y));
        dc.PushTransform(new ScaleTransform(scale, scale));
        double stroke = Math.Max(1.5 / scale, TextSize * videoHeight * 0.14); // w jednostkach wideo (skalowane wyżej)
        if (!TextBackground)
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), stroke) { LineJoin = PenLineJoin.Round }, geo);
        dc.DrawGeometry(new SolidColorBrush(Color), null, geo);
        dc.Pop();
        dc.Pop();
    }

    /// <summary>Pędzel: wygładzona linia (krzywe przez środki odcinków), zaokrąglone końce i łączenia, ciemny obrys.</summary>
    private void DrawPen(DrawingContext dc, Func<Point, Point> map, double scale, double videoHeight, Brush outline, Brush fill)
    {
        if (Points.Count == 0) return;
        double th = Math.Max(scale < 1 ? 2.5 : 0, ThicknessPx(videoHeight) * scale);
        var pts = Points.Select(map).ToList();
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(pts[0], false, false);
            if (pts.Count == 1) g.LineTo(pts[0] + new Vector(0.01, 0), true, true);
            else if (pts.Count == 2) g.LineTo(pts[1], true, true);
            else
            {
                for (int i = 1; i < pts.Count - 1; i++)
                {
                    var mid = new Point((pts[i].X + pts[i + 1].X) / 2, (pts[i].Y + pts[i + 1].Y) / 2);
                    g.QuadraticBezierTo(pts[i], mid, true, true);
                }
                g.LineTo(pts[^1], true, true);
            }
        }
        geo.Freeze();
        Pen MakePen(Brush b, double w) => new(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        dc.DrawGeometry(null, MakePen(outline, th + Math.Max(2, th * 0.6)), geo);
        dc.DrawGeometry(null, MakePen(fill, th), geo);
    }

    /// <summary>Linia skrócona o grot + wypełniony trójkątny grot w punkcie końcowym.</summary>
    private static (Point LineEnd, Geometry Head)? ArrowGeometry(Point a, Point b, double th)
    {
        var v = b - a;
        double len = v.Length;
        if (len < 1) return null;
        v /= len;
        double headLen = Math.Min(len * 0.6, th * 4.2);
        double headW = headLen * 0.62;
        var basePt = b - v * headLen;
        var n = new Vector(-v.Y, v.X);
        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(b, true, true);
            g.LineTo(basePt + n * headW, true, true);
            g.LineTo(basePt - n * headW, true, true);
        }
        head.Freeze();
        return (b - v * (headLen * 0.8), head);
    }

    /// <summary>
    /// Czy punkt (w pikselach wideo) trafia w rysunek: linia strzałki / krawędź ramki z tolerancją,
    /// tekst – cały prostokąt.
    /// </summary>
    public bool HitTest(Point p, double tolerance, double videoHeight)
    {
        if (Kind == AnnotationKind.Pen)
        {
            for (int i = 0; i + 1 < Points.Count; i++)
                if (DistanceToSegment(p, Points[i], Points[i + 1]) <= tolerance) return true;
            return Points.Count == 1 && (p - Points[0]).Length <= tolerance;
        }
        var r = Bounds(videoHeight);
        if (Kind == AnnotationKind.Text)
        {
            r.Inflate(tolerance * 0.5, tolerance * 0.5);
            return r.Contains(p);
        }
        if (Kind == AnnotationKind.Box)
        {
            var outer = r; outer.Inflate(tolerance, tolerance);
            var inner = r; inner.Inflate(-tolerance, -tolerance);
            return outer.Contains(p) && (inner.IsEmpty || !inner.Contains(p));
        }
        return DistanceToSegment(p, P1, P2) <= tolerance;
    }

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        double l2 = ab.LengthSquared;
        if (l2 < 0.0001) return (p - a).Length;
        double t = Math.Clamp(Vector.Multiply(p - a, ab) / l2, 0, 1);
        return (p - (a + ab * t)).Length;
    }

    /// <summary>Rysunek jako przezroczysty PNG w rozdzielczości filmu (do nałożenia przez FFmpeg).</summary>
    public void SavePng(string path, int videoWidth, int videoHeight)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            Draw(dc, p => p, 1, videoHeight);
        var rtb = new RenderTargetBitmap(videoWidth, videoHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
