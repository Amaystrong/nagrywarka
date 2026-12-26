using System.Globalization;

namespace Nagrywarka;

/// <summary>2.1.0: wycięty fragment ze środka – sekundy na osi źródła, [Start, End).</summary>
public readonly record struct TimeRange(double Start, double End)
{
    public double Length => End - Start;
}

/// <summary>
/// 2.1.0: wycinanie fragmentów ze środka. Wszystkie czasy wycięć są na osi źródła (jak rysunki, rozmycia i przybliżenia),
/// więc te liczą się dalej po staremu – wycięcie działa na samym końcu (po nich), przed przyspieszeniem i skalowaniem.
/// Oś „po wycięciu” (kept) = sekundy od początku przycięcia z pominięciem wyciętych kawałków.
/// </summary>
public static class Cuts
{
    /// <summary>Krótszych kawałków nie ma sensu wycinać ani zostawiać (mniej niż klatka przy 50 kl./s).</summary>
    public const double MinPiece = 0.02;

    /// <summary>Wycięcia w zakresie [lo, hi], względem lo, posortowane i scalone; pomija okruchy krótsze niż MinPiece.</summary>
    public static List<TimeRange> Local(IEnumerable<TimeRange>? cuts, double lo, double hi)
    {
        var res = new List<TimeRange>();
        if (cuts == null) return res;
        foreach (var c in cuts.Select(c => new TimeRange(Math.Max(c.Start, lo) - lo, Math.Min(c.End, hi) - lo))
                     .Where(c => c.Length >= MinPiece).OrderBy(c => c.Start))
        {
            if (res.Count > 0 && c.Start <= res[^1].End + 1e-6)
                res[^1] = new TimeRange(res[^1].Start, Math.Max(res[^1].End, c.End));
            else res.Add(c);
        }
        double len = hi - lo;
        // resztki krótsze niż MinPiece między wycięciami / przy brzegach też idą do wycięcia (nie zostaje jedna klatka)
        for (int i = res.Count - 1; i > 0; i--)
            if (res[i].Start - res[i - 1].End < MinPiece) { res[i - 1] = new TimeRange(res[i - 1].Start, res[i].End); res.RemoveAt(i); }
        if (res.Count > 0 && res[0].Start < MinPiece) res[0] = new TimeRange(0, res[0].End);
        if (res.Count > 0 && len - res[^1].End < MinPiece) res[^1] = new TimeRange(res[^1].Start, len);
        return res;
    }

    /// <summary>Scala listę wycięć (oś źródła) – do zapisu w edytorze.</summary>
    public static List<TimeRange> Merge(IEnumerable<TimeRange> cuts, double duration) => Local(cuts, 0, duration);

    public static double Removed(IReadOnlyList<TimeRange> local) => local.Sum(c => c.Length);

    /// <summary>Zostające kawałki (względem lo) przy długości len.</summary>
    public static List<TimeRange> Kept(IReadOnlyList<TimeRange> local, double len)
    {
        var res = new List<TimeRange>();
        double at = 0;
        foreach (var c in local)
        {
            if (c.Start > at) res.Add(new TimeRange(at, c.Start));
            at = Math.Max(at, c.End);
        }
        if (len > at) res.Add(new TimeRange(at, len));
        return res;
    }

    /// <summary>
    /// Czas na osi po wycięciu → czas lokalny (od lo). Na granicy wycięcia daje jego początek – kawałek przed nim kończy się
    /// tutaj, a kawałek od tego miejsca i tak zaczyna się za wycięciem (wycięcie wypada wtedy na jego początku).
    /// </summary>
    public static double KeptToLocal(IReadOnlyList<TimeRange> local, double kept)
    {
        double t = kept;
        foreach (var c in local)
        {
            if (t <= c.Start + 1e-9) return t;
            t += c.Length;
        }
        return t;
    }

