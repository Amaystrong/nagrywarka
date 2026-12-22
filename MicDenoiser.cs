using System.Globalization;

namespace Nagrywarka;

/// <summary>
/// 1.8.0: odszumianie mikrofonu po nagraniu. Surowa ścieżka mikrofonu w nagraniu zostaje nietknięta – wynik idzie
/// do osobnego pliku WAV w folderze sesji (można porównać wł./wył.). Metody, od najlepszej:
///  1. DeepFilterNet (deep-filter.exe + model, w folderze ffmpeg\deepfilter) – sieć neuronowa, najlepsza na mowę,
///  2. RNNoise (filtr arnndn w FFmpeg + model .rnnn w ffmpeg\rnnoise),
///  3. bez dodatkowych plików: filtr afftdn z FFmpeg (słabszy, ale zawsze dostępny).
/// Potem łagodne wyrównanie głośności (dynaudnorm). Siła 0–100 %: domieszka oryginału (100 % = tylko odszumiony).
/// </summary>
public static class MicDenoiser
{
    public enum Method { DeepFilterNet, RNNoise, Basic }

    private static string Dir => Path.GetDirectoryName(FFmpeg.FfmpegPath ?? "") ?? "";
    internal static string DeepFilterExe => Path.Combine(Dir, "deepfilter", "deep-filter.exe");
    internal static string DeepFilterModel => Path.Combine(Dir, "deepfilter", "DeepFilterNet3_onnx.tar.gz");
    internal static string RnnModel => Path.Combine(Dir, "rnnoise", "sh.rnnn");

    public static Method Best =>
        File.Exists(DeepFilterExe) && File.Exists(DeepFilterModel) ? Method.DeepFilterNet
        : File.Exists(RnnModel) ? Method.RNNoise : Method.Basic;

    public static string Describe(Method m) => m switch
    {
        Method.DeepFilterNet => "DeepFilterNet",
        Method.RNNoise => "RNNoise",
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

        string clean;
        progress?.Report($"Odszumiam ({Describe(method)})…");
        string s = strength.ToString("0.###", CultureInfo.InvariantCulture);
        switch (method)
        {
            case Method.DeepFilterNet:
            {
                var outDir = Path.Combine(dir, "deepfilter_wynik");
                Directory.CreateDirectory(outDir);
                var r = await FFmpeg.RunAsync(DeepFilterExe, new[] { "-m", DeepFilterModel, "-o", outDir, raw }, ct);
                var df = Path.Combine(outDir, Path.GetFileName(raw));
                if (r.ExitCode != 0 || !File.Exists(df))
                {
                    Log.Write("odszumianie: DeepFilterNet nie zadziałał – RNNoise / podstawowe. " + r.StdErr.Split('\n').FirstOrDefault());
                    return await DenoiseAsync(recording, micTrack, strength, File.Exists(RnnModel) ? Method.RNNoise : Method.Basic, progress, ct);
                }
                // siła: domieszka oryginału (DeepFilterNet nie ma płynnej regulacji w CLI)
                clean = Path.Combine(dir, $"mikrofon_df.wav");
                File.Move(df, clean, true);
                var mixed = result + ".tmp.wav";
                await Run(ct, "-y", "-hide_banner", "-loglevel", "error", "-i", clean, "-i", raw, "-filter_complex",
                    $"[0:a]volume={s}[c];[1:a]volume={(1 - strength).ToString("0.###", CultureInfo.InvariantCulture)}[r];[c][r]amix=inputs=2:normalize=0:duration=first,{Leveling}",
                    "-c:a", "pcm_s16le", mixed);
                File.Move(mixed, result, true);
                return result;
            }
            case Method.RNNoise:
            {
                var model = RnnModel.Replace("\\", "/").Replace(":", "\\\\:");
                var tmp = result + ".tmp.wav";
                await Run(ct, "-y", "-hide_banner", "-loglevel", "error", "-i", raw, "-af", $"arnndn=m='{model}':mix={s},{Leveling}", "-c:a", "pcm_s16le", tmp);
                File.Move(tmp, result, true);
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
                    $"highpass=f=80,afftdn=nr={nr1}:nf=-30:tn=1,afftdn=nr={nr2}:nf=-40,{Leveling}", "-c:a", "pcm_s16le", tmp);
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
