using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Nagrywarka;

/// <summary>Wyszukiwanie i uruchamianie ffmpeg/ffprobe (jak w .bat: najpierw obok programu, potem PATH).</summary>
public static class FFmpeg
{
    public static string? FfmpegPath { get; private set; }
    public static string? FfprobePath { get; private set; }

    public static bool Available => FfmpegPath != null && FfprobePath != null;

    public static void Locate()
    {
        FfmpegPath = Find("ffmpeg.exe");
        FfprobePath = Find("ffprobe.exe");
    }

    private static string? Find(string exe)
    {
        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[] { Path.Combine(baseDir, "ffmpeg", exe), Path.Combine(baseDir, exe) })
            if (File.Exists(candidate)) return candidate;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args, bool redirectStdin = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public sealed record RunResult(int ExitCode, string StdOut, string StdErr);

    /// <summary>Uruchamia proces i czeka na koniec. onStdoutLine dostaje linie z -progress pipe:1.</summary>
    public static async Task<RunResult> RunAsync(string exe, IEnumerable<string> args,
        CancellationToken ct = default, Action<string>? onStdoutLine = null)
    {
        var temp = new List<string>();
        try { return await RunCoreAsync(exe, LongGraphsToFiles(args, temp), ct, onStdoutLine); }
        finally { foreach (var f in temp) try { File.Delete(f); } catch { } }
    }

    /// <summary>
    /// 1.9.0: bardzo długi graf filtrów (np. tor przybliżenia) przekracza limit wiersza poleceń Windows (32 767 znaków) –
    /// zapisujemy go do pliku i podajemy jako „-/filter_complex plik” (FFmpeg czyta wartość opcji z pliku).
    /// </summary>
    internal static List<string> LongGraphsToFiles(IEnumerable<string> args, List<string> temp)
    {
        var list = args.ToList();
        for (int i = 0; i + 1 < list.Count; i++)
        {
            if (list[i] is not ("-vf" or "-filter_complex" or "-af" or "-filter:v") || list[i + 1].Length < 6000) continue;
            var f = Path.Combine(Path.GetTempPath(), $"nagrywarka_graf_{Guid.NewGuid():N}.txt");
            File.WriteAllText(f, list[i + 1], new UTF8Encoding(false));
            temp.Add(f);
            list[i] = "-/" + list[i].TrimStart('-');
            list[i + 1] = f;
        }
        return list;
    }

