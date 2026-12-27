using System.Globalization;
using System.Text;
using System.Windows;

namespace Nagrywarka;

/// <summary>1.9.0: miejsce przybliżenia w czasie (piksele i sekundy źródła).</summary>
public sealed record ZoomFocus(double T, double X, double Y);

/// <summary>
/// 1.9.0: blok płynnego przybliżenia na osi czasu. Z kliknięć (Auto) albo dodany ręcznie (jeden punkt).
/// Wewnątrz bloku kamera najeżdża (Ramp s), przesuwa się płynnie między punktami kliknięć i odjeżdża przed końcem.
/// </summary>
public sealed class ZoomBlock
{
    public double Start { get; set; }
    public double End { get; set; }
    /// <summary>Powiększenie (2 = dwa razy).</summary>
    public double Level { get; set; } = 2;
    public List<ZoomFocus> Focus { get; set; } = new();
    public bool Auto { get; set; }

    public ZoomBlock Clone() => new() { Start = Start, End = End, Level = Level, Auto = Auto, Focus = Focus.ToList() };
}

/// <summary>
/// Tor kamery przybliżenia: prostokąt widoku (x, y, szerokość; wysokość z proporcji) w każdej chwili.
/// Klatki kluczowe połączone krzywą „smootherstep” (6u⁵ − 15u⁴ + 10u³): położenie, prędkość i przyspieszenie są ciągłe
/// (prędkość i przyspieszenie = 0 w klatkach kluczowych), więc nie ma szarpnięć. Prostokąty zawsze w granicach kadru –
/// liniowe przejście między dwoma prostokątami mieszczącymi się w kadrze też się w nim mieści.
/// Ten sam tor liczy podgląd w edytorze i wyrażenia FFmpeg (perspective) przy konwersji.
/// </summary>
public sealed class ZoomPath
{
    public const double Ramp = 0.65;      // najazd / odjazd
    public const double Pan = 0.75;       // przejazd do następnego kliknięcia
    public const double Hold = 1.4;       // po ostatnim kliknięciu
    public const double MergeGap = 2.6;   // kliknięcia bliżej niż tyle sekund = jeden blok

    /// <summary>Stan kamery: lewy górny róg i szerokość widoku w pikselach kadru.</summary>
    public readonly record struct View(double X, double Y, double W);

    private readonly List<(double T, View V)> _keys = new();
    private readonly double _fw, _fh;

    public double FrameWidth => _fw;
    public double FrameHeight => _fh;
    public IReadOnlyList<(double T, View V)> Keys => _keys;

    /// <param name="frame">Kadr w pikselach źródła (bez kadrowania = cały obraz). Punkty bloków są w układzie źródła.</param>
    public ZoomPath(IEnumerable<ZoomBlock> blocks, Rect frame)
    {
        _fw = Math.Max(2, frame.Width); _fh = Math.Max(2, frame.Height);
        var full = new View(0, 0, _fw);
        foreach (var b in blocks.Where(b => b.End - b.Start > 0.05).OrderBy(b => b.Start))
        {
            double ramp = Math.Min(Ramp, (b.End - b.Start) / 3);
            double level = Math.Clamp(b.Level, 1.05, 6);
            View Target(ZoomFocus f)
            {
                double w = _fw / level, h = _fh / level;
                double x = Ranges.ClampLow(f.X - frame.X - w / 2, 0, _fw - w), y = Ranges.ClampLow(f.Y - frame.Y - h / 2, 0, _fh - h);
                return new View(x, y, w);
            }
            var focus = b.Focus.Count > 0 ? b.Focus.OrderBy(f => f.T).ToList()
                : new List<ZoomFocus> { new(b.Start, frame.X + _fw / 2, frame.Y + _fh / 2) };
            if (_keys.Count > 0 && _keys[^1].T > b.Start) continue; // nakładające się bloki – pomijamy (oś czasu do tego nie dopuszcza)
            Add(b.Start, full);
            var cur = Target(focus[0]);
            double t = b.Start + ramp;
            Add(t, cur);
            for (int i = 1; i < focus.Count; i++)
            {
                var f = focus[i];
                if (f.T <= t || f.T >= b.End - ramp) continue;
                // martwa strefa: punkt mieści się w środkowych 70 % widoku – kamera stoi (mniej ruchu, mniej mdłości)
                double cx = f.X - frame.X, cy = f.Y - frame.Y, vh = cur.W * _fh / _fw;
                if (cx > cur.X + cur.W * 0.15 && cx < cur.X + cur.W * 0.85 && cy > cur.Y + vh * 0.15 && cy < cur.Y + vh * 0.85) continue;
                var next = Target(f);
                double depart = Math.Max(t, f.T - Pan);
                Add(depart, cur);
                Add(f.T, next);
                cur = next;
                t = f.T;
            }
            Add(Math.Max(t, b.End - ramp), cur);
            Add(b.End, full);
        }
    }

    private void Add(double t, View v)
    {
        if (_keys.Count > 0 && t < _keys[^1].T) t = _keys[^1].T;
        if (_keys.Count > 0 && Math.Abs(t - _keys[^1].T) < 1e-6) { _keys[^1] = (t, v); return; }
        _keys.Add((t, v));
    }

    public bool IsEmpty => _keys.Count == 0;

