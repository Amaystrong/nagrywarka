#if DEBUG
using System.Diagnostics;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// --test-170 "folder" "film.mp4" [część…] – testy 1.7.0 bez okien i bez myszy: wynik sprawdzany ffprobe (rozmiar, czas, wymiary).
/// Części: ostatnie, plik, gif, kadr, skala, podzial (domyślnie wszystkie).
/// </summary>
public partial class App
{
    private bool RunV170TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-170", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 2 >= e.Args.Length) return false;
        var parts = e.Args.Skip(i + 3).Select(a => a.ToLowerInvariant()).ToHashSet();
        _ = TestV170Async(e.Args[i + 1], e.Args[i + 2], parts);
        return true;
    }

    private static async Task<string> Probe(string file)
    {
        var r = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[] { "-v", "error", "-show_entries", "stream=codec_name,width,height,nb_frames:format=duration,size", "-of", "compact=p=0:nk=0", file });
        return r.StdOut.Replace(Environment.NewLine, " | ").Trim();
    }

    private async Task TestV170Async(string dir, string video, HashSet<string> parts)
    {
        var L = TestLog(dir, "test-170.txt");
        bool All(string p) => parts.Count == 0 || parts.Contains(p);
        var noProgress = new Progress<ConvertProgress>(p => { if (p.IsLogLine) Debug.WriteLine(p.Message); });
        var log = new Progress<ConvertProgress>(p => { if (p.IsLogLine) L("   · " + p.Message.Trim()); });
        try
        {
            var info = await MediaInfo.ProbeAsync(video);
            L($"źródło: {Path.GetFileName(video)} {info.Width}×{info.Height}, {info.Duration:0.0} s, {info.Codec}, dźwięk {info.HasAudio}");
            var s = new AppSettings();

            if (All("gif"))
            {
                foreach (var fmt in new[] { AnimationExporter.Format.Gif, AnimationExporter.Format.WebP })
                {
                    var outDir = Path.Combine(dir, "anim-" + fmt); Directory.CreateDirectory(outDir);
                    var outFile = Path.Combine(outDir, fmt == AnimationExporter.Format.Gif ? "poradnik.gif" : "poradnik.webp");
                    var req = new ConvertRequest(video, outFile, 0, Math.Min(30, info.Duration), TargetPlatform.Gif, VideoCodec.H264, false, "auto", 0, 1.0, null);
                    var sw = Stopwatch.StartNew();
                    var r = await AnimationExporter.ExportAsync(req, fmt, s.AnimationLimitBytes, info.Width, log, CancellationToken.None);
                    L($"{fmt}: {r.Summary} w {sw.Elapsed.TotalSeconds:0} s; limit {s.AnimationLimitBytes / 1e6:0.00} MB → {(r.Bytes <= s.AnimationLimitBytes ? "OK" : "ZA DUŻY")}");
                    L("   ffprobe: " + await Probe(r.Path));
                }
                // dopasowanie do małego limitu (2,5 MB): gifsicle --lossy, potem mniej klatek / szerokości
                foreach (var fmt in new[] { AnimationExporter.Format.Gif, AnimationExporter.Format.WebP })
                {
                    var outDir = Path.Combine(dir, "anim-maly-" + fmt); Directory.CreateDirectory(outDir);
                    var outFile = Path.Combine(outDir, fmt == AnimationExporter.Format.Gif ? "maly.gif" : "maly.webp");
                    var req = new ConvertRequest(video, outFile, 0, Math.Min(30, info.Duration), TargetPlatform.Gif, VideoCodec.H264, false, "auto", 0, 1.0, null);
                    const long limit = 2_500_000;
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var r = await AnimationExporter.ExportAsync(req, fmt, limit, info.Width, log, CancellationToken.None);
                        L($"{fmt} (limit 2,5 MB): {r.Summary} w {sw.Elapsed.TotalSeconds:0} s → {(r.Bytes <= limit ? "OK" : "ZA DUŻY")}");
                        L("   ffprobe: " + await Probe(r.Path));
                    }
                    catch (Exception ex) { L($"{fmt} (limit 2,5 MB): {ex.Message.Split('\n')[0]}"); }
                }
            }
        }
        catch (Exception ex) { L("BŁĄD: " + ex); }
        L("koniec testu");
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
