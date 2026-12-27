using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace Nagrywarka;

/// <summary>
/// 1.9.0: podgląd rozmycia (pikseloza + rozmycie) nad podglądem nagrania – te same bloki i ta sama siła co przy konwersji
/// (<see cref="BlurSpec"/>). Obraz bierze na żywo z odtwarzacza (VisualBrush), więc działa też w trakcie odtwarzania.
/// Rysunki tego typu zaznacza się i przesuwa na warstwie rysunków (AnnotationLayer) – tutaj tylko wygląd.
/// </summary>
public sealed class BlurLayer : Canvas
{
    public List<Annotation> Items { get; set; } = new();
    public Size VideoSize { get; set; } = new(1920, 1080);
    /// <summary>Element z obrazem nagrania (MediaElement) – źródło dla pędzla.</summary>
    public FrameworkElement? Source { get; set; }

    private double _time;
    public double Time
    {
        get => _time;
        set { if (Math.Abs(_time - value) > 0.0005) { _time = value; Refresh(); } }
    }

    public BlurLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        SizeChanged += (_, _) => Refresh();
    }

    private double Scale => Math.Min(ActualWidth / VideoSize.Width, ActualHeight / VideoSize.Height);
    private Vector Offset => new((ActualWidth - VideoSize.Width * Scale) / 2, (ActualHeight - VideoSize.Height * Scale) / 2);

    private readonly Dictionary<Annotation, (Border Box, Border Blur, Rectangle Fill, VisualBrush Brush, Rectangle Under)> _views = new();

    public void Refresh()
    {
        if (Source == null || ActualWidth < 1 || Scale <= 0 || double.IsNaN(Scale)) return;
        var visible = Items.Where(a => a.Kind == AnnotationKind.Blur && a.VisibleAt(_time)).ToHashSet();
        foreach (var gone in _views.Keys.Where(a => !visible.Contains(a)).ToList())
        {
            Children.Remove(_views[gone].Box);
            _views.Remove(gone);
        }
        foreach (var a in visible)
        {
            if (!_views.TryGetValue(a, out var v))
            {
                var brush = new VisualBrush(Source) { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
                var fill = new Rectangle { Fill = brush, Effect = new PixelateEffect() };
                // rozmycie liczone na większym fragmencie (z marginesem) i przycięte do prostokąta – inaczej brzegi rozmycia
                // byłyby półprzezroczyste i spod spodu prześwitywałby ostry obraz. 2.1.2: margines nie bierze już obrazu spoza
                // prostokąta (poza filmem był przezroczysty – przy brzegu filmu prześwitywał tekst), tylko powiela brzegowe bloki;
                // pod spodem nieprzezroczysta pikseloza bez rozmycia
                var blur = new Border { Child = fill };
                var under = new Rectangle { Fill = brush, Effect = new PixelateEffect() };
                var canvas = new Canvas { Background = Brushes.Black };
                canvas.Children.Add(under);
                canvas.Children.Add(blur);
                var box = new Border { ClipToBounds = true, Child = canvas };
                v = (box, blur, fill, brush, under);
                _views[a] = v;
                Children.Add(box);
            }
            Place(a, v);
        }
    }

    private void Place(Annotation a, (Border Box, Border Blur, Rectangle Fill, VisualBrush Brush, Rectangle Under) v)
    {
        var spec = BlurSpec.For(a, VideoSize);
        double s = Scale;
        var o = Offset;
        // prostokąt w pikselach wideo → w pikselach warstwy (Source leży w tej samej komórce siatki, ten sam rozmiar)
        var r = new Rect(o.X + spec.X * s, o.Y + spec.Y * s, spec.W * s, spec.H * s);
        SetLeft(v.Box, r.X); SetTop(v.Box, r.Y);
        v.Box.Width = r.Width; v.Box.Height = r.Height;
        // pikseloza: ta sama siatka bloków co przy konwersji (scale=ceil(W/blok):ceil(H/blok):flags=area);
        // margin = całe bloki, żeby siatka w prostokącie się nie przesunęła
        double radius = Math.Max(1, 3 * spec.Sigma * s);
        int cw = Math.Max(1, (int)Math.Ceiling(spec.W / (double)spec.Block)), ch = Math.Max(1, (int)Math.Ceiling(spec.H / (double)spec.Block));
        double bw = r.Width / cw, bh = r.Height / ch;
        int kx = (int)Math.Ceiling(radius / Math.Max(1, bw)), ky = (int)Math.Ceiling(radius / Math.Max(1, bh));
        var big = new Rect(r.X - kx * bw, r.Y - ky * bh, r.Width + 2 * kx * bw, r.Height + 2 * ky * bh);
        SetLeft(v.Blur, -kx * bw); SetTop(v.Blur, -ky * bh);
        v.Fill.Width = big.Width; v.Fill.Height = big.Height;
        // pędzel pokazuje dokładnie prostokąt (rozciągnięty na cały element), margines dorabia shader
        v.Brush.Viewbox = r;
        var pe = (PixelateEffect)v.Fill.Effect;
        pe.Cells = new Point(cw + 2 * kx, ch + 2 * ky);
        pe.Inner = new Point4D(kx, ky, cw, ch);
        v.Under.Width = r.Width; v.Under.Height = r.Height;
        var pu = (PixelateEffect)v.Under.Effect;
        pu.Cells = new Point(cw, ch);
        pu.Inner = new Point4D(0, 0, cw, ch);
        // rozmycie: BlurEffect.Radius ≈ 3 σ (w pikselach ekranu)
        if (v.Blur.Effect is not BlurEffect be || Math.Abs(be.Radius - radius) > 0.01)
            v.Blur.Effect = new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality };
    }
}

