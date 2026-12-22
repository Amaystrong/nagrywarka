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
        return ok;
    }

#if DEBUG
    internal static void TestClearEncoderCache() { lock (EncoderCache) EncoderCache.Clear(); }
#endif

    public static string Inv(double v, string format = "0.###") => v.ToString(format, CultureInfo.InvariantCulture);
}
