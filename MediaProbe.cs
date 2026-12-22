using System.Globalization;
using System.Text.Json;

namespace Nagrywarka;

/// <summary>
/// Co jest w pliku wideo (ffprobe): czas, rozmiar obrazu PO obrocie (filmy z telefonu), kodek, dźwięk, zmienny FPS.
/// Używane przy otwieraniu istniejących plików w edytorze.
/// </summary>
public sealed record MediaInfo(double Duration, int Width, int Height, int Rotation, string Codec, string Container,
    bool HasAudio, bool VariableFps, double Fps)
{
    /// <summary>1.8.0: tytuły ścieżek dźwięku w kolejności a:0, a:1… („mix”, „system”, „mic” w nagraniach Nagrywarki).</summary>
    public IReadOnlyList<string> AudioTitles { get; init; } = Array.Empty<string>();
    public AudioTracks.Layout Tracks => AudioTracks.Read(AudioTitles);

    /// <summary>
    /// Czy podgląd (WPF MediaElement / Media Foundation) poradzi sobie z plikiem bez kopii podglądowej.
    /// Obrócone filmy MediaElement pokazuje bokiem, nietypowe kodeki i kontenery często w ogóle nie grają.
    /// </summary>
    public bool NeedsPreviewProxy =>
        Rotation != 0
        || Codec is not ("h264" or "hevc")
        || !(Container.Contains("mp4") || Container.Contains("mov"));

    public static async Task<MediaInfo> ProbeAsync(string file, CancellationToken ct = default)
    {
        var r = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[]
        {
            "-v", "error", "-print_format", "json", "-show_format", "-show_streams", file,
        }, ct);
        if (r.ExitCode != 0) throw new InvalidOperationException("To nie jest plik wideo, który da się odczytać.\n" + r.StdErr.Trim());
        using var doc = JsonDocument.Parse(r.StdOut);
        var root = doc.RootElement;
        JsonElement? video = null;
        bool audio = false;
        var titles = new List<string>();
        if (root.TryGetProperty("streams", out var streams))
            foreach (var s in streams.EnumerateArray())
            {
                var type = Str(s, "codec_type");
                // okładka (attached_pic) w pliku audio to nie wideo
                bool cover = s.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1;
                if (type == "video" && !cover && video == null) video = s;
                if (type == "audio")
                {
                    audio = true;
                    // MP4 zapisuje tytuł ścieżki jako „name” (ffprobe), inne kontenery jako „title”
                    var t = s.TryGetProperty("tags", out var at) ? (Str(at, "title") is { Length: > 0 } tt ? tt : Str(at, "name")) : "";
                    titles.Add(t);
                }
            }
        if (video is not { } v) throw new InvalidOperationException("W pliku nie ma obrazu (wideo).");

        int w = Int(v, "width"), h = Int(v, "height");
        int rot = 0;
        if (v.TryGetProperty("side_data_list", out var sdl))
            foreach (var sd in sdl.EnumerateArray())
                if (sd.TryGetProperty("rotation", out var ro) && ro.TryGetDouble(out var rv)) rot = (int)Math.Round(rv);
        if (rot == 0 && v.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rt) && int.TryParse(rt.GetString(), out var rr)) rot = rr;
        rot = ((rot % 360) + 360) % 360;
        if (rot is 90 or 270) (w, h) = (h, w); // FFmpeg obraca obraz przy dekodowaniu – rysunki i kadr liczymy w tym układzie

        double rFps = Rate(Str(v, "r_frame_rate")), avgFps = Rate(Str(v, "avg_frame_rate"));
        bool vfr = rFps > 0 && avgFps > 0 && Math.Abs(rFps - avgFps) / rFps > 0.02;

        double dur = Dbl(root.TryGetProperty("format", out var f) ? f : default, "duration");
        if (dur <= 0) dur = Dbl(v, "duration");
        if (dur <= 0) dur = await DurationByReadingAsync(file, ct); // np. webm z przeglądarki bez czasu w nagłówku
        var container = f.ValueKind == JsonValueKind.Object ? Str(f, "format_name") : "";

        return new MediaInfo(dur, w, h, rot, Str(v, "codec_name"), container, audio, vfr, avgFps > 0 ? avgFps : rFps) { AudioTitles = titles };
    }

    /// <summary>Czas, gdy nagłówek go nie podaje: przejście przez plik bez dekodowania (-c copy).</summary>
    private static async Task<double> DurationByReadingAsync(string file, CancellationToken ct)
    {
        double last = 0;
        await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-hide_banner", "-nostats", "-progress", "pipe:1", "-i", file, "-map", "0:v:0", "-c", "copy", "-f", "null", "-" }, ct,
            line => { if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us) && us > 0) last = us / 1_000_000.0; });
        if (last <= 0) throw new InvalidOperationException("Nie udało się odczytać długości filmu.");
        return last;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.TryGetInt32(out var i) ? i : 0;
    private static double Dbl(JsonElement e, string name) =>
        double.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    private static double Rate(string s)
    {
        var p = s.Split('/');
        if (p.Length == 2 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
            && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && b > 0) return a / b;
        return 0;
    }

    /// <summary>
    /// Kopia podglądowa (H.264, maks. 720p, klatka kluczowa co 0,5 s – szybkie przewijanie) w folderze sesji.
    /// Konwersja i tak używa oryginału; podgląd pokazuje obraz już obrócony tak, jak będzie w wyniku.
    /// </summary>
    public static async Task<string> MakePreviewAsync(string file, MediaInfo info, string sessionDir, IProgress<double>? progress, CancellationToken ct)
    {
        var outFile = Path.Combine(sessionDir, "podglad.mp4");
        var enc = await FFmpeg.EncoderWorksAsync("h264_nvenc") ? new[] { "-c:v", "h264_nvenc", "-preset", "p1", "-cq", "28" }
                : new[] { "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28" };
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-i", file,
            "-map", "0:v:0", "-vf", "scale=-2:'min(720,ih)',format=yuv420p" };
        args.AddRange(enc);
        args.AddRange(new[] { "-g", "15", "-r", FFmpeg.Inv(info.Fps is > 1 and < 121 ? info.Fps : 30, "0.###") });
        if (info.HasAudio) args.AddRange(new[] { "-map", "0:a:0", "-c:a", "aac", "-b:a", "128k" }); else args.Add("-an");
        args.AddRange(new[] { "-movflags", "+faststart", outFile });
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args, ct, line =>
        {
            if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us) && us > 0 && info.Duration > 0)
                progress?.Report(Math.Clamp(us / 1e6 / info.Duration * 100, 0, 100));
        });
        if (r.ExitCode != 0 || !File.Exists(outFile)) throw new InvalidOperationException("Nie udało się przygotować podglądu.\n" + r.StdErr.Trim());
        return outFile;
    }
}
