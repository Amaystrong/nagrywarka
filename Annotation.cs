using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nagrywarka;

public enum AnnotationKind { Arrow, Box }

/// <summary>
/// Rysunek na nagraniu (strzałka / ramka). Współrzędne w pikselach WIDEO (niezależne od rozmiaru okna),
/// czasy w sekundach osi źródłowego nagrania (przed przycięciem i przyspieszeniem).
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

    public Annotation Clone() => (Annotation)MemberwiseClone();

    public bool VisibleAt(double t) => t >= Start - 0.001 && t <= End + 0.001;

    public Rect Bounds => new(P1, P2);

    // ---------- rysowanie (podgląd i eksport do PNG) ----------

    /// <summary>Grubość w pikselach wideo dla filmu o wysokości videoHeight.</summary>
    public double ThicknessPx(double videoHeight) => Math.Max(2, Thickness * videoHeight / 1080.0);

    /// <summary>
    /// Rysuje rysunek. map: punkt wideo → punkt docelowy; scale: ile docelowych pikseli na piksel wideo.
    /// Pod spodem półprzezroczysty ciemny obrys, żeby był widoczny na każdym tle.
    /// </summary>
    public void Draw(DrawingContext dc, Func<Point, Point> map, double scale, double videoHeight)
    {
        double th = ThicknessPx(videoHeight) * scale;
        var a = map(P1);
        var b = map(P2);
        var outline = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
        var fill = new SolidColorBrush(Color);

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

    /// <summary>Czy punkt (w pikselach wideo) trafia w rysunek (z tolerancją).</summary>
    public bool HitTest(Point p, double tolerance)
    {
        if (Kind == AnnotationKind.Box)
        {
            var r = Bounds;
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
