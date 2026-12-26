using System.Globalization;

namespace Nagrywarka;

/// <summary>
/// Próbka ruchu przed konwersją (1.7.7): kilka krótkich fragmentów przyciętego klipu (z kadrem, rysunkami i przyspieszeniem)
/// kodowanych szybko w stałej jakości. Z wielkości wyniku wiadomo, ile danych naprawdę potrzebuje ten film:
/// spokojny poradnik – mało (zostaje ostry w pełnej rozdzielczości), ruch jak w grze – dużo (lepiej mniejsza rozdzielczość
/// niż rozmyte bloki). Wynik to mnożnik progu ostrości (1 = jak w 1.7.6), ograniczony do 0,5–1:
/// tylko łagodzi próg dla spokojnego obrazu; przy ruchu zostaje jak w 1.7.6 (podwyższanie progu w testach pogarszało wynik).
/// Gdy próbka się nie uda albo klip jest krótki, wraca null i działają stare reguły.
/// </summary>
public static class MotionSampler
{
    public const double MinSeconds = 20;           // krótsze klipy: próbka by się nie opłaciła
    private const double SampleSeconds = 2;
    private static readonly double[] Positions = { 0.2, 0.5, 0.8 };
    public const double MinFactor = 0.5, MaxFactor = 1.0;

    /// <summary>
    /// Bity na piksel na klatkę przy stałej jakości dla „przeciętnego” nagrania ekranu (zmierzone na mieszanym materiale
    /// testowym: pół poradnika, pół ruchu) – punkt odniesienia, przy którym mnożnik = 1.
    /// </summary>
    internal static double ReferenceBpp => 0.080;

    /// <summary>Ostatnio zmierzone bity na piksel (do testów kalibracji).</summary>
    internal static double LastRawBpp;

    /// <summary>
    /// Szybki enkoder do próbki: zawsze H.264 w stałej jakości (CQ/CRF 20) – miara „jak trudny jest obraz”, ta sama
    /// dla każdego kodeka wyniku (skale CQ różnych kodeków nie są porównywalne).
    /// </summary>
    private static async Task<string[]> EncoderArgsAsync()
    {
        if (await FFmpeg.EncoderWorksAsync("h264_nvenc"))
            return new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "20", "-b:v", "0" };
        // bez NVIDII: x264 w tym samym CRF daje porównywalną miarę „ile danych potrzeba”
        return new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "20" };
    }

    /// <summary>Mnożnik progu ostrości dla tego klipu albo null (za krótki / błąd / anulowano).</summary>
    public static async Task<double?> FactorAsync(ConvertRequest req, CancellationToken ct)
    {
        double len = req.Length; // 2.1.0: bez wyciętych fragmentów
        if (len < MinSeconds) return null;
        try
        {
            var info = await MediaInfo.ProbeAsync(req.Input, ct);
            int w = req.Crop?.W ?? info.Width, h = req.Crop?.H ?? info.Height;
            double fps = 30;
            var enc = await EncoderArgsAsync();
            var dir = Path.Combine(TempFiles.Root, "probki");
            Directory.CreateDirectory(dir);
            var bpps = new List<double>();
            foreach (var pos in Positions)
            {
                ct.ThrowIfCancellationRequested();
                double at = (len - SampleSeconds) * pos;
                var part = req with { TrimStart = req.KeptToSource(at), TrimEnd = req.KeptToSource(at + SampleSeconds * req.Speed) };
                var outFile = Path.Combine(dir, Guid.NewGuid().ToString("N")[..8] + ".mp4");
                var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats" };
                VideoConverter.AddInputAndGraph(args, part, $"scale=trunc(iw/2)*2:trunc(ih/2)*2,fps={FFmpeg.Inv(fps)}", false);
                args.AddRange(enc);
                args.AddRange(new[] { "-pix_fmt", "yuv420p", "-an", outFile });
                var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args, ct);
                try
                {
                    if (r.ExitCode != 0 || !File.Exists(outFile)) return null;
                    double kbits = new FileInfo(outFile).Length * 8 / 1000.0;
                    double secs = await FFmpeg.GetDurationAsync(outFile, ct);
                    if (secs < 0.5) return null;
                    bpps.Add(kbits * 1000 / secs / (w * (double)h * fps));
                }
                finally { try { File.Delete(outFile); } catch { } }
            }
            // ostrożnie: bardziej „ruchliwe” fragmenty ważą więcej (średnia z mediany i maksimum)
            bpps.Sort();
            double need = (bpps[bpps.Count / 2] + bpps[^1]) / 2;
            LastRawBpp = need;
            // pierwiastek: łagodnie – próg zmienia się wolniej niż trudność obrazu (pętla prób i tak pilnuje rozmiaru)
            return Math.Clamp(Math.Sqrt(need / ReferenceBpp), MinFactor, MaxFactor);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Write("próbka ruchu: " + ex.Message); return null; }
    }

    public static string Describe(double? f) => f switch
    {
        null => "",
        < 0.7 => "spokojny obraz",
        > 1.3 => "dużo ruchu",
        _ => "średnio dużo ruchu",
    };
}