    /// <summary>smootherstep: S(0)=0, S(1)=1, S'=S''=0 na końcach.</summary>
    public static double Smooth(double u)
    {
        u = Math.Clamp(u, 0, 1);
        return u * u * u * (u * (u * 6 - 15) + 10);
    }

    /// <summary>Widok kamery w chwili t (sekundy źródła).</summary>
    public View At(double t)
    {
        if (_keys.Count == 0 || t <= _keys[0].T || t >= _keys[^1].T) return new View(0, 0, _fw);
        int i = 1;
        while (i < _keys.Count && _keys[i].T <= t) i++;
        var (ta, a) = _keys[i - 1];
        var (tb, b) = _keys[i];
        double s = Smooth((t - ta) / Math.Max(1e-9, tb - ta));
        return new View(a.X + (b.X - a.X) * s, a.Y + (b.Y - a.Y) * s, a.W + (b.W - a.W) * s);
    }

    public bool Zoomed(double t) => At(t).W < _fw - 0.01;

    /// <summary>Zakresy czasu, w których kamera nie stoi na całym kadrze (do „enable” filtra).</summary>
    public IEnumerable<(double From, double To)> ActiveRanges()
    {
        double? from = null;
        for (int i = 0; i < _keys.Count; i++)
        {
            bool full = _keys[i].V.W >= _fw - 0.01;
            if (!full && from == null) from = i > 0 ? _keys[i - 1].T : _keys[i].T;
            if (full && from != null) { yield return (from.Value, _keys[i].T); from = null; }
        }
        if (from != null) yield return (from.Value, _keys[^1].T);
    }

    // ---------- FFmpeg ----------

    private static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>
    /// Filtr perspective (przesunięcie i powiększenie z dokładnością do ułamka piksela, interpolacja dwusześcienna).
    /// Czas = numer klatki / fps (filtr nie zna „t”), dlatego przed nim stały fps. offset = przesunięcie czasu (przycięcie).
    /// Poza blokami filtr jest wyłączony (enable) – obraz przechodzi bez zmian.
    /// </summary>
    public string Filter(double fps, double offset)
    {
        string T = $"((in-1)/{N(fps)}+{N(offset)})"; // „in” liczy klatki od 1
        string Expr(Func<View, double> f)
        {
            // zagnieżdżone if-y: przed pierwszą klatką kluczową / po ostatniej – cały kadr
            var sb = new StringBuilder();
            int open = 0;
            sb.Append($"if(lt({T},{N(_keys[0].T)}),{N(f(new View(0, 0, _fw)))},");
            open++;
            for (int i = 1; i < _keys.Count; i++)
            {
                var (ta, a) = _keys[i - 1];
                var (tb, b) = _keys[i];
                double va = f(a), vb = f(b);
                string seg = Math.Abs(va - vb) < 1e-6 ? N(va)
                    : $"{N(va)}+{N(vb - va)}*st(0,clip(({T}-{N(ta)})/{N(tb - ta)},0,1))*ld(0)*ld(0)*(ld(0)*(ld(0)*6-15)+10)";
                sb.Append($"if(lt({T},{N(tb)}),{seg},");
                open++;
            }
            sb.Append(N(f(new View(0, 0, _fw))));
            sb.Append(')', open);
            return sb.ToString();
        }
        double k = _fh / _fw;
        string x = Expr(v => v.X), y = Expr(v => v.Y), r = Expr(v => v.X + v.W), bt = Expr(v => v.Y + v.W * k);
        var en = string.Join("+", ActiveRanges().Select(rg => $"between(t,{N(rg.From - offset)},{N(rg.To - offset)})"));
        return $"perspective=x0='{x}':y0='{y}':x1='{r}':y1='{y}':x2='{x}':y2='{bt}':x3='{r}':y3='{bt}'" +
               $":interpolation=cubic:sense=source:eval=frame" + (en.Length > 0 ? $":enable='{en}'" : "");
    }

    // ---------- bloki z kliknięć ----------

    /// <summary>
    /// Kliknięcia → bloki: kliknięcia bliżej niż <see cref="MergeGap"/> s = jeden blok z płynnym przejazdem;
    /// najazd kończy się w chwili pierwszego kliknięcia, odjazd zaczyna się <see cref="Hold"/> s po ostatnim.
    /// </summary>
    public static List<ZoomBlock> FromClicks(IEnumerable<(double T, double X, double Y)> clicks, double duration, double level = 2)
    {
        var list = new List<ZoomBlock>();
        ZoomBlock? cur = null;
        foreach (var c in clicks.Where(c => c.T >= 0 && c.T <= duration).OrderBy(c => c.T))
        {
            if (cur != null && c.T - cur.Focus[^1].T < MergeGap)
            {
                cur.Focus.Add(new ZoomFocus(c.T, c.X, c.Y));
                cur.End = Math.Min(duration, c.T + Hold + Ramp);
                continue;
            }
            double start = Math.Max(0, c.T - Ramp);
            if (list.Count > 0 && start < list[^1].End) start = list[^1].End; // bez nakładania
            cur = new ZoomBlock { Start = start, End = Math.Min(duration, c.T + Hold + Ramp), Level = level, Auto = true };
            cur.Focus.Add(new ZoomFocus(c.T, c.X, c.Y));
            if (cur.End - cur.Start < 0.6) { cur = null; continue; }
            list.Add(cur);
        }
        return list;
    }
}
