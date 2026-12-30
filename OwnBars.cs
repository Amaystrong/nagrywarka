using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Nagrywarka;

/// <summary>
/// 2.2.2: nasze paski (nagrywanie obrazu, nagrywanie samego dźwięku, „Nagraj” przy zaznaczaniu) nie mogą na siebie nachodzić –
/// pasek kładziony później omija te, które już są (przesunięcie w dół, a gdy brak miejsca – w górę).
/// </summary>
internal static class OwnBars
{
    private static readonly List<Window> _bars = new();

    /// <summary>Zmiana rozmiaru któregoś paska – pozostałe mogą się przestawić.</summary>
    public static event Action? Changed;

    public static void Track(Window w)
    {
        _bars.Add(w);
        w.Closed += (_, _) => { _bars.Remove(w); Changed?.Invoke(); };
        w.SizeChanged += (_, _) => Changed?.Invoke();
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Native.RECT r);

    /// <summary>Prostokąty (piksele ekranu) widocznych pasków poza <paramref name="except"/>.</summary>
    public static List<Rect> Taken(Window? except = null)
    {
        var list = new List<Rect>();
        foreach (var w in _bars)
        {
            if (w == except || !w.IsVisible) continue;
            var h = new WindowInteropHelper(w).Handle;
            if (h == IntPtr.Zero || !GetWindowRect(h, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) continue;
            list.Add(new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
        }
        return list;
    }

    /// <summary>Czy prostokąt nie nachodzi na żaden zajęty (z odstępem <paramref name="gap"/>/2).</summary>
    public static bool Clear(Rect r, IEnumerable<Rect> taken, double gap) =>
        !taken.Any(t => !t.IsEmpty && r.IntersectsWith(Rect.Inflate(t, gap / 2, gap / 2)));

    /// <summary>
    /// Pozycja jak najbliżej <paramref name="p"/> (ten sam X), w której prostokąt nie nachodzi na zajęte i mieści się w obszarze roboczym;
    /// null = nie ma takiej.
    /// </summary>
    public static Point? Avoid(Point p, Size s, Rect work, IReadOnlyCollection<Rect> taken, double gap)
    {
        if (Clear(new Rect(p, s), taken, gap)) return p;
        var ys = taken.Where(t => !t.IsEmpty).SelectMany(t => new[] { t.Bottom + gap, t.Top - gap - s.Height })
            .Where(y => y >= work.Top && y + s.Height <= work.Bottom)
            .OrderBy(y => Math.Abs(y - p.Y));
        foreach (var y in ys)
        {
            var q = new Point(p.X, Math.Round(y));
            if (Clear(new Rect(q, s), taken, gap)) return q;
        }
        return null;
    }
}
