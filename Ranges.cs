namespace Nagrywarka;

/// <summary>
/// 2.2.1: ograniczanie do zakresu, które nigdy nie rzuca wyjątku. Math.Clamp rzuca, gdy min &gt; max – a przy granicach
/// liczonych z odejmowania (np. koniec − długość) bywa tak o 1e-15 przez zaokrąglenie albo naprawdę (zakres krótszy niż minimum).
/// </summary>
public static class Ranges
{
    /// <summary>Gdy zakres pusty – wygrywa dolna granica (np. początek nie przed początkiem filmu).</summary>
    public static double ClampLow(double v, double lo, double hi) => Math.Max(lo, Math.Min(v, hi));
    /// <summary>Gdy zakres pusty – wygrywa górna granica (np. koniec nie za końcem filmu).</summary>
    public static double ClampHigh(double v, double lo, double hi) => Math.Min(hi, Math.Max(v, lo));

    /// <summary>
    /// Czas rysunku dopasowany do przyciętego zakresu [rs, re]: w środku, bez zmiany długości, gdy się mieści;
    /// najkrótszy 0,2 s (albo cały zakres, gdy krótszy). Zawsze rs ≤ s ≤ e ≤ re.
    /// </summary>
    public static (double S, double E) FitToRange(double start, double end, double rs, double re, double minLen = 0.2)
    {
        if (re < rs) re = rs;
        double len = Math.Min(Math.Max(minLen, end - start), re - rs);
        double s = ClampLow(start, rs, re - len);
        double e = ClampHigh(end, s + Math.Min(minLen, re - s), re);
        return (s, Math.Max(s, e));
    }
}