    /// <summary>Czas lokalny (od lo) → oś po wycięciu (w wyciętym kawałku: miejsce sklejenia).</summary>
    public static double LocalToKept(IReadOnlyList<TimeRange> local, double t)
    {
        double removed = 0;
        foreach (var c in local)
        {
            if (t <= c.Start) break;
            removed += Math.Min(t, c.End) - c.Start;
        }
        return t - removed;
    }

    /// <summary>Na podglądzie: gdzie grać dalej, gdy t (oś źródła) wpada w wycięty kawałek; null = nie wpada.</summary>
    public static double? SkipTo(IEnumerable<TimeRange>? cuts, double t, double lead = 0)
    {
        if (cuts == null) return null;
        foreach (var c in cuts.OrderBy(c => c.Start))
            if (t >= c.Start - lead && t < c.End) return c.End;
        return null;
    }

    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Klatki mają czasy na siatce 1/fps – 1 ms zapasu, żeby klatka dokładnie na początku wycięcia też wypadła.</summary>
    private const double Eps = 0.001;

    /// <summary>Filtr obrazu: usuwa klatki z wycięć i przesuwa resztę (czasy z sumy długości wcześniejszych wycięć).</summary>
    public static string VideoFilter(IReadOnlyList<TimeRange> local)
    {
        var drop = string.Join("+", local.Select(c => $"gte(t,{N(c.Start - Eps)})*lt(t,{N(c.End - Eps)})"));
        var shift = string.Join("+", local.Select(c => $"gte(T,{N(c.End - Eps)})*{N(c.Length)}"));
        return $"select='not({drop})',setpts='PTS-({shift})/TB'";
    }

    /// <summary>Ściszenie przy każdym sklejeniu (6 ms w dół i 6 ms w górę) – bez trzasków, a czas zostaje co do próbki.</summary>
    public const double FadeSeconds = 0.006;

    /// <summary>
    /// Graf dźwięku: kawałki co do próbki (atrim), łagodne wejście / wyjście przy sklejeniach, sklejenie (concat).
    /// <paramref name="src"/> – etykieta wejścia, wynik w <paramref name="outLabel"/> (bez średnika na końcu).
    /// </summary>
    public static string AudioGraph(IReadOnlyList<TimeRange> local, double len, string src, string outLabel, string? post)
    {
        var kept = Kept(local, len);
        var sb = new System.Text.StringBuilder();
        string tail = post != null ? "," + post : "";
        if (kept.Count == 0) kept.Add(new TimeRange(0, Math.Min(len, MinPiece)));
        if (kept.Count == 1)
        {
            var k = kept[0];
            return $"{src}atrim=start={N(k.Start)}:end={N(k.End)},asetpts=PTS-STARTPTS{tail}{outLabel}";
        }
        sb.Append($"{src}asplit={kept.Count}");
        for (int i = 0; i < kept.Count; i++) sb.Append($"[cs{i}]");
        sb.Append(';');
        for (int i = 0; i < kept.Count; i++)
        {
            var k = kept[i];
            sb.Append($"[cs{i}]atrim=start={N(k.Start)}:end={N(k.End)},asetpts=PTS-STARTPTS");
            double f = Math.Min(FadeSeconds, k.Length / 3);
            if (i > 0) sb.Append($",afade=t=in:st=0:d={N(f)}");
            if (i < kept.Count - 1) sb.Append($",afade=t=out:st={N(k.Length - f)}:d={N(f)}");
            sb.Append($"[ck{i}];");
        }
        for (int i = 0; i < kept.Count; i++) sb.Append($"[ck{i}]");
        sb.Append($"concat=n={kept.Count}:v=0:a=1{tail}{outLabel}");
        return sb.ToString();
    }

    /// <summary>Opis do logu: „3 wycięte fragmenty (12,4 s)”.</summary>
    public static string Describe(IReadOnlyList<TimeRange> local)
    {
        int n = local.Count;
        string word = n == 1 ? "wycięty fragment" : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? "wycięte fragmenty" : "wyciętych fragmentów";
        return $"{n} {word} ({Removed(local).ToString("0.0", CultureInfo.CurrentCulture)} s)";
    }
}
