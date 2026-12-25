#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// --test-plynnosc "folder" [etykieta] – 2.0.0: pomiar płynności (tylko Debug, osobny folder danych).
/// Nagrywanie 60 kl./s (ekran, obszar, okno) z efektami i powtórką; edytor: otwarcie, odtwarzanie, przewijanie,
/// przybliżenie z rozmyciem, konwersja w tle. Mierzy: klatki (zapisane / powtórzone / zgubione, odstępy znaczników czasu),
/// ruch w nagraniu okna (zacięcia), procesor, karta graficzna, pamięć, przerwy wątku interfejsu.
/// Efekty na ekranie: okna efektów poza ekranem i zdarzenia testowe (nic nie rysuje się przy kursorze osoby przy komputerze).
/// Nagrania ekranu są od razu usuwane – zostają same liczby.
/// </summary>
public partial class App
{
    private bool RunPerf200TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-plynnosc", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Perf200Async(e.Args[i + 1], i + 2 < e.Args.Length ? e.Args[i + 2] : "pomiar");
        return true;
    }

    /// <summary>Wynik jednego pomiaru (jedna linia tabeli).</summary>
    private sealed class PerfRow
    {
        public string Name = "";
        public double CpuPct, RamMb, Gpu3d, GpuEnc, GpuDec, UiMaxGapMs, UiP99Ms; public int UiLongGaps;
        public Dictionary<string, string> Extra = new();
        public string Line() =>
            $"{Name}: CPU {CpuPct:0}% (1 rdzeń = 100%), RAM {RamMb:0} MB, GPU 3D {Gpu3d:0.0}% / koder {GpuEnc:0.0}% / dekoder {GpuDec:0.0}%, " +
            $"UI: najdłuższa przerwa {UiMaxGapMs:0} ms, 99% klatek ≤ {UiP99Ms:0} ms, przerw > 50 ms: {UiLongGaps}" +
            (Extra.Count > 0 ? "; " + string.Join(", ", Extra.Select(kv => $"{kv.Key} {kv.Value}")) : "");
    }

    /// <summary>Pomiar w tle: procesor i pamięć (nasz proces + nasze FFmpeg), GPU (typeperf), przerwy wątku UI.</summary>
    private sealed class PerfProbe : IAsyncDisposable
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly Dictionary<int, (TimeSpan Start, TimeSpan Last)> _cpu = new();
        private readonly List<double> _gaps = new();
        private double _lastFrame = -1;
        private double _ramPeak, _ramOwnPeak; private int _ffCount;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _sampler;
        private readonly Process? _typeperf;
        private readonly string _gpuCsv;
        private readonly HashSet<int> _pids = new();

        public PerfProbe(string dir, int seconds)
        {
            _gpuCsv = Path.Combine(dir, $"gpu_{Guid.NewGuid():N}.csv");
            try
            {
                _typeperf = Process.Start(new ProcessStartInfo("typeperf", $"\"\\GPU Engine(*)\\Utilization Percentage\" -si 1 -sc {Math.Max(2, seconds)} -f CSV -o \"{_gpuCsv}\" -y")
                    { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
                _typeperf?.StandardOutput.ReadToEndAsync();
                _typeperf?.StandardError.ReadToEndAsync();
            }
            catch { }
            CompositionTarget.Rendering += OnFrame;
            _sampler = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested) { Sample(); try { await Task.Delay(200, _cts.Token); } catch { } }
            });
        }

        private void OnFrame(object? s, EventArgs e)
        {
            double now = _sw.Elapsed.TotalMilliseconds;
            if (_lastFrame >= 0) lock (_gaps) _gaps.Add(now - _lastFrame);
            _lastFrame = now;
        }

        private IEnumerable<Process> Ours()
        {
            yield return Process.GetCurrentProcess();
            var ff = Path.GetFullPath(FFmpeg.FfmpegPath!);
            foreach (var p in Process.GetProcessesByName("ffmpeg"))
            {
                string? path = null;
                try { path = p.MainModule?.FileName; } catch { }
                if (path != null && string.Equals(Path.GetFullPath(path), ff, StringComparison.OrdinalIgnoreCase)) yield return p;
                else p.Dispose();
            }
        }

        private void Sample()
        {
            double ram = 0;
            foreach (var p in Ours())
            {
                try
                {
                    p.Refresh();
                    var t = p.TotalProcessorTime;
                    lock (_cpu)
                    {
                        _pids.Add(p.Id);
                        _cpu[p.Id] = _cpu.TryGetValue(p.Id, out var v) ? (v.Start, t) : (TimeSpan.Zero, t); // nowy proces: od zera (start w czasie pomiaru)
                    }
                    ram += p.PrivateMemorySize64 / 1e6;
                    if (p.Id == Environment.ProcessId) _ramOwnPeak = Math.Max(_ramOwnPeak, p.PrivateMemorySize64 / 1e6);
                }
                catch { }
                finally { p.Dispose(); }
            }
            _ramPeak = Math.Max(_ramPeak, ram);
        }

        /// <summary>Proces istniał przed pomiarem – liczymy tylko przyrost czasu procesora.</summary>
        public void Baseline()
        {
            foreach (var p in Ours())
            {
                try { lock (_cpu) _cpu[p.Id] = (p.TotalProcessorTime, p.TotalProcessorTime); } catch { }
                finally { p.Dispose(); }
            }
        }

        public async Task<PerfRow> FinishAsync(string name)
        {
            Sample();
            double wall = _sw.Elapsed.TotalSeconds;
            CompositionTarget.Rendering -= OnFrame;
            _cts.Cancel();
            try { await _sampler; } catch { }
            var row = new PerfRow { Name = name, RamMb = _ramPeak };
            row.Extra["RAM samego programu"] = $"{_ramOwnPeak:0} MB";
            lock (_cpu) row.CpuPct = _cpu.Values.Sum(v => (v.Last - v.Start).TotalSeconds) / wall * 100;
            List<double> g; lock (_gaps) g = _gaps.ToList();
            if (g.Count > 0)
            {
                g.Sort();
                row.UiMaxGapMs = g[^1];
                row.UiP99Ms = g[(int)Math.Min(g.Count - 1, Math.Floor(g.Count * 0.99))];
                row.UiLongGaps = g.Count(x => x > 50);
            }
            // GPU: typeperf kończy się sam po N próbkach
            if (_typeperf != null)
            {
                try { if (!_typeperf.WaitForExit(4000)) _typeperf.Kill(); } catch { }
                (row.Gpu3d, row.GpuEnc, row.GpuDec) = ReadGpu(_gpuCsv, _pids);
            }
            try { File.Delete(_gpuCsv); } catch { }
            return row;
        }

        private static (double, double, double) ReadGpu(string csv, HashSet<int> pids)
        {
            try
            {
                var lines = File.ReadAllLines(csv).Where(l => l.Length > 0).ToList();
                if (lines.Count < 3) return (0, 0, 0);
                static string[] Split(string l) => l.Split("\",\"").Select(x => x.Trim('"')).ToArray();
                var head = Split(lines[0]);
                var rows = lines.Skip(2).Select(Split).ToList(); // pierwsza próbka typeperf bywa pusta
                double Sum(string eng)
                {
                    var cols = Enumerable.Range(1, head.Length - 1).Where(c =>
                    {
                        var h = head[c];
                        int a = h.IndexOf("pid_", StringComparison.Ordinal);
                        if (a < 0 || !h.Contains("engtype_" + eng, StringComparison.OrdinalIgnoreCase)) return false;
                        int b = h.IndexOf('_', a + 4);
                        return b > a && int.TryParse(h.AsSpan(a + 4, b - a - 4), out var pid) && pids.Contains(pid);
                    }).ToList();
                    if (rows.Count == 0) return 0;
                    return rows.Average(r => cols.Sum(c => c < r.Length && double.TryParse(r[c], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0));
                }
                return (Sum("3D"), Sum("VideoEncode"), Sum("VideoDecode"));
            }
            catch { return (0, 0, 0); }
        }

        public async ValueTask DisposeAsync()
        {
            CompositionTarget.Rendering -= OnFrame;
            _cts.Cancel();
            try { await _sampler; } catch { }
            try { if (_typeperf is { HasExited: false }) _typeperf.Kill(); } catch { }
            _typeperf?.Dispose();
        }
    }

    private async Task Perf200Async(string dir, string label)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, $"plynnosc-{label}.txt");
        var rows = new List<PerfRow>();
        try
        {
            FFmpeg.Locate();
            L($"etykieta: {label}; procesor: {Environment.ProcessorCount} wątków; monitor: {string.Join(", ", MonitorInfo.GetAll().Select(m => $"{m.Width}×{m.Height}"))}");
            // tło pomiaru: spokój przez 5 s (procesor / GPU / UI bez nagrywania)
            var anim = new TestTargetWindow(Color.FromRgb(0, 120, 0), "Nagrywarka – pomiar", 60, 60, 1296, 759); // obszar klienta ~1280×720
            anim.Show(); ToBottom(anim.Handle);
            await Task.Delay(1500);
            {
                await using var idle = new PerfProbe(dir, 5);
                idle.Baseline();
                await Task.Delay(5000);
                var r = await idle.FinishAsync("spoczynek (okno testowe z animacją)");
                rows.Add(r); L(r.Line());
            }
            foreach (var mode in label.StartsWith("edytor") ? Array.Empty<string>() : new[] { "ekran", "obszar", "okno" })
            {
                try { var r = await RecordPerfAsync(dir, mode, anim, L); rows.Add(r); L(r.Line()); }
                catch (Exception ex) { L($"{mode}: WYJĄTEK {ex.Message}"); }
                ToBottom(anim.Handle);
            }
            anim.Close();
            foreach (var r in await EditorPerfAsync(dir, L)) { rows.Add(r); L(r.Line()); }
        }
        catch (Exception ex) { L("WYJĄTEK " + ex); }
        File.WriteAllLines(Path.Combine(dir, $"plynnosc-{label}.tsv"), rows.Select(r =>
            FormattableString.Invariant($"{r.Name}\t{r.CpuPct:0}\t{r.RamMb:0}\t{r.Gpu3d:0.0}\t{r.GpuEnc:0.0}\t{r.GpuDec:0.0}\t{r.UiMaxGapMs:0}\t{r.UiP99Ms:0}\t{r.UiLongGaps}\t") +
            string.Join("; ", r.Extra.Select(kv => $"{kv.Key} {kv.Value}"))).Prepend("pomiar\tCPU%\tRAM MB\tGPU 3D%\tkoder%\tdekoder%\tUI maks ms\tUI p99 ms\tprzerwy>50\tinne"));
        L("koniec");
        _tray?.Dispose();
        Environment.Exit(0);
    }

    // ---------- nagrywanie 60 kl./s ----------

    private async Task<PerfRow> RecordPerfAsync(string dir, string mode, TestTargetWindow anim, Action<string> L)
    {
        var mon = MonitorInfo.GetAll().First();
        CaptureRegion region = mode switch
        {
            "ekran" => new CaptureRegion(mon, mon.Left, mon.Top, mon.Width & ~1, mon.Height & ~1),
            "obszar" => new CaptureRegion(mon, mon.Left + 100, mon.Top + 100, 1280, 720),
            _ => WindowTarget.Refresh(anim.Handle)!.ToRegion(),
        };
        var s = new AppSettings
        {
            RecordSystemAudio = false, RecordMicrophone = false, RecordFps = 60, ShowCursor = true,
            EffectCursor = true, EffectClicks = true, EffectKeys = true, ReplayEnabled = true, ReplaySeconds = 30,
        };
        var session = Directory.CreateDirectory(Path.Combine(dir, "sesja-" + mode)).FullName;
        // powtórka obrazu w tle (jak u użytkownika z włączoną powtórką)
        using var replay = new ReplayBuffer(s);
        await replay.StartAsync();
        // efekty na żywo (ekran / obszar): okna efektów poza ekranem, zdarzenia testowe co klatkę / co 0,5 s / co 1 s
        RecordingEffects? fx = null;
        DispatcherTimerHolder? drive = null;
        if (!region.IsWindow)
        {
            RecordingEffects.TestSynthetic = true;
            var offMon = new MonitorInfo(IntPtr.Zero, "poza", -30000, -30000, 1920, 1080, -30000, -30000, -30000 + 1920, -30000 + 1040);
            fx = new RecordingEffects(new CaptureRegion(offMon, -30000, -30000, 1920, 1080), s);
            fx.Start();
            int k = 0;
            drive = new DispatcherTimerHolder(16, () =>
            {
                k++;
                fx.TestMoveHighlight(-30000 + 200 + (k * 7) % 1500, -30000 + 300 + (int)(200 * Math.Sin(k / 20.0)));
                if (k % 30 == 0) fx.TestClick(-30000 + 400 + (k * 13) % 1000, -30000 + 500);
                if (k % 60 == 0) fx.TestKeys(k % 120 == 0 ? "Ctrl + C" : "Ctrl + V");
            });
        }
        InputLog.TestIgnoreRealInput = true;
        var input = new InputLog(region, region.Width, region.Height, s, cursorAndKeys: region.IsWindow);
        var probe = new PerfProbe(dir, 9);
        probe.Baseline();
        var rec = new ScreenRecorder(region, s, session);
        var sw = Stopwatch.StartNew();
        await rec.StartAsync();
        double startMs = sw.Elapsed.TotalMilliseconds;
        input.Start();
        double tClock0 = AudioHub.Clock.Elapsed.TotalSeconds;
        // synthetic input for window effects burn
        for (int i = 0; i < 8; i++)
        {
            await Task.Delay(1000);
            if (region.IsWindow)
            {
                input.TestCursor(region.X + 100 + i * 120, region.Y + 200);
                if (i % 2 == 0) input.TestClick(region.X + 300 + i * 50, region.Y + 300, 0);
                if (i == 3) input.TestKey("Ctrl + S");
            }
        }
        input.Stop();
        var file = await rec.StopAsync();
        var row = await probe.FinishAsync($"nagrywanie 60 kl./s – {mode} ({region.Width}×{region.Height}), efekty, powtórka");
        drive?.Stop();
        fx?.Dispose();
        RecordingEffects.TestSynthetic = false;
        row.Extra["start"] = $"{startMs:0} ms";
        row.Extra["koder"] = rec.EncoderName;
        double dur = await FFmpeg.GetDurationAsync(file);
        // klatki: liczba i odstępy znaczników czasu
        var pr = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", file });
        var pts = pr.StdOut.Split('\n').Select(x => double.TryParse(x.Trim().TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(v => !double.IsNaN(v)).OrderBy(v => v).ToList();
        var d = pts.Zip(pts.Skip(1), (a, b) => b - a).ToList();
        row.Extra["klatki"] = $"{pts.Count} w {dur:0.00} s ({pts.Count / Math.Max(0.1, dur):0.0}/s)";
        row.Extra["powtórzone/zgubione (FFmpeg)"] = $"{rec.DupFrames}/{rec.DropFrames}";
        if (d.Count > 0)
        {
            int at = d.IndexOf(d.Max());
            row.Extra["odstęp maks"] = $"{d.Max() * 1000:0.0} ms (w {pts[at]:0.00} s)";
            row.Extra["odstępy > 1,5 klatki"] = d.Count(x => x > 1.5 / 60).ToString();
        }
        // ruch w nagraniu okna: przesuwający się żółty kwadrat (600 px/s) – klatka bez ruchu = zacięcie
        if (region.IsWindow) row.Extra["zacięcia ruchu"] = await StutterAsync(file, dur);
        replay.Dispose();
        // efekty w nagraniu okna: wtapianie po zatrzymaniu
        if (region.IsWindow)
        {
            var sw2 = Stopwatch.StartNew();
            var log = input;
            var burned = await EffectsBurner.BurnAsync(file, log, s, rec.StopClock, rec.EncoderName, null);
            row.Extra["wtapianie efektów"] = $"{sw2.ElapsedMilliseconds} ms";
        }
        input.Dispose();
        InputLog.TestIgnoreRealInput = false;
        rec.Dispose();
        try { Directory.Delete(session, true); } catch { } // nagranie ekranu nie zostaje na dysku
        return row;
    }

    /// <summary>Położenie żółtego kwadratu w kolejnych klatkach (wiersz y = 40): klatki bez przesunięcia / z podwójnym skokiem.</summary>
    private static async Task<string> StutterAsync(string file, double dur)
    {
        var raw = Path.GetTempFileName();
        try
        {
            await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-ss", "1", "-t", FFmpeg.Inv(Math.Max(1, dur - 2), "0.00"), "-i", file,
                "-vf", "crop=iw:1:0:40,format=rgb24", "-f", "rawvideo", raw });
            var b = File.ReadAllBytes(raw);
            var info = await MediaInfo.ProbeAsync(file);
            int w = info.Width, n = b.Length / (w * 3);
            var xs = new List<double>();
            for (int f = 0; f < n; f++)
            {
                double sx = 0; int c = 0;
                for (int x = 0; x < w; x++)
                {
                    int i = (f * w + x) * 3;
                    if (b[i] > 180 && b[i + 1] > 180 && b[i + 2] < 90) { sx += x; c++; }
                }
                xs.Add(c > 5 ? sx / c : double.NaN);
            }
            int still = 0, jumps = 0, moves = 0;
            var steps = new List<double>();
            for (int i = 1; i < xs.Count; i++)
            {
                if (double.IsNaN(xs[i]) || double.IsNaN(xs[i - 1])) continue;
                double dx = xs[i] - xs[i - 1];
                if (dx < -50) continue; // zawinięcie na początek
                steps.Add(dx);
            }
            if (steps.Count == 0) return "brak kwadratu w klatkach";
            double med = steps.OrderBy(x => x).ElementAt(steps.Count / 2);
            foreach (var dx in steps) { moves++; if (dx < med * 0.3) still++; else if (dx > med * 1.7) jumps++; }
            return $"{still} stojących i {jumps} podwójnych na {moves} klatek (krok {med:0.0} px)";
        }
        finally { try { File.Delete(raw); } catch { } }
    }

    private sealed class DispatcherTimerHolder
    {
        private readonly System.Windows.Threading.DispatcherTimer _t;
        public DispatcherTimerHolder(int ms, Action tick)
        {
            _t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            _t.Tick += (_, _) => tick();
            _t.Start();
        }
        public void Stop() => _t.Stop();
    }

    // ---------- edytor ----------

    private async Task<List<PerfRow>> EditorPerfAsync(string dir, Action<string> L)
    {
        var rows = new List<PerfRow>();
        var clip = Path.Combine(dir, "film-1080p60.mp4");
        if (!File.Exists(clip))
            await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=60:d=20", "-f", "lavfi", "-i", "sine=f=330:d=20",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-g", "120", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", clip); // GOP 2 s jak w nagraniach
        var settings = AppSettings.Load();
        settings.Target = TargetPlatform.Discord; settings.Codec = VideoCodec.H264; settings.ConvertImmediately = false;
        var session = TempFiles.NewSession();
        var copy = Path.Combine(session, "nagranie.mp4");
        File.Copy(clip, copy, true);
        File.WriteAllText(Path.Combine(session, InputLog.ClicksFile), System.Text.Json.JsonSerializer.Serialize(new InputLog.SavedClicks(1920, 1080,
            new List<InputLog.SavedClick> { new(3.0, 400, 300, 0), new(4.0, 1400, 700, 0), new(9.0, 960, 540, 0) })));
        var sw = Stopwatch.StartNew();
        var ed = new EditorWindow(copy, session, settings)
        {
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1300, Height = 980,
        };
        var rendered = new TaskCompletionSource<double>();
        ed.ContentRendered += (_, _) => rendered.TrySetResult(sw.Elapsed.TotalMilliseconds);
        ed.Show();
        var h = new WindowInteropHelper(ed).Handle;
        ToBottom(h);
        double media = await ed.TestWaitMediaReadyAsync(sw, 10000);
        var open = new PerfRow { Name = "edytor: otwarcie" };
        open.Extra["okno narysowane"] = $"{await rendered.Task:0} ms";
        open.Extra["pierwsza klatka podglądu"] = $"{media:0} ms";
        rows.Add(open);
        await Task.Delay(800);

        async Task<PerfRow> Play(string name, double from, double seconds)
        {
            ed.TestSeek(from);
            await Task.Delay(400);
            var probe = new PerfProbe(dir, (int)Math.Ceiling(seconds) + 1);
            probe.Baseline();
            int changes = 0; double last = -1;
            var posSamples = new List<(double Wall, double Pos)>();
            var vsPlayer = new List<double>();
            var sw3 = Stopwatch.StartNew();
            EventHandler count = (_, _) =>
            {
                var p = ed.TestPosition;
                if (p != last) { changes++; last = p; }
                posSamples.Add((sw3.Elapsed.TotalSeconds, p));
                if (sw3.Elapsed.TotalSeconds > 0.5) vsPlayer.Add(Math.Abs(p - ed.TestPlayerPosition) * 1000);
            };
            CompositionTarget.Rendering += count;
            ed.TestTogglePlay();
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            ed.TestTogglePlay();
            CompositionTarget.Rendering -= count;
            var r = await probe.FinishAsync(name);
            r.Extra["znacznik odtwarzania"] = $"{changes / seconds:0} zmian/s";
            if (vsPlayer.Count > 0) { vsPlayer.Sort(); r.Extra["znacznik od odtwarzacza"] = $"śr. {vsPlayer.Average():0} ms, 99% ≤ {vsPlayer[(int)(vsPlayer.Count * 0.99)]:0} ms"; }
            // równomierność ruchu znacznika: odchyłka od prostej (czas ekranu → pozycja)
            var mv = posSamples.Where(p => p.Pos > from + 0.05).ToList();
            if (mv.Count > 10)
            {
                double t0 = mv[0].Wall, p0 = mv[0].Pos;
                double dev = mv.Max(p => Math.Abs((p.Pos - p0) - (p.Wall - t0)));
                r.Extra["dryf znacznika względem zegara"] = $"{dev * 1000:0} ms";
                // równomierność: w każdej klatce ekranu znacznik powinien przesunąć się o tyle, ile minęło czasu
                var err = new List<double>();
                for (int i = 1; i < mv.Count; i++) err.Add(Math.Abs((mv[i].Pos - mv[i - 1].Pos) - (mv[i].Wall - mv[i - 1].Wall)) * 1000);
                err.Sort();
                r.Extra["nierówność kroku znacznika"] = $"99% ≤ {err[(int)(err.Count * 0.99)]:0.0} ms, maks. {err[^1]:0.0} ms";
            }
            return r;
        }

        rows.Add(await Play("edytor: odtwarzanie 1080p60", 1, 4));

        // przewijanie: jedno przeciągnięcie znacznika, 120 ruchów w 2 s (2 → 14 s), jak ręką
        {
            var probe = new PerfProbe(dir, 3);
            probe.Baseline();
            var tl = ed.TestTimeline;
            var lag = new List<double>();
            tl.TestBeginPlayheadDrag();
            for (int i = 0; i < 120; i++)
            {
                tl.TestMovePlayhead(2 + i * 0.1);
                await Task.Delay(16);
                lag.Add(Math.Abs(ed.TestPlayerPosition - ed.TestPosition));
            }
            tl.TestEndPlayheadDrag();
            var sw4 = Stopwatch.StartNew();
            // po puszczeniu: kiedy odtwarzacz stanie w miejscu znacznika
            var trace = new List<string>();
            while (Math.Abs(ed.TestPlayerPosition - ed.TestPosition) > 0.05 && sw4.ElapsedMilliseconds < 4000)
            {
                if (trace.Count < 15 && sw4.ElapsedMilliseconds / 100 >= trace.Count) trace.Add($"{sw4.ElapsedMilliseconds}ms: odtw. {ed.TestPlayerPosition:0.00} znacznik {ed.TestPosition:0.00}");
                await Task.Delay(5);
            }
            L("     po puszczeniu: " + string.Join(" | ", trace));
            long settled = sw4.ElapsedMilliseconds;
            var r = await probe.FinishAsync("edytor: przewijanie (120 ruchów / 2 s)");
            lag.Sort();
            r.Extra["podgląd za znacznikiem w trakcie"] = $"śr. {lag.Average() * 1000:0} ms filmu, maks. {lag[^1] * 1000:0} ms";
            r.Extra["odtwarzacz w miejscu znacznika po puszczeniu"] = $"{settled} ms";
            rows.Add(r);
        }

        // pojedyncze przewinięcie w pauzie: po jakim czasie odtwarzacz podaje nową pozycję
        {
            await Task.Delay(1500);
            var sw6 = Stopwatch.StartNew();
            ed.TestSeek(7.3);
            var seen = new List<string>();
            double lastP = -1;
            while (sw6.ElapsedMilliseconds < 3000)
            {
                var p = ed.TestPlayerPosition;
                if (p != lastP) { seen.Add($"{sw6.ElapsedMilliseconds}ms:{p:0.00}"); lastP = p; }
                await Task.Delay(5);
            }
            L("     pojedyncze przewinięcie do 7,3 s – pozycja odtwarzacza: " + string.Join(" ", seen.Take(12)));
        }

        // przybliżenie + rozmycie: odtwarzanie z podglądem przekształcenia co klatkę
        RoutedClick((FrameworkElement)ed.FindName("ZoomBox"));
        ed.TestAddBlur(new Rect(300, 200, 500, 200), 0, 20);
        await Task.Delay(300);
        rows.Add(await Play("edytor: odtwarzanie z przybliżeniem i rozmyciem", 2, 4));

        // konwersja w tle (Discord, H.264) – czy interfejs się nie zacina
        {
            ed.TestSetTrim(0, 20);
            var probe = new PerfProbe(dir, 12);
            probe.Baseline();
            var sw5 = Stopwatch.StartNew();
            var path = await ed.TestConvertAsync();
            var r = await probe.FinishAsync("edytor: konwersja 20 s 1080p60 → Discord (H.264) z przybliżeniem i rozmyciem");
            r.Extra["czas"] = $"{sw5.Elapsed.TotalSeconds:0.0} s";
            r.Extra["wynik"] = path != null && File.Exists(path) ? $"{new FileInfo(path).Length / 1e6:0.0} MB" : "brak";
            rows.Add(r);
        }
        typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed, true);
        ed.Close();
        return rows;
    }
}
#endif