/// <summary>Pikseloza na karcie graficznej (Shaders/Pixelate.fx): każdy piksel = średnia swojego bloku.</summary>
public sealed class PixelateEffect : ShaderEffect
{
    private static readonly PixelShader Shader = new() { UriSource = new Uri("pack://application:,,,/Shaders/Pixelate.ps") };

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(PixelateEffect), 0);
    public static readonly DependencyProperty CellsProperty = DependencyProperty.Register("Cells", typeof(Point), typeof(PixelateEffect),
        new UIPropertyMetadata(new Point(8, 2), PixelShaderConstantCallback(0)));
    public static readonly DependencyProperty InnerProperty = DependencyProperty.Register("Inner", typeof(Point4D), typeof(PixelateEffect),
        new UIPropertyMetadata(new Point4D(0, 0, 8, 2), PixelShaderConstantCallback(1)));

    public PixelateEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(CellsProperty);
        UpdateShaderValue(InnerProperty);
    }

    public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }
    public Point Cells { get => (Point)GetValue(CellsProperty); set => SetValue(CellsProperty, value); }
    /// <summary>Margines w blokach (X, Y) i liczba bloków samego prostokąta (Z, W).</summary>
    public Point4D Inner { get => (Point4D)GetValue(InnerProperty); set => SetValue(InnerProperty, value); }
}

/// <summary>Parametry rozmycia wspólne dla podglądu i konwersji (piksele wideo źródła).</summary>
public readonly record struct BlurSpec(int X, int Y, int W, int H, int Block, double Sigma)
{
    /// <summary>
    /// Blok pikselozy ≈ 1/36 wysokości filmu (30 px przy 1080p, 40 px przy 1440p), co najmniej 20 px – kilka liter zwykłego
    /// tekstu ekranowego w jednym bloku, więc nie da się ich odczytać (każdy blok to jedna średnia barwa). Przy konwersji
    /// średnie bloków dostają jeszcze lekki losowy szum (inny przy każdej konwersji) – dopasowywanie tekstu „na próbę”
    /// do średnich bloków przestaje działać. Na koniec rozmycie Gaussa σ = ¾ bloku – bez wyraźnej „kratki”.
    /// </summary>
    public static BlurSpec For(Annotation a, Size video)
    {
        var r = new Rect(a.P1, a.P2);
        int x = Math.Clamp((int)Math.Floor(r.X), 0, Math.Max(0, (int)video.Width - 2)) & ~1;
        int y = Math.Clamp((int)Math.Floor(r.Y), 0, Math.Max(0, (int)video.Height - 2)) & ~1;
        int w = Math.Clamp((int)Math.Ceiling(r.Right) - x, 2, Math.Max(2, (int)video.Width - x)) & ~1;
        int h = Math.Clamp((int)Math.Ceiling(r.Bottom) - y, 2, Math.Max(2, (int)video.Height - y)) & ~1;
        int block = BlockFor(w, h, video.Height);
        return new BlurSpec(x, y, Math.Max(2, w), Math.Max(2, h), block, block * 0.75);
    }

    /// <summary>
    /// Blok pikselozy. 2.1.1: ograniczony dłuższym bokiem (wcześniej krótszym) – w cienkim pasku nad tekstem bloki
    /// były tak małe jak wysokość paska (np. 2 px), więc w poziomie zostawał wzór liter. Mały prostokąt – jeden blok.
    /// </summary>
    public static int BlockFor(int w, int h, double videoHeight)
    {
        int block = Math.Max(20, (int)Math.Round(videoHeight / 36.0));
        return Math.Min(block, Math.Max(2, Math.Max(w, h)));
    }
}
