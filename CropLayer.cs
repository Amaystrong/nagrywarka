using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// Kadr nad podglądem: wszystko poza kadrem przyciemnione. W trybie kadrowania: przeciąganie rogów / krawędzi,
/// przesuwanie środkiem, nowe zaznaczenie poza kadrem, dwuklik = cały obraz. Współrzędne w pikselach obrazu
/// (to samo dopasowanie co warstwa rysunków – Stretch=Uniform).
/// </summary>
public sealed class CropLayer : FrameworkElement
{
    private const double Grab = 9;
    private const double MinSize = 32; // px obrazu

    public Size VideoSize { get; set; } = new(1920, 1080);
    /// <summary>Kadr w pikselach obrazu; null = cały obraz.</summary>
    public Rect? Crop { get; private set; }
    public event Action? CropChanged;

    private bool _active;
    /// <summary>Tryb kadrowania (warstwa przyjmuje mysz); poza nim tylko pokazuje przyciemnienie.</summary>
    public bool Active
    {
        get => _active;
        set { _active = value; IsHitTestVisible = value; InvalidateVisual(); }
    }

    public CropLayer()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public void SetCrop(Rect? r)
    {
        Crop = r is { } v && (v.Width < VideoSize.Width - 1 || v.Height < VideoSize.Height - 1) ? Clamp(v) : null;
        InvalidateVisual();
        CropChanged?.Invoke();
    }

    private double Scale => Math.Min(ActualWidth / VideoSize.Width, ActualHeight / VideoSize.Height);
    private Vector Offset => new((ActualWidth - VideoSize.Width * Scale) / 2, (ActualHeight - VideoSize.Height * Scale) / 2);
    private Point ToScreen(Point v) => new(Offset.X + v.X * Scale, Offset.Y + v.Y * Scale);
    private Point ToVideo(Point s) => new(Math.Clamp((s.X - Offset.X) / Scale, 0, VideoSize.Width), Math.Clamp((s.Y - Offset.Y) / Scale, 0, VideoSize.Height));
    private Rect Full => new(0, 0, VideoSize.Width, VideoSize.Height);
    private Rect Current => Crop ?? Full;

