#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// --test-porownanie "folder" "zrodla-folder" – ta sama macierz dla każdej wersji konwertera:
/// treść (spokojny poradnik / ruch jak w grze / mieszany) × długość (30 s, 2, 5, 10 min) × kodek (AV1, H.264) × limit
/// (Discord, własny 8 MB). Dla każdego: czas, liczba prób, części, rozmiar, rozdzielczość / kl./s i SSIM (wynik kontra źródło,
/// oba przeskalowane do 640×360, przy klatkach wyniku). Wynik w CSV – do zestawienia 1.7.6 kontra 1.7.7.
/// </summary>
public partial class App
{
    private bool RunCompareTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-porownanie", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 2 >= e.Args.Length) return false;
        var only = e.Args.Skip(i + 3).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _ = CompareAsync(e.Args[i + 1], e.Args[i + 2], only);
        return true;
    }

    private static async Task<double> SsimAsync(string output, string source, double srcStart, double len, double speed)
    {
        // wynik i fragment źródła w tym samym tempie i liczbie klatek, w małej rozdzielczości (szybko, porównuje ostrość i artefakty)
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[]
        {
            "-hide_banner", "-nostats", "-i", output, "-ss", FFmpeg.Inv(srcStart, "0.000"), "-t", FFmpeg.Inv(len, "0.000"), "-i", source,
            "-lavfi", $"[0:v]scale=640:360:flags=bicubic,setpts=PTS-STARTPTS[a];[1:v]setpts=(PTS-STARTPTS)/{FFmpeg.Inv(speed)},scale=640:360:flags=bicubic[b];[b][a]scale2ref[b2][a2];[a2][b2]ssim=shortest=1",
            "-f", "null", "-",
        });
        var line = r.StdErr.Split('\n').LastOrDefault(l => l.Contains("SSIM") && l.Contains("All:"));
        if (line == null) return double.NaN;
        var all = line[(line.IndexOf("All:", StringComparison.Ordinal) + 4)..].Trim().Split(' ')[0];
        return double.TryParse(all, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
    }

    private async Task CompareAsync(string dir, string srcDir, HashSet<string> only)
    {
        Directory.CreateDirectory(dir);
        var csv = Path.Combine(dir, "porownanie.csv");
        File.WriteAllText(csv, "tresc;dlugosc_s;kodek;limit;czas_s;proby;czesci;rozmiar_MB;wysokosc;kl_s;ssim" + Environment.NewLine);
        var L = TestLog(dir, "porownanie.txt");
        var s = AppSettings.Load();
        var limits = new (string Name, SizeWindow W)[] { ("Discord", s.Window(TargetPlatform.Discord)!), ("8MB", SizeWindow.FromLimit(8_000_000)) };
        foreach (var content in new[] { "spokojny", "gra", "mieszany" })
            foreach (var sec in new[] { 30.0, 120.0, 300.0, 600.0 })
                foreach (var codec in new[] { VideoCodec.AV1, VideoCodec.H264 })
                    foreach (var (lname, w) in limits)
                    {
                        string key = $"{content}_{sec:0}_{codec}_{lname}";
                        if (only.Count > 0 && !only.Any(o => key.Contains(o, StringComparison.OrdinalIgnoreCase))) continue;
                        var src = Path.Combine(srcDir, $"{content}_600.mp4");
                        try
                        {
                            var outF = Path.Combine(TempFiles.NewSession(), "wynik.mp4");
                            var req = new ConvertRequest(src, outF, 0, sec, TargetPlatform.Custom, codec, true, "auto", 0, 1.0, w);
                            int attempts = 0;
                            var prog = new Progress<ConvertProgress>(p => { if (p.IsLogLine && (p.Message.StartsWith("[Próba ") || p.Message.StartsWith("Kodowanie "))) Interlocked.Increment(ref attempts); });
                            var sw = Stopwatch.StartNew();
                            var res = await VideoConverter.ConvertSplitAsync(req, prog, CancellationToken.None, true);
                            double t = sw.Elapsed.TotalSeconds;
                            await Task.Delay(200);
                            double ssimSum = 0, durSum = 0; int h = 0; double fps = 0; double pos = 0;
                            foreach (var r in res)
                            {
                                var pr = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=height,avg_frame_rate:format=duration", "-of", "default=nw=1", r.Path });
                                var kv = pr.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().Split('=')).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
                                h = int.Parse(kv["height"]);
                                var fr = kv["avg_frame_rate"].Split('/'); fps = double.Parse(fr[0], CultureInfo.InvariantCulture) / double.Parse(fr[1], CultureInfo.InvariantCulture);
                                double d = double.Parse(kv["duration"], CultureInfo.InvariantCulture);
                                var ss = await SsimAsync(r.Path, src, pos, d, 1.0);
                                ssimSum += ss * d; durSum += d; pos += d;
                            }
                            double ssim = ssimSum / Math.Max(0.001, durSum);
                            long bytes = res.Sum(r => r.Bytes);
                            string line = string.Join(";", content, sec.ToString("0"), codec, lname, t.ToString("0.0", CultureInfo.InvariantCulture), attempts, res.Count,
                                (bytes / 1e6).ToString("0.00", CultureInfo.InvariantCulture), h, fps.ToString("0.#", CultureInfo.InvariantCulture), ssim.ToString("0.0000", CultureInfo.InvariantCulture));
                            File.AppendAllText(csv, line + Environment.NewLine);
                            L(line);
                            foreach (var r in res) TempFiles.DeleteSession(Path.GetDirectoryName(r.Path));
                        }
                        catch (Exception ex) { L($"{key}: BŁĄD {ex.Message.Split('\n')[0]}"); }
                    }
        L("koniec");
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
