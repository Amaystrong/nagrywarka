using System.Globalization;

namespace Nagrywarka;

/// <summary>
/// 1.8.1: zapis samego dźwięku do MP3 (nagranie dźwięku i powtórka dźwięku).
/// Domyślnie 192 kb/s stereo. Gdy plik nie zmieściłby się w limicie celu konwersji (Discord / Messenger / własny),
/// najpierw niższy bitrate (do 96 kb/s), a dopiero dłuższe nagrania – na części (każda w limicie, jak najwyższy bitrate).
/// Pliki trafiają do „Ostatnich nagrań” (%TEMP%\Nagrywarka\ostatnie), do schowka jako plik.
/// </summary>
public static class SoundExport
{
    public const int DefaultKbps = 192, MinKbps = 96;
    private static readonly int[] Steps = { 192, 160, 128, 112, 96 };
    /// <summary>Nagłówki ID3 i ramka Xing – zapas na nie w budżecie rozmiaru.</summary>
    private const long Overhead = 4096;

    public sealed record Result(IReadOnlyList<string> Files, double Seconds, int Kbps, string Summary)
    {
        public string Name => Files.Count == 1 ? Path.GetFileName(Files[0]) : $"{Path.GetFileNameWithoutExtension(Files[0]).Replace("_cz1", "")} ({Files.Count} części)";
    }

    /// <summary>Limit wg celu konwersji z ustawień; GIF – jak Discord; bez limitu – null.</summary>
    internal static SizeWindow? WindowFor(AppSettings s) => s.Window(s.Target == TargetPlatform.Gif ? TargetPlatform.Discord : s.Target);

    /// <summary>Plan: liczba części i bitrate (kb/s) dla nagrania o długości <paramref name="seconds"/>.</summary>
    internal static (int Parts, int Kbps) Plan(double seconds, SizeWindow? w)
    {
        if (w == null || seconds <= 0) return (1, DefaultKbps);
        double KbpsFor(double d) => (w.Target - Overhead) * 8 / d / 1000;
        int parts = 1;
        if (KbpsFor(seconds) < MinKbps)
            parts = (int)Math.Ceiling(seconds / ((w.Target - Overhead) * 8.0 / (MinKbps * 1000)));
        double max = KbpsFor(seconds / parts);
        int kbps = Steps.FirstOrDefault(k => k <= max, MinKbps);
        return (parts, kbps);
    }

    /// <summary>
    /// Koduje dźwięk do MP3. inputs: pliki WAV z przesunięciem początku (s) – kilka = zmiksowane (dźwięk komputera + mikrofon).
    /// </summary>
    public static async Task<Result> ToMp3Async(IReadOnlyList<(string Wav, double Offset)> inputs, double seconds, AppSettings s,
        string baseName, DateTime when, CancellationToken ct = default)
    {
        if (inputs.Count == 0 || seconds < 0.05) throw new InvalidOperationException("Nagranie dźwięku jest puste.");
        var w = WindowFor(s);
        var (parts, kbps) = Plan(seconds, w);
        var first = TempFiles.NewClipboardFile(parts > 1 ? "_cz1" : "", ".mp3", baseName, when);
        var dir = Path.GetDirectoryName(first)!;
        var files = new List<string>();
        int used = kbps;
        try
        {
            double partLen = seconds / parts;
            for (int k = 0; k < parts; k++)
            {
                var file = k == 0 ? first : Path.Combine(dir, Path.GetFileName(first).Replace("_cz1.mp3", $"_cz{k + 1}.mp3"));
                double start = k * partLen;
                double len = k == parts - 1 ? seconds - start : partLen;
                int br = kbps;
                while (true)
                {
                    await EncodeAsync(inputs, start, len, br, file, when, parts > 1 ? $" (część {k + 1} z {parts})" : "", ct);
                    long size = new FileInfo(file).Length;
                    if (w == null || size <= w.Safe) break;
                    int idx = Array.IndexOf(Steps, br);
                    if (idx < 0 || idx == Steps.Length - 1) throw new InvalidOperationException("Plik dźwięku nie mieści się w limicie.");
                    Log.Write($"dźwięk: {size} B > {w.Safe} B przy {br} kb/s – niżej");
                    br = Steps[idx + 1];
                }
                used = Math.Min(used, br);
                files.Add(file);
            }
        }
        catch
        {
            try { Directory.Delete(dir, true); } catch { }
            throw;
        }
        var summary = $"Dźwięk MP3 · {Length(seconds)} · {used} kb/s" + (parts > 1 ? $" · {parts} części" : "");
        RecentFiles.Register(files, summary);
        Log.Write($"dźwięk: zapisano {seconds:0.00} s → {files.Count} plik(i), {used} kb/s, {files.Sum(f => new FileInfo(f).Length)} B, {string.Join(", ", files.Select(Path.GetFileName))}");
        return new Result(files, seconds, used, summary);
    }

    private static async Task EncodeAsync(IReadOnlyList<(string Wav, double Offset)> inputs, double start, double len, int kbps,
        string output, DateTime when, string partNote, CancellationToken ct)
    {
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        foreach (var (wav, off) in inputs)
            args.AddRange(new[] { "-ss", FFmpeg.Inv(off + start, "0.000"), "-t", FFmpeg.Inv(len, "0.000"), "-i", wav });
        if (inputs.Count > 1)
        {
            // jak ścieżka „mix” w nagraniu (1.8.0): suma bez ściszania, ogranicznik zamiast przesterowania
            var ins = string.Concat(Enumerable.Range(0, inputs.Count).Select(i => $"[{i}:a]"));
            args.AddRange(new[] { "-filter_complex", $"{ins}amix=inputs={inputs.Count}:duration=longest:normalize=0,alimiter=limit=0.95:level=disabled[a]", "-map", "[a]" });
        }
        else args.AddRange(new[] { "-map", "0:a:0" });
        args.AddRange(new[]
        {
            "-ac", "2", "-ar", "48000", "-c:a", "libmp3lame", "-b:a", $"{kbps}k",
            "-id3v2_version", "3", "-metadata", $"title=Nagrywarka – dźwięk {when:yyyy-MM-dd HH:mm}{partNote}",
            "-t", FFmpeg.Inv(len, "0.000"), output,
        });
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args, ct);
        if (r.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
            throw new InvalidOperationException("Nie udało się zapisać MP3.\n" + r.StdErr.Trim());
    }

    /// <summary>Np. „0:42”, „5:00”, „1:02:03”.</summary>
    public static string Length(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }
}