    private static async Task<RunResult> RunCoreAsync(string exe, IEnumerable<string> args, CancellationToken ct, Action<string>? onStdoutLine)
    {
        using var p = new Process { StartInfo = StartInfo(exe, args), EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stdout) stdout.AppendLine(e.Data);
            onStdoutLine?.Invoke(e.Data);
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderr) stderr.AppendLine(e.Data);
        };
        p.Start();
        KillOnExitJob.Add(p); // ffmpeg / ffprobe nie zostaną w tle po zamknięciu programu
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw;
        }
        p.WaitForExit(); // dopróżnia bufory zdarzeń
        return new RunResult(p.ExitCode, stdout.ToString(), stderr.ToString());
    }

    public static async Task<double> GetDurationAsync(string file, CancellationToken ct = default)
    {
        var r = await RunAsync(FfprobePath!, new[]
        {
            "-v", "error", "-show_entries", "format=duration",
            "-of", "default=noprint_wrappers=1:nokey=1", file
        }, ct);
        var text = r.StdOut.Trim().Split('\n').FirstOrDefault()?.Trim() ?? "";
        if (r.ExitCode != 0 || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            throw new InvalidOperationException("Nie udało się odczytać czasu filmu.\n" + r.StdErr);
        return d;
    }

    /// <summary>Szerokość i wysokość pierwszego strumienia wideo (null, gdy nie da się odczytać).</summary>
    public static async Task<(int W, int H)?> GetVideoSizeAsync(string file, CancellationToken ct = default)
    {
        var r = await RunAsync(FfprobePath!, new[]
        {
            "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0:s=x", file
        }, ct);
        var parts = r.StdOut.Trim().Split('x');
        if (r.ExitCode == 0 && parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h)) return (w, h);
        return null;
    }

    public static async Task<bool> HasAudioAsync(string file, CancellationToken ct = default)
    {
        var r = await RunAsync(FfprobePath!, new[]
        {
            "-v", "error", "-select_streams", "a", "-show_entries", "stream=index",
            "-of", "csv=p=0", file
        }, ct);
        return r.ExitCode == 0 && r.StdOut.Trim().Length > 0;
    }

    private static readonly Dictionary<string, bool> EncoderCache = new();

    /// <summary>
    /// Sprawdza, czy enkoder naprawdę działa (krótkie próbne kodowanie), a nie tylko czy jest na liście.
    /// Np. av1_nvenc jest w każdym buildzie ffmpeg, ale działa tylko na RTX 40xx i nowszych.
    /// </summary>
    public static async Task<bool> EncoderWorksAsync(string encoder)
    {
        lock (EncoderCache)
            if (EncoderCache.TryGetValue(encoder, out var cached)) return cached;

        var r = await RunAsync(FfmpegPath!, new[]
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=0.3",
            // AMF / Quick Sync przyjmują NV12, reszta YUV420P
            "-c:v", encoder, "-pix_fmt", encoder.EndsWith("_amf") || encoder.EndsWith("_qsv") ? "nv12" : "yuv420p",
            "-f", "null", "-"
        });
        var ok = r.ExitCode == 0;
        lock (EncoderCache) EncoderCache[encoder] = ok;
        SaveEncoderCache();
        return ok;
    }

    // ---- 1.7.7: wynik sprawdzenia enkoderów zapamiętany na dysku ----
    // Ważny, dopóki nie zmieni się FFmpeg (rozmiar i data pliku) ani sterownik karty graficznej (wersje z rejestru).
    private static string CacheFile => Path.Combine(Path.GetDirectoryName(AppSettings.FilePath)!, "enkodery.json");
    private static string? _cacheKey;

    private static string CacheKey()
    {
        if (_cacheKey != null) return _cacheKey;
        var sb = new System.Text.StringBuilder();
        try { var fi = new FileInfo(FfmpegPath!); sb.Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks); } catch { sb.Append('?'); }
        try
        {
            // klasa „Display adapters” – każda karta ma podklucz 0000, 0001… z DriverVersion
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
                foreach (var name in cls.GetSubKeyNames().Where(n => n.All(char.IsDigit)).OrderBy(n => n))
                {
                    using var k = cls.OpenSubKey(name);
                    if (k?.GetValue("DriverVersion") is string v) sb.Append('|').Append(k.GetValue("DriverDesc")).Append(' ').Append(v);
                }
        }
        catch { sb.Append("|?"); }
        return _cacheKey = sb.ToString();
    }

    private sealed class EncoderCacheFile { public string Key { get; set; } = ""; public Dictionary<string, bool> Encoders { get; set; } = new(); }

    /// <summary>Wczytuje zapamiętany wynik (gdy FFmpeg i sterownik bez zmian) – wtedy konwersja nie czeka na próbne kodowania.</summary>
    public static void LoadEncoderCache()
    {
        try
        {
            if (!File.Exists(CacheFile)) return;
            var c = System.Text.Json.JsonSerializer.Deserialize<EncoderCacheFile>(File.ReadAllText(CacheFile));
            if (c == null || c.Key != CacheKey()) return;
            lock (EncoderCache) foreach (var kv in c.Encoders) EncoderCache.TryAdd(kv.Key, kv.Value);
        }
        catch { }
    }

    private static void SaveEncoderCache()
    {
        try
        {
            Dictionary<string, bool> copy;
            lock (EncoderCache) copy = new(EncoderCache);
            var json = System.Text.Json.JsonSerializer.Serialize(new EncoderCacheFile { Key = CacheKey(), Encoders = copy });
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            var tmp = CacheFile + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, CacheFile, true);
        }
        catch { }
    }

    /// <summary>
    /// Po starcie, w tle i na niskim priorytecie: sprawdza enkodery, których jeszcze nie ma w pamięci podręcznej
    /// (pierwsze uruchomienie, nowy sterownik, nowy FFmpeg). Pierwsza konwersja nie czeka wtedy ~0,5 s na próby.
    /// </summary>
    public static void ProbeEncodersInBackground()
    {
        if (FfmpegPath == null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                LoadEncoderCache();
                await Task.Delay(3000);
                foreach (var p in new[] { "av1", "hevc", "h264" })
                    foreach (var s in new[] { "nvenc", "amf", "qsv" })
                        await EncoderWorksAsync($"{p}_{s}");
                foreach (var cpu in new[] { "libsvtav1", "libx265", "libx264" }) await EncoderWorksAsync(cpu);
            }
            catch { }
        });
    }

#if DEBUG
    internal static void TestClearEncoderCache() { lock (EncoderCache) EncoderCache.Clear(); _cacheKey = null; }
    internal static string TestEncoderCacheFile => CacheFile;
    internal static void TestSetCacheKey(string? k) => _cacheKey = k;
#endif

    public static string Inv(double v, string format = "0.###") => v.ToString(format, CultureInfo.InvariantCulture);
}
