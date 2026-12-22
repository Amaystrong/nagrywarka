using System.Globalization;

namespace Nagrywarka;

/// <summary>
/// 1.8.0: odszumianie mikrofonu po nagraniu. Surowa ścieżka mikrofonu w nagraniu zostaje nietknięta – wynik idzie
/// do osobnego pliku WAV w folderze sesji (można porównać wł./wył.). Metody, od najlepszej:
///  1. DeepFilterNet 0.5.6 (ffmpeg\deepfilter\deep-filter.exe, model DeepFilterNet3 wbudowany w plik) – sieć neuronowa,
///     najlepsza na mowę; osobny krótki proces (zamykany razem z programem), opóźnienie modelu wyrównane (-D),
///  2. bez dodatkowych plików: filtr afftdn z FFmpeg (słabszy, ale zawsze dostępny).
/// Potem łagodne wyrównanie głośności (dynaudnorm). Siła 10–100 %: o ile dB najwyżej ściszyć szum (100 % = bez ograniczenia).
/// Gdy DeepFilterNet nie wystartuje albo się wysypie – zostaje metoda podstawowa.
/// </summary>
public static class MicDenoiser
{
    public enum Method { DeepFilterNet, Basic }

    private static string Dir => Path.GetDirectoryName(FFmpeg.FfmpegPath ?? "") ?? "";
    internal static string DeepFilterExe => Path.Combine(Dir, "deepfilter", "deep-filter.exe");
    /// <summary>Tylko testy: udawany brak / uszkodzenie DeepFilterNet.</summary>
    internal static string? TestDeepFilterExe;
    private static string DfExe => TestDeepFilterExe ?? DeepFilterExe;

    public static Method Best => File.Exists(DfExe) ? Method.DeepFilterNet : Method.Basic;

    /// <summary>Siła → limit ściszenia szumu w dB dla DeepFilterNet (-a): 10 % ≈ 11 dB, 70 % ≈ 40 dB, 100 % = bez limitu.</summary>
    internal static double AttenLimitDb(double strength) => strength >= 0.995 ? 100 : 6 + 48 * Math.Clamp(strength, 0, 1);

    public static string Describe(Method m) => m switch
    {
        Method.DeepFilterNet => "DeepFilterNet",
        _ => "podstawowe (FFmpeg)",
    };

    /// <summary>
    /// Odszumiona ścieżka mikrofonu (cały plik, 48 kHz mono WAV) – z pamięci podręcznej w folderze sesji, gdy już jest.
    /// </summary>
    public static async Task<string> DenoiseAsync(string recording, int micTrack, double strength, Method? force = null,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var method = force ?? Best;
        strength = Math.Clamp(strength, 0, 1);
        var dir = Path.GetDirectoryName(recording)!;
        string tag = $"{method}_{(int)Math.Round(strength * 100)}";
        var result = Path.Combine(dir, $"mikrofon_odszumiony_{tag}.wav");
        if (File.Exists(result) && new FileInfo(result).Length > 44) return result;

        var raw = Path.Combine(dir, "mikrofon_surowy.wav");
        if (!File.Exists(raw))
        {
            progress?.Report("Odczytuję mikrofon…");
            await Run(ct, "-y", "-hide_banner", "-loglevel", "error", "-i", recording, "-map", $"0:a:{micTrack}", "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", raw + ".tmp.wav");
            File.Move(raw + ".tmp.wav", raw, true);
        }

        progress?.Report($"Odszumiam ({Describe(method)})…");
        switch (method)
        {
            case Method.DeepFilterNet:
            {
                var outDir = Path.Combine(dir, "deepfilter_wynik");
                Directory.CreateDirectory(outDir);
                var df = Path.Combine(outDir, Path.GetFileName(raw));
                if (File.Exists(df)) File.Delete(df);
                string? why = null;
                try
                {
                    // -D: wyrównanie opóźnienia (STFT + podgląd modelu) – mikrofon zostaje równo z obrazem; -a: siła
                    var r = await FFmpeg.RunAsync(DfExe, new[] { "-D", "-a", AttenLimitDb(strength).ToString("0.#", CultureInfo.InvariantCulture), "-o", outDir, raw }, ct);
                    if (r.ExitCode != 0 || !File.Exists(df)) why = $"kod {r.ExitCode}: " + r.StdErr.Trim().Split('\n').LastOrDefault();
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { why = ex.Message; } // nie wystartował (brak pliku, zablokowany, zła architektura)
                if (why != null)
                {
                    Log.Write("odszumianie: DeepFilterNet nie zadziałał – podstawowe. " + why);
                    return await DenoiseAsync(recording, micTrack, strength, Method.Basic, progress, ct);
                }
                // wynik ma mieć tę samą długość co surowy mikrofon (apad/atrim pilnują co do próbki) + wyrównanie głośności
                var tmp = result + ".tmp.wav";
                var rawDur = await FFmpeg.GetDurationAsync(raw, ct);
                await Run(ct, "-y", "-hide_banner", "-loglevel", "error", "-i", df, "-af",
                    $"apad,atrim=end={rawDur.ToString("0.######", CultureInfo.InvariantCulture)},{Leveling}", "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", tmp);
                File.Move(tmp, result, true);
                try { File.Delete(df); } catch { }
                return result;
            }
            default:
            {
                // afftdn: redukcja szumu do ~30 dB przy 100 %; śledzenie poziomu szumu (tn) dla szumu, który się zmienia
                // dwa przejścia: najpierw mocno z progiem szumu −30 dB (śledzony), potem doczyszczenie; siła skaluje oba
                var nr1 = (10 + 30 * strength).ToString("0.#", CultureInfo.InvariantCulture);
                var nr2 = (5 + 15 * strength).ToString("0.#", CultureInfo.InvariantCulture);
                var tmp = result + ".tmp.wav";
                await Run(ct, "-y", "-hide_banner", "-loglevel", "error", "-i", raw, "-af",
                    // każdy afftdn opóźnia o 1200 próbek (25 ms przy 48 kHz) – dopełnienie na końcu i ucięcie początku
                    // zostawia mikrofon równo z obrazem (bez tego 2 przejścia = 50 ms spóźnienia)
                    $"apad=pad_len=2400,highpass=f=80,afftdn=nr={nr1}:nf=-30:tn=1,afftdn=nr={nr2}:nf=-40,atrim=start_sample=2400,asetpts=PTS-STARTPTS,{Leveling}",
                    "-c:a", "pcm_s16le", tmp);
                File.Move(tmp, result, true);
                return result;
            }
        }
    }

    /// <summary>Łagodne wyrównanie głośności mowy (bez „pompowania”: długie okno, mały maks. wzmocnienie).</summary>
    private static string Leveling => TestSkipLeveling ? "anull" : "dynaudnorm=f=500:g=31:p=0.9:m=6";
    /// <summary>Tylko testy: bez wyrównania głośności (żeby zmierzyć samo odszumianie).</summary>
    internal static bool TestSkipLeveling;

    private static async Task Run(CancellationToken ct, params string[] args)
    {
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args, ct);
        if (r.ExitCode != 0) throw new InvalidOperationException("Odszumianie nie powiodło się.\n" + r.StdErr.Trim());
    }
}