    protected override void OnRender(DrawingContext dc)
    {
        if (Scale <= 0 || double.IsNaN(Scale) || double.IsInfinity(Scale)) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // łapie mysz w trybie kadrowania
        if (Crop == null && !_active) return;
        var video = new Rect(ToScreen(new Point(0, 0)), ToScreen(new Point(VideoSize.Width, VideoSize.Height)));
        var c = new Rect(ToScreen(Current.TopLeft), ToScreen(Current.BottomRight));
        var dim = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(video), new RectangleGeometry(c));
        dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(_active ? (byte)150 : (byte)120, 0, 0, 0)), null, dim);
        if (!_active) return;
        dc.DrawRectangle(null, new Pen(Brushes.White, 1.5), c);
        // podział na trzy (pomaga ustawić kadr)
        var thin = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1);
        for (int i = 1; i < 3; i++)
        {
            dc.DrawLine(thin, new Point(c.Left + c.Width * i / 3, c.Top), new Point(c.Left + c.Width * i / 3, c.Bottom));
            dc.DrawLine(thin, new Point(c.Left, c.Top + c.Height * i / 3), new Point(c.Right, c.Top + c.Height * i / 3));
        }
        var dark = new Pen(new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1C)), 1);
        foreach (var h in HandlePoints(c))
            dc.DrawRectangle(Brushes.White, dark, new Rect(h.X - 5, h.Y - 5, 10, 10));
        var px = Current;
        var label = new FormattedText($"{(int)px.Width} × {(int)px.Height}", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 12, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var lr = new Rect(c.Left + 6, Math.Max(video.Top + 4, c.Top + 6), label.Width + 10, label.Height + 4);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200, 0x16, 0x17, 0x1C)), null, lr, 4, 4);
        dc.DrawText(label, new Point(lr.X + 5, lr.Y + 2));
    }

    private static Point[] HandlePoints(Rect c) => new[]
    {
        c.TopLeft, new Point(c.Left + c.Width / 2, c.Top), c.TopRight, new Point(c.Right, c.Top + c.Height / 2),
        c.BottomRight, new Point(c.Left + c.Width / 2, c.Bottom), c.BottomLeft, new Point(c.Left, c.Top + c.Height / 2),
    };

    // ---------- mysz ----------

    private enum Mode { None, Move, Resize, New }
    private Mode _mode;
    private int _handle;          // 0..7 jak HandlePoints
    private Point _down;          // px obrazu
    private Rect _startRect;

    private int HitHandle(Point screen)
    {
        var c = new Rect(ToScreen(Current.TopLeft), ToScreen(Current.BottomRight));
        var hs = HandlePoints(c);
        for (int i = 0; i < hs.Length; i++)
            if (Math.Abs(hs[i].X - screen.X) <= Grab && Math.Abs(hs[i].Y - screen.Y) <= Grab) return i;
        // krawędzie
        bool inX = screen.X >= c.Left - Grab && screen.X <= c.Right + Grab, inY = screen.Y >= c.Top - Grab && screen.Y <= c.Bottom + Grab;
        if (inX && Math.Abs(screen.Y - c.Top) <= Grab) return 1;
        if (inY && Math.Abs(screen.X - c.Right) <= Grab) return 3;
        if (inX && Math.Abs(screen.Y - c.Bottom) <= Grab) return 5;
        if (inY && Math.Abs(screen.X - c.Left) <= Grab) return 7;
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!_active) return;
        var s = e.GetPosition(this);
        if (e.ClickCount == 2) { SetCrop(null); e.Handled = true; return; } // dwuklik = cały obraz
        _down = ToVideo(s);
        _startRect = Current;
        _handle = HitHandle(s);
        _mode = _handle >= 0 ? Mode.Resize : Current.Contains(_down) && Crop != null ? Mode.Move : Mode.New;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_active) return;
        var s = e.GetPosition(this);
        if (_mode == Mode.None)
        {
            int h = HitHandle(s);
            Cursor = h switch
            {
                0 or 4 => Cursors.SizeNWSE, 2 or 6 => Cursors.SizeNESW, 1 or 5 => Cursors.SizeNS, 3 or 7 => Cursors.SizeWE,
                _ => Crop != null && Current.Contains(ToVideo(s)) ? Cursors.SizeAll : Cursors.Cross,
            };
            return;
        }
        var v = ToVideo(s);
        var r = _startRect;
        switch (_mode)
        {
            case Mode.Move:
            {
                var d = v - _down;
                double x = Ranges.ClampLow(r.X + d.X, 0, VideoSize.Width - r.Width), y = Ranges.ClampLow(r.Y + d.Y, 0, VideoSize.Height - r.Height);
                Crop = new Rect(x, y, r.Width, r.Height);
                break;
            }
            case Mode.New:
                if ((v - _down).Length < 4) return;
                Crop = Clamp(new Rect(_down, v));
                break;
            case Mode.Resize:
            {
                double l = r.Left, t = r.Top, rr = r.Right, b = r.Bottom;
                if (_handle is 0 or 6 or 7) l = Math.Min(v.X, rr - MinSize);
                if (_handle is 2 or 3 or 4) rr = Math.Max(v.X, l + MinSize);
                if (_handle is 0 or 1 or 2) t = Math.Min(v.Y, b - MinSize);
                if (_handle is 4 or 5 or 6) b = Math.Max(v.Y, t + MinSize);
                Crop = Clamp(new Rect(new Point(l, t), new Point(rr, b)));
                break;
            }
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_mode == Mode.None) return;
        _mode = Mode.None;
        ReleaseMouseCapture();
        SetCrop(Crop); // za mały / cały obraz → bez kadru
        e.Handled = true;
    }

    private Rect Clamp(Rect r)
    {
        r.Intersect(Full);
        if (r.IsEmpty) return Full;
        if (r.Width < MinSize) r.Width = Math.Min(MinSize, VideoSize.Width - r.X);
        if (r.Height < MinSize) r.Height = Math.Min(MinSize, VideoSize.Height - r.Y);
        return r;
    }
}
