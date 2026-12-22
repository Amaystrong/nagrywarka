#if DEBUG
using System.Diagnostics;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// Pomiary czasu (tylko Debug, osobny folder danych):
///  --test-start "folder"          – start: proces → OnStartup → okno główne utworzone → zasobnik gotowy → okno główne pokazane (poza ekranem);
///  --test-czasy "folder" "film"   – edytor (konstruktor → Loaded → pierwsza klatka), plik z dysku (sonda + kopia podglądowa),
///                                   konwersja (od kliknięcia do pierwszego przebiegu, czas przebiegów, liczba prób) dla 30 s i 2 min.
/// </summary>
public partial class App
{
    internal static readonly Stopwatch StartClock = Stopwatch.StartNew();
    internal static readonly List<(string What, double Ms)> StartMarks = new();
    internal static void Mark(string what) { lock (StartMarks) StartMarks.Add((what, ProcessMs())); }
    private static double ProcessMs() { using var p = Process.GetCurrentProcess(); return (DateTime.Now - p.StartTime).TotalMilliseconds; }

    private bool RunPerfTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-start", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < e.Args.Length) { _ = StartPerfAsync(e.Args[i + 1]); return true; }
        i = Array.FindIndex(e.Args, a => a.Equals("--test-czasy", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 2 < e.Args.Length) { _ = TimingsAsync(e.Args[i + 1], e.Args[i + 2]); return true; }
        return false;
    }

    private async Task StartPerfAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        Mark("zasobnik gotowy (koniec OnStartup)");
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Mark("bezczynny po starcie");
        var m = _main!;
        m.ShowActivated = false; m.WindowStartupLocation = WindowStartupLocation.Manual; m.Left = -30000; m.Top = -30000;
        var tcs = new TaskCompletionSource();
        m.ContentRendered += (_, _) => tcs.TrySetResult();
        m.Show();
        await Task.WhenAny(tcs.Task, Task.Delay(5000));
        Mark("okno główne narysowane");
        File.AppendAllText(Path.Combine(dir, "start.txt"), string.Join(";", StartMarks.Select(x => $"{x.What}={x.Ms:0}")) + Environment.NewLine);
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task TimingsAsync(string dir, string video)
    {
        var L = TestLog(dir, "czasy.txt");
        try
        {
            var s = AppSettings.Load();
            // edytor: konstruktor → Loaded → pierwsza klatka podglądu (nagranie z programu)
            for (int run = 1; run <= 3; run++)
            {
                var session = TempFiles.NewSession();
                var copy = Path.Combine(session, "nagranie.mp4");
                File.Copy(video, copy, true);
                var sw = Stopwatch.StartNew();
                var ed = new EditorWindow(copy, session, s) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
                double ctor = sw.Elapsed.TotalMilliseconds;
                var loaded = new TaskCompletionSource<double>(); var rendered = new TaskCompletionSource<double>();
                ed.Loaded += (_, _) => loaded.TrySetResult(sw.Elapsed.TotalMilliseconds);
                ed.ContentRendered += (_, _) => rendered.TrySetResult(sw.Elapsed.TotalMilliseconds);
                ed.Show();
                var media = await ed.TestWaitMediaReadyAsync(sw, 10000);
                L($"edytor (próba {run}): konstruktor {ctor:0} ms, Loaded {await loaded.Task:0} ms, okno narysowane {await rendered.Task:0} ms, podgląd gotowy (pierwsza klatka) {media:0} ms");
                typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed, true);
                ed.Close();
                await Task.Delay(800);
            }

            // plik z dysku: sonda + kopia podglądowa (obrócony film z telefonu)
            var rot = Path.Combine(dir, "obrot.mp4");
            if (!File.Exists(rot))
                await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-display_rotation", "90", "-i", video, "-t", "30", "-c", "copy", rot });
            var sw2 = Stopwatch.StartNew();
            var info = await MediaInfo.ProbeAsync(rot);
            double probe = sw2.Elapsed.TotalMilliseconds;
            var sess2 = TempFiles.NewSession();
            await MediaInfo.MakePreviewAsync(rot, info, sess2, null, CancellationToken.None);
            L($"film z dysku (30 s, obrócony): sonda {probe:0} ms, kopia podglądowa {sw2.Elapsed.TotalMilliseconds - probe:0} ms");

            // konwersja: od kliknięcia do pierwszego przebiegu, przebiegi, liczba prób
            foreach (var sec in new[] { 30.0, 120.0 })
            {
                var src = Path.Combine(dir, $"konw_{sec:0}.mp4");
                if (!File.Exists(src)) await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-stream_loop", "10", "-i", video, "-t", FFmpeg.Inv(sec), "-c", "copy", src });
                foreach (var codec in new[] { VideoCodec.AV1, VideoCodec.H264 })
                {
                    FFmpeg.TestClearEncoderCache();
                    var sw3 = Stopwatch.StartNew();
                    double first = -1; var passes = new List<double>(); double passStart = 0; int attempts = 0;
                    var prog = new Progress<ConvertProgress>(p =>
                    {
                        double t = sw3.Elapsed.TotalMilliseconds;
                        if (p.Message.StartsWith("[Próba ") || p.Message.StartsWith("Kodowanie "))
                        {
                            if (first < 0) first = t; else passes.Add(t - passStart);
                            passStart = t; attempts++;
                        }
                    });
                    var outF = Path.Combine(TempFiles.NewSession(), "w.mp4");
                    var req = new ConvertRequest(src, outF, 0, sec, TargetPlatform.Discord, codec, true, "auto", 0, 1.0, s.Window(TargetPlatform.Discord));
                    var r = await VideoConverter.ConvertAsync(req, prog, CancellationToken.None);
                    await Task.Delay(100);
                    double total = sw3.Elapsed.TotalMilliseconds;
                    passes.Add(total - passStart);
                    L($"konwersja {sec:0} s {codec} (Discord): do pierwszego przebiegu {first:0} ms (sprawdzanie enkoderów + sonda), prób {attempts}, przebiegi [{string.Join(", ", passes.Select(x => $"{x / 1000:0.0} s"))}], razem {total / 1000:0.0} s, wynik {r.Bytes / 1e6:0.00} MB");
                    sw3.Restart();
                    await FFmpeg.EncoderWorksAsync(codec == VideoCodec.AV1 ? "av1_nvenc" : "h264_nvenc");
                    L($"   ponowne sprawdzenie enkodera (z pamięci): {sw3.Elapsed.TotalMilliseconds:0} ms");
                }
            }
        }
        catch (Exception ex) { L("BŁĄD: " + ex); }
        L("koniec");
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
