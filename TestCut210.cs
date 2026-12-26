#if DEBUG
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nagrywarka;

/// <summary>
/// --test-wycinanie "folder" – 2.1.0: wycinanie fragmentów ze środka.
/// Sztuczne źródło: numer klatki zapisany jasnością trzech pasków (góra), szachownica (dół, do wykrycia rozmycia),
/// dźwięk 440 Hz z piknięciem 1760 Hz co pełną sekundę (do pomiaru synchronizacji). Wszystko w osobnym folderze, bez głośników.
/// 1) klatki co do jednej, rysunek i rozmycie w dobrym czasie, synchronizacja obrazu i dźwięku;
/// 2) 20 wycięć + przyspieszenie + osobne ścieżki dźwięku; 3) części; 4) GIF / WebP; 5) bez wycięć – te same polecenia co w 2.0.1;
/// 6) bez trzasków przy sklejeniach; 7) edytor (prawdziwe kliknięcia, podgląd przeskakuje wycięcia, cofanie, przywracanie).
/// </summary>
public partial class App
{
    private bool RunCut210TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-wycinanie", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Cut210TestAsync(e.Args[i + 1]);
        return true;
    }

    private const int CutW = 192, CutH = 216, CutFps = 30;

    private async Task Cut210TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-wycinanie.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        try
        {
            FFmpeg.Locate();
            CutMathTest(L, Check);
            await CutArgsIdentityTestAsync(dir, L, Check);
            var src20 = await CutSourceAsync(dir, "zrodlo20.mkv", 20, tracks: false);
            await CutFramesTestAsync(dir, src20, L, Check);
            await CutManyTestAsync(dir, L, Check);
            await CutPartsTestAsync(dir, src20, L, Check);
            await CutAnimationTestAsync(dir, src20, L, Check);
            await CutClickTestAsync(dir, L, Check);
            await CutEditorTestAsync(dir, src20, L, Check);
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        L($"WYNIK: {ok} OK, {bad} błędów");
        _tray?.Dispose();
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    // ---------- źródło ----------

    private static async Task<string> CutSourceAsync(string dir, string name, double seconds, bool tracks, bool beep = true)
    {
        var file = Path.Combine(dir, name);
        if (File.Exists(file)) return file;
        string D = FFmpeg.Inv(seconds, "0.###");
        // góra (108 wierszy): 3 paski, jasność 16 + 8·cyfra (cyfry numeru klatki w systemie o podstawie 25); dół: szachownica 2×2
        string geq = "geq=lum='if(lt(Y,108),16+8*if(lt(X,64),mod(N,25),if(lt(X,128),mod(floor(N/25),25),mod(floor(N/625),25))),16+200*mod(floor(X/2)+floor(Y/2),2))'";
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", $"color=c=gray:s={CutW}x{CutH}:r={CutFps}:d={D},format=gray,{geq},format=yuv420p",
            "-f", "lavfi", "-i", $"sine=f=440:{(beep ? "beep_factor=4:" : "")}sample_rate=48000:d={D}" };
        if (tracks)
        {
            // jak nagranie 1.8.0: ścieżka 0 „mix”, 1 „system” (piknięcia), 2 „mic” (300 Hz)
            args.AddRange(new[] { "-f", "lavfi", "-i", $"sine=f=300:sample_rate=48000:d={D}" });
            args.AddRange(new[] { "-filter_complex", "[1:a][2:a]amix=inputs=2:normalize=0[m]", "-map", "0:v", "-map", "[m]", "-map", "1:a", "-map", "2:a",
                "-metadata:s:a:0", "title=mix", "-metadata:s:a:1", "title=system", "-metadata:s:a:2", "title=mic" });
        }
        else args.AddRange(new[] { "-map", "0:v", "-map", "1:a" });
        args.AddRange(new[] { "-c:v", "libx264", "-qp", "0", "-preset", "ultrafast", "-g", "30", "-c:a", "flac", file });
        await Ff190(args.ToArray());
        return file;
    }

    /// <summary>Numery klatek wyniku (z pasków); -1 = nie da się odczytać (np. przybliżony obraz).</summary>
    private static async Task<List<int>> CutFrameNumbersAsync(string video)
    {
        var raw = Path.GetTempFileName();
        try
        {
            await Ff190("-y", "-v", "error", "-i", video, "-vf", "crop=iw:ih/2:0:0,scale=6:1:flags=area,format=gray", "-f", "rawvideo", raw);
            var b = File.ReadAllBytes(raw);
            var res = new List<int>();
            for (int i = 0; i + 6 <= b.Length; i += 6)
            {
                int? D(byte v) { double d = (v - 16) / 8.0; int r = (int)Math.Round(d); return Math.Abs(d - r) < 0.3 && r is >= 0 and < 25 ? r : null; }
                var a = D(b[i]); var c = D(b[i + 2]); var e = D(b[i + 5]);
                res.Add(a != null && c != null && e != null ? a.Value + 25 * c.Value + 625 * e.Value : -1);
            }
            return res;
        }
        finally { try { File.Delete(raw); } catch { } }
    }

    /// <summary>Dół klatek (szachownica): czy rozmyty lewy blok, czy biały prostokąt rysunku po prawej.</summary>
    private static async Task<List<(bool Blur, bool Overlay)>> CutBottomAsync(string video)
    {
        var raw = Path.GetTempFileName();
        try
        {
            await Ff190("-y", "-v", "error", "-i", video, "-vf", $"crop={CutW}:108:0:108,format=gray", "-f", "rawvideo", raw);
            var b = File.ReadAllBytes(raw);
            int fs = CutW * 108;
            var res = new List<(bool, bool)>();
            for (int f = 0; f + fs <= b.Length; f += fs)
            {
                double s = 0, s2 = 0; int n = 0;
                for (int y = 28; y < 72; y++) for (int x = 8; x < 56; x++) { double v = b[f + y * CutW + x]; s += v; s2 += v * v; n++; }
                double sd = Math.Sqrt(Math.Max(0, s2 / n - (s / n) * (s / n)));
                double o = 0; int m = 0;
                for (int y = 50; y < 90; y++) for (int x = 140; x < 180; x++) { o += b[f + y * CutW + x]; m++; }
                res.Add((sd < 30, o / m > 225));
            }
            return res;
        }
        finally { try { File.Delete(raw); } catch { } }
    }

    /// <summary>Dźwięk wyniku jako mono 48 kHz.</summary>
    private static async Task<float[]> CutAudioAsync(string video)
    {
        var wav = Path.GetTempFileName() + ".wav";
        try
        {
            await Ff190("-y", "-v", "error", "-i", video, "-map", "0:a:0", "-ac", "1", "-ar", "48000", "-c:a", "pcm_f32le", wav);
            using var r = new NAudio.Wave.WaveFileReader(wav);
            var bytes = new byte[r.Length];
            int got = r.Read(bytes, 0, bytes.Length);
            var res = new float[got / 4];
            Buffer.BlockCopy(bytes, 0, res, 0, res.Length * 4);
            return res;
        }
        finally { try { File.Delete(wav); } catch { } }
    }

    /// <summary>Początki piknięć 1760 Hz (s): okna 1 ms, Goertzel, próg połowy maksimum, przerwa ≥ 80 ms (piknięcie trwa 40 ms).</summary>
    private static List<double> CutBeepOnsets(float[] a)
    {
        const int sr = 48000, win = 96, hop = 48;
        double w = 2 * Math.PI * 1760 / sr, coeff = 2 * Math.Cos(w);
        var mag = new List<double>();
        for (int i = 0; i + win <= a.Length; i += hop)
        {
            double s1 = 0, s2 = 0;
            for (int j = 0; j < win; j++) { double s0 = a[i + j] + coeff * s1 - s2; s2 = s1; s1 = s0; }
            mag.Add(Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coeff * s1 * s2)) / win);
        }
        double max = mag.Count > 0 ? mag.Max() : 0;
        var res = new List<double>();
        double last = -1;
        for (int i = 0; i < mag.Count; i++)
            if (mag[i] > max / 2 && (last < 0 || (i * hop - last) / sr > 0.08))
            {
                // dokładniej: środek okna, w którym energia przekracza połowę
                res.Add((i * hop + win / 2.0) / sr);
                last = i * hop;
            }
        return res;
    }

    private static readonly IProgress<ConvertProgress> CutNoProgress = new VideoConverter.SyncProgress<ConvertProgress>(_ => { });

    private static ConvertRequest CutRequest(string src, string output, double ts, double te, IReadOnlyList<TimeRange>? cuts, double speed = 1, bool audio = true,
        IReadOnlyList<OverlayImage>? overlays = null, IReadOnlyList<BlurArea>? blurs = null, AudioMix? mix = null, ZoomRequest? zoom = null) =>
        new(src, output, ts, te, TargetPlatform.NoLimit, VideoCodec.H264, audio, "30", 0, speed, null, overlays, null, mix, null, blurs, zoom, cuts);

    // ---------- 0) liczby ----------

    private static void CutMathTest(Action<string> L, Action<bool, string> Check)
    {
        L("--- wycięcia: liczby ---");
        var raw = new[] { new TimeRange(5, 6), new TimeRange(2, 3), new TimeRange(2.5, 4), new TimeRange(9.99, 12), new TimeRange(-1, 0.01) };
        var loc = Cuts.Local(raw, 1, 11);
        Check(loc.Count == 3 && loc[0] == new TimeRange(1, 3) && loc[1] == new TimeRange(4, 5) && loc[2] == new TimeRange(8.99, 10),
            $"scalanie, przycięcie do zakresu, okruchy przy końcu: {string.Join(" ", loc)}");
        Check(Math.Abs(Cuts.Removed(loc) - 4.01) < 1e-9, $"wycięte razem {Cuts.Removed(loc):0.00} s");
        Check(Math.Abs(Cuts.KeptToLocal(loc, 1) - 1) < 1e-9 && Math.Abs(Cuts.KeptToLocal(loc, 1.5) - 3.5) < 1e-9 && Math.Abs(Cuts.KeptToLocal(loc, 3) - 6) < 1e-9,
            "oś po wycięciu → oś źródła (granica = początek wycięcia)");
        Check(Math.Abs(Cuts.LocalToKept(loc, 3.5) - 1.5) < 1e-9 && Math.Abs(Cuts.LocalToKept(loc, 2) - 1) < 1e-9, "oś źródła → oś po wycięciu (w wycięciu = miejsce sklejenia)");
        Check(Cuts.SkipTo(raw, 5.5) == 6 && Cuts.SkipTo(raw, 6) == null && Cuts.SkipTo(raw, 4.99, 0.02) == 6, "podgląd: przeskok na koniec wycięcia");
        var r = new ConvertRequest("a", "b", 1, 11, TargetPlatform.NoLimit, VideoCodec.H264, true, "30", 0, 1, null, Cuts: raw);
        Check(Math.Abs(r.Length - (10 - 4.01)) < 1e-9 && Math.Abs(r.KeptToSource(2) - 5) < 1e-9, $"żądanie: długość {r.Length:0.00} s");
        Check(Cuts.Describe(loc).StartsWith("3 wycięte fragmenty") && Cuts.Describe(new[] { new TimeRange(0, 1) }).StartsWith("1 wycięty fragment")
            && Cuts.Describe(Enumerable.Range(0, 5).Select(i => new TimeRange(i, i + 0.5)).ToList()).StartsWith("5 wyciętych"), "opis: " + Cuts.Describe(loc));
    }

    // ---------- 5) bez wycięć: polecenia identyczne ----------

    private static async Task CutArgsIdentityTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- bez wycięć: te same polecenia FFmpeg co w 2.0.1 ---");
        var png = Path.Combine(dir, "pusty.png");
        if (!File.Exists(png)) await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", "color=c=black@0.0:s=192x216,format=rgba", "-frames:v", "1", png);
        var mix = new AudioMix(1, 0.5, 1, 2);
        var bl = new[] { new BlurArea(0, 128, 64, 60, 20, 15, 11, 13.5) };
        var ov = new[] { new OverlayImage(png, 7, 9) };
        var zoom = new ZoomRequest(new[] { new ZoomBlock { Start = 3, End = 6, Level = 2 } }, CutW, CutH, 30);
        zoom.Blocks[0].Focus.Add(new ZoomFocus(4.5, 96, 108));
        var variants = new (string Name, ConvertRequest R)[]
        {
            ("zwykły", CutRequest("x.mp4", "y.mp4", 1, 15, null)),
            ("przyspieszenie", CutRequest("x.mp4", "y.mp4", 1, 15, null, 2)),
            ("rysunek+rozmycie", CutRequest("x.mp4", "y.mp4", 1, 15, null, 1, true, ov, bl)),
            ("ścieżki", CutRequest("x.mp4", "y.mp4", 1, 15, null, 1.5, true, null, null, mix)),
            ("przybliżenie", CutRequest("x.mp4", "y.mp4", 1, 15, null, 1, true, null, null, null, zoom)),
            ("bez dźwięku", CutRequest("x.mp4", "y.mp4", 1, 15, null, 1, false)),
        };
        foreach (var (name, req) in variants)
        {
            var a = new List<string>(); VideoConverter.AddInputAndGraph(a, req, "scale=1:1", req.IncludeAudio);
            var b = new List<string>(); VideoConverter.AddInputAndGraph(b, req with { Cuts = Array.Empty<TimeRange>() }, "scale=1:1", req.IncludeAudio);
            var c = new List<string>(); VideoConverter.AddInputAndGraph(c, req with { Cuts = new[] { new TimeRange(0, 0.9), new TimeRange(16, 20) } }, "scale=1:1", req.IncludeAudio);
            // ziarno szumu rozmycia jest losowe przy każdej konwersji (1.9.0) – poza nim argumenty mają być identyczne
            static List<string> NoSeed(List<string> x) => x.Select(v => System.Text.RegularExpressions.Regex.Replace(v, @"all_seed=\d+", "all_seed=*")).ToList();
            a = NoSeed(a); b = NoSeed(b); c = NoSeed(c);
            string s = string.Join(" ", a);
            Check(a.SequenceEqual(b) && a.SequenceEqual(c) && !s.Contains("select=") && !s.Contains("atrim") && !s.Contains("asplit"),
                $"{name}: brak wycięć / pusta lista / wycięcia poza zakresem → te same argumenty, bez filtrów wycinania");
        }
        // pełne polecenie kodowania (prywatne EncodeAsync) – sprawdzone pośrednio: -af atempo zostaje jak dawniej
        var sp = CutRequest("x.mp4", "y.mp4", 0, 10, null, 2);
        var args = new List<string>(); VideoConverter.AddInputAndGraph(args, sp, "fps=30", true);
        Check(!args.Contains("-filter_complex"), "przyspieszenie bez suwaków i wycięć: dźwięk bez filter_complex (atempo przez -af, jak w 2.0.1)");
        var spc = sp with { Cuts = new[] { new TimeRange(2, 3) } };
        var args2 = new List<string>(); VideoConverter.AddInputAndGraph(args2, spc, "fps=30", true);
        string fc = args2.SkipWhile(x => x != "-filter_complex").Skip(1).FirstOrDefault() ?? "";
        Check(fc.Contains("atrim") && fc.Contains("atempo=2") && args2.Contains("[aout]"), $"z wycięciem: atempo w grafie po sklejeniu ({fc.Length} zn.)");
    }

    // ---------- 1) klatki, rysunek, rozmycie, synchronizacja ----------

    private static readonly TimeRange[] Cuts20 =
    {
        new(2.0, 3.5), new(5.37, 6.81), new(8.2, 8.6), new(10.0, 10.0 + 1.0 / 30), new(12.0, 12.9), new(15.5, 16.2),
    };

    private static bool CutDropped(IReadOnlyList<TimeRange> local, int n)
    {
        double t = n / (double)CutFps;
        return local.Any(c => t >= c.Start - 0.001 && t < c.End - 0.001);
    }

    private static string CutOverlayPng(string dir)
    {
        var png = Path.Combine(dir, "rysunek.png");
        var dv = new DrawingVisual();
        using (var g = dv.RenderOpen()) g.DrawRectangle(Brushes.White, null, new Rect(130, 108 + 40, 60, 60));
        var rtb = new RenderTargetBitmap(CutW, CutH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(png)) enc.Save(fs);
        return png;
    }

    private static async Task CutFramesTestAsync(string dir, string src, Action<string> L, Action<bool, string> Check)
    {
        L("--- klatki co do jednej, rysunek i rozmycie, synchronizacja (20 s, 6 wycięć, przycięcie 0,5–19,5 s) ---");
        double ts = 0.5, te = 19.5;
        var png = CutOverlayPng(dir);
        var ov = new[] { new OverlayImage(png, 7.0, 9.0) };
        var bl = new[] { new BlurArea(0, 108 + 20, 64, 60, 20, 15, 11.0, 13.5) };
        var outFile = Path.Combine(dir, "wynik-klatki.mp4");
        var req = CutRequest(src, outFile, ts, te, Cuts20, 1, true, ov, bl);
        var res = await VideoConverter.ConvertAsync(req, CutNoProgress, CancellationToken.None);
        var local = req.LocalCuts;
        var frames = await CutFrameNumbersAsync(res.Path);
        int first = (int)Math.Round(ts * CutFps), last = (int)Math.Ceiling(te * CutFps) - 1;
        var expected = Enumerable.Range(first, last - first + 1).Where(n => !CutDropped(local, n - first)).ToList();
        int mism = 0;
        for (int i = 0; i < Math.Max(frames.Count, expected.Count); i++)
            if (i >= frames.Count || i >= expected.Count || frames[i] != expected[i]) { if (mism < 5) L($"     klatka {i}: jest {(i < frames.Count ? frames[i] : -2)}, powinno {(i < expected.Count ? expected[i] : -2)}"); mism++; }
        Check(mism == 0, $"klatki wyniku = klatki źródła bez wyciętych ({frames.Count} kontra {expected.Count}, różnic {mism})");
        double dur = await FFmpeg.GetDurationAsync(res.Path);
        Check(Math.Abs(dur - req.Length) < 0.05, $"długość wyniku {dur:0.000} s, po wycięciu {req.Length:0.000} s");
        // rysunek 7–9 s i rozmycie 11–13,5 s (oś źródła) – w wyniku dokładnie na tych klatkach źródła
        var bottom = await CutBottomAsync(res.Path);
        int ovBad = 0, blBad = 0;
        for (int i = 0; i < Math.Min(frames.Count, bottom.Count); i++)
        {
            double t = frames[i] / (double)CutFps;
            bool ovExp = t >= 7.0 - 1e-6 && t <= 9.0 + 1e-6, blExp = t >= 11.0 - 1e-6 && t <= 13.5 + 1e-6;
            bool edge(double x) => Math.Abs(t - x) < 0.02;
            if (bottom[i].Overlay != ovExp && !edge(7) && !edge(9)) ovBad++;
            if (bottom[i].Blur != blExp && !edge(11) && !edge(13.5)) blBad++;
        }
        Check(ovBad == 0 && bottom.Count(b => b.Overlay) > 30, $"rysunek widoczny dokładnie w swoim czasie źródła, także przez sklejenie ({bottom.Count(b => b.Overlay)} kl., złych {ovBad})");
        Check(blBad == 0 && bottom.Count(b => b.Blur) > 30, $"rozmycie dokładnie w swoim czasie, także przez sklejenie ({bottom.Count(b => b.Blur)} kl., złych {blBad})");
        // synchronizacja: piknięcie co pełną sekundę źródła; w wyniku – w czasie „po wycięciu”, obraz tej sekundy w tym samym miejscu
        var audio = await CutAudioAsync(res.Path);
        var onsets = CutBeepOnsets(audio);
        _beepOffset = 0;
        var (exp, matched, extra, maxA) = CutMatchBeeps(onsets, Enumerable.Range(1, 19).Select(k => k - ts).Where(k => k >= 0 && k + 0.04 <= te - ts), local, 1, audio);
        L($"     piknięcia: całe zostające {exp}, znalezione {onsets.Count}, dopasowane {matched}, inne {extra} (resztki częściowo wyciętych); największa różnica {maxA * 1000:0.0} ms");
        Check(matched == exp && extra == 0, "każde zostające piknięcie jest w wyniku, całkiem wycięte – nie (z częściowo wyciętych zostaje sama resztka)");
        Check(maxA < 0.004, $"dźwięk co do próbki: piknięcia w czasie po wycięciu (maks. {maxA * 1000:0.0} ms)");
        double maxV = 0;
        for (int i = 0; i < frames.Count; i++)
            if (frames[i] % CutFps == 0 && frames[i] > 0)
            {
                double k = frames[i] / (double)CutFps;
                maxV = Math.Max(maxV, Math.Abs(i / (double)CutFps - Cuts.LocalToKept(local, k - ts)));
            }
        Check(maxV < 0.5 / CutFps + 1e-6, $"obraz i dźwięk razem: klatka pełnej sekundy w tym samym czasie co jej piknięcie (maks. {maxV * 1000:0.0} ms)");
    }

    /// <summary>
    /// Dopasowanie piknięć: całe zostające (oczekiwany czas po wycięciu i przyspieszeniu), częściowo wycięte – dozwolona resztka
    /// tuż przy sklejeniu. Zwraca (ile całych, ile dopasowanych, ile niewyjaśnionych, największa różnica).
    /// </summary>
    /// <summary>Początek piknięcia w okolicy x (±60 ms): pierwsze okno powyżej połowy miejscowego szczytu; NaN = brak.</summary>
    private static double CutOnsetNear(float[] a, double x)
    {
        const int sr = 48000, win = 96, hop = 24;
        double w = 2 * Math.PI * 1760 / sr, coeff = 2 * Math.Cos(w);
        int from = Math.Max(0, (int)((x - 0.06) * sr)), to = Math.Min(a.Length - win, (int)((x + 0.06) * sr));
        var mags = new List<(int I, double M)>();
        for (int i = from; i < to; i += hop)
        {
            double s1 = 0, s2 = 0;
            for (int j = 0; j < win; j++) { double s0 = a[i + j] + coeff * s1 - s2; s2 = s1; s1 = s0; }
            mags.Add((i, Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coeff * s1 * s2)) / win));
        }
        if (mags.Count == 0) return double.NaN;
        double m = mags.Max(v => v.M);
        if (m < 0.05) return double.NaN;
        var first = mags.First(v => v.M > m / 2);
        return (first.I + win / 2.0) / sr;
    }

    private static (int Expected, int Matched, int Extra, double MaxDiff) CutMatchBeeps(List<double> onsets, IEnumerable<double> beepsLocal, IReadOnlyList<TimeRange> local, double speed, float[]? audio = null)
    {
        const double B = 0.04;
        var whole = new List<double>(); var partial = new List<double>();
        foreach (var k in beepsLocal)
        {
            bool touched = local.Any(c => k < c.End && k + B > c.Start);
            bool gone = local.Any(c => k >= c.Start && k + B <= c.End);
            if (!touched) whole.Add(Cuts.LocalToKept(local, k) / speed);
            else if (!gone) partial.Add(Cuts.LocalToKept(local, k) / speed);
        }
        var used = new HashSet<int>();
        int matched = 0; double maxD = 0;
        foreach (var x in whole)
        {
            int best = -1; double bd = 0.1;
            for (int i = 0; i < onsets.Count; i++) if (!used.Contains(i) && Math.Abs(onsets[i] - x) < bd) { bd = Math.Abs(onsets[i] - x); best = i; }
            if (best >= 0)
            {
                used.Add(best); matched++;
                // dokładny czas: pomiar w okolicy oczekiwanego miejsca (szczyt miejscowy, nie całego pliku)
                double exact = audio != null ? CutOnsetNear(audio, x) : onsets[best];
                maxD = Math.Max(maxD, Math.Abs(exact - x - _beepOffset));
            }
        }
        int extra = 0;
        for (int i = 0; i < onsets.Count; i++)
            if (!used.Contains(i) && !partial.Any(p => Math.Abs(onsets[i] - p) < 0.06)) extra++;
        return (whole.Count, matched, extra, maxD);
    }

    /// <summary>Stałe opóźnienie dźwięku względem obrazu tej samej drogi bez wycięć (np. ogranicznik przy suwakach – ok. 6 ms, jak w 2.0.1).</summary>
    private static double _beepOffset;

    // ---------- 2) 20 wycięć, przyspieszenie, osobne ścieżki ----------

    private static async Task CutManyTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- 20 wycięć, przyspieszenie 1,5×, osobne ścieżki dźwięku (60 s) ---");
        var src = await CutSourceAsync(dir, "zrodlo60-sciezki.mkv", 60, tracks: true);
        var rnd = new Random(210);
        var cuts = new List<TimeRange>();
        for (int i = 0; i < 20; i++)
        {
            // jak w edytorze: początek i koniec na siatce klatek źródła (SnapToFrame)
            double s = Math.Floor((1.2 + i * 2.85 + rnd.NextDouble() * 0.4) * CutFps) / CutFps;
            cuts.Add(new TimeRange(s, s + Math.Floor((0.3 + rnd.NextDouble() * 1.1) * CutFps) / CutFps));
        }
        var mix = new AudioMix(1, 0.5, 1, 2);
        var outFile = Path.Combine(dir, "wynik-20-wyciec.mp4");
        // synchronizacja co do próbki – bez przyspieszenia (atempo samo rozmywa początki dźwięków o kilkanaście ms, także bez wycięć)
        {
            var r1 = CutRequest(src, Path.Combine(dir, "wynik-20-wyciec-1x.mp4"), 0, 60, cuts, 1, true, null, null, mix);
            var o1 = await VideoConverter.ConvertAsync(r1, CutNoProgress, CancellationToken.None);
            // ta sama droga dźwięku bez wycięć – stałe opóźnienie ogranicznika (2.0.1) odliczane od wyniku
            var z1 = await VideoConverter.ConvertAsync(CutRequest(src, Path.Combine(dir, "wynik-bez-wyciec-1x.mp4"), 0, 60, null, 1, true, null, null, mix), CutNoProgress, CancellationToken.None);
            var za = await CutAudioAsync(z1.Path);
            _beepOffset = Enumerable.Range(1, 58).Select(k => CutOnsetNear(za, k) - k).Where(d => !double.IsNaN(d)).OrderBy(d => d).ElementAt(28);
            L($"     bez wycięć ta droga dźwięku ma stałe opóźnienie {_beepOffset * 1000:0.0} ms (jak w 2.0.1)");
            var a1 = await CutAudioAsync(o1.Path);
            var on1 = CutBeepOnsets(a1);
            var m1 = CutMatchBeeps(on1, Enumerable.Range(0, 60).Select(k => (double)k), r1.LocalCuts, 1, a1);
            var fr1 = await CutFrameNumbersAsync(o1.Path);
            var exp1 = Enumerable.Range(0, 1800).Where(n => !CutDropped(r1.LocalCuts, n)).ToList();
            L($"     1×: piknięcia całe {m1.Expected}, dopasowane {m1.Matched}, inne {m1.Extra}, maks. różnica {m1.MaxDiff * 1000:0.0} ms; klatki {fr1.Count}/{exp1.Count}");
            L("     wycięcia: " + string.Join(" ", r1.LocalCuts.Select(c => FormattableString.Invariant($"{c.Start:0.0000}-{c.End:0.0000}"))));
            int shown = 0;
            for (int i = 0; i < Math.Max(fr1.Count, exp1.Count) && shown < 6; i++)
                if (i >= fr1.Count || i >= exp1.Count || fr1[i] != exp1[i]) { L($"     klatka {i}: jest {(i < fr1.Count ? fr1[i] : -2)} ({(i < fr1.Count ? fr1[i] / 30.0 : 0):0.0000} s), powinno {(i < exp1.Count ? exp1[i] : -2)}"); shown++; }
            foreach (var k in Enumerable.Range(0, 60))
            {
                if (r1.LocalCuts.Any(c => k < c.End && k + 0.04 > c.Start)) continue;
                double x = Cuts.LocalToKept(r1.LocalCuts, k);
                var near = CutOnsetNear(a1, x) - _beepOffset;
                if (!(Math.Abs(near - x) < 0.003)) L(FormattableString.Invariant($"     piknięcie {k} s: powinno {x:0.0000}, jest {near:0.0000} ({(near - x) * 1000:0.0} ms)"));
            }
            Check(fr1.SequenceEqual(exp1), "20 wycięć: klatki co do jednej");
            Check(m1.Matched == m1.Expected && m1.Extra == 0 && m1.MaxDiff < 0.004, $"20 wycięć, ścieżki „system” + „mic” 50 %: dźwięk nie odjeżdża do końca (maks. {m1.MaxDiff * 1000:0.0} ms)");
        }
        var req = CutRequest(src, outFile, 0, 60, cuts, 1.5, true, null, null, mix);
        var res = await VideoConverter.ConvertAsync(req, CutNoProgress, CancellationToken.None);
        var local = req.LocalCuts;
        L($"     {Cuts.Describe(local)}, zostaje {req.Length:0.00} s → po przyspieszeniu {req.Length / 1.5:0.00} s");
        double dur = await FFmpeg.GetDurationAsync(res.Path);
        Check(Math.Abs(dur - req.Length / 1.5) < 0.06, $"długość {dur:0.000} s (powinno {req.Length / 1.5:0.000} s)");
        var frames = await CutFrameNumbersAsync(res.Path);
        bool noneCut = frames.All(n => n >= 0 && !CutDropped(local, n));
        bool mono = frames.Zip(frames.Skip(1)).All(p => p.Second > p.First);
        double maxV = 0;
        for (int i = 0; i < frames.Count; i++) maxV = Math.Max(maxV, Math.Abs(Cuts.LocalToKept(local, frames[i] / (double)CutFps) / 1.5 - i / (double)CutFps));
        Check(noneCut && mono, $"w wyniku żadnej wyciętej klatki, kolejność rosnąca ({frames.Count} kl.)");
        Check(maxV <= 1.0 / CutFps + 1e-6, $"każda klatka w swoim czasie po wycięciu i przyspieszeniu (maks. {maxV * 1000:0.0} ms)");
        var am = await CutAudioAsync(res.Path);
        var m = CutMatchBeeps(CutBeepOnsets(am), Enumerable.Range(0, 60).Select(k => (double)k), local, 1.5, am);
        // to samo przyspieszenie bez wycięć – ile rozmywa sam atempo (jak w 2.0.1)
        var b0 = await VideoConverter.ConvertAsync(CutRequest(src, Path.Combine(dir, "wynik-bez-wyciec-15x.mp4"), 0, 60, null, 1.5, true, null, null, mix), CutNoProgress, CancellationToken.None);
        var ab = await CutAudioAsync(b0.Path);
        var mb = CutMatchBeeps(CutBeepOnsets(ab), Enumerable.Range(0, 60).Select(k => (double)k), Array.Empty<TimeRange>(), 1.5, ab);
        L($"     1,5×: piknięcia całe {m.Expected}, dopasowane {m.Matched}, inne {m.Extra}, maks. różnica {m.MaxDiff * 1000:0.0} ms; bez wycięć (sam atempo) {mb.MaxDiff * 1000:0.0} ms");
        Check(m.Matched == m.Expected && m.Extra == 0 && m.MaxDiff <= mb.MaxDiff + 0.004, "1,5×: dźwięk z wycięciami odchodzi nie bardziej niż bez wycięć (+4 ms)");
    }

    // ---------- 3) części ----------

    private static async Task CutPartsTestAsync(string dir, string src, Action<string> L, Action<bool, string> Check)
    {
        L("--- podział na 3 części z wycięciami ---");
        var req = CutRequest(src, Path.Combine(dir, "czesci.mp4"), 0, 20, Cuts20);
        var parts = VideoConverter.SplitRequests(req, 3);
        double each = req.Length / 3;
        Check(parts.All(p => Math.Abs(p.Length - each) < 1e-6), $"części równe po wycięciu: {string.Join(" / ", parts.Select(p => p.Length.ToString("0.000", CultureInfo.InvariantCulture)))} s");
        var all = new List<int>();
        foreach (var p in parts)
        {
            var r = await VideoConverter.ConvertAsync(p, CutNoProgress, CancellationToken.None);
            all.AddRange(await CutFrameNumbersAsync(r.Path));
        }
        var expected = Enumerable.Range(0, 600).Where(n => !CutDropped(req.LocalCuts, n)).ToList();
        var missing = expected.Except(all).ToList();
        int dups = all.Count - all.Distinct().Count();
        // to samo bez wycięć (jak w 2.0.1): granica części nie leży na siatce klatek – ile klatek się powtarza / ginie
        var b = CutRequest(src, Path.Combine(dir, "czesci-bez.mp4"), 0, 20, null);
        var allB = new List<int>();
        foreach (var p in VideoConverter.SplitRequests(b, 3)) allB.AddRange(await CutFrameNumbersAsync((await VideoConverter.ConvertAsync(p, CutNoProgress, CancellationToken.None)).Path));
        int dupsB = allB.Count - allB.Distinct().Count(), missB = Enumerable.Range(0, 600).Except(allB).Count();
        L($"     z wycięciami: powtórzone {dups}, brak {missing.Count} ({string.Join(",", missing)}); bez wycięć (2.0.1): powtórzone {dupsB}, brak {missB}");
        Check(all.All(n => expected.Contains(n)) && dups <= Math.Max(dupsB, 2) && missing.Count <= Math.Max(missB, 2),
            "części razem = film bez wyciętych (na granicach części najwyżej tyle powtórzeń / braków co bez wycięć)");
    }

    // ---------- 4) GIF / WebP ----------

    private static async Task CutAnimationTestAsync(string dir, string src, Action<string> L, Action<bool, string> Check)
    {
        L("--- GIF i WebP z wycięciami ---");
        foreach (var fmt in new[] { AnimationExporter.Format.Gif, AnimationExporter.Format.WebP })
        {
            var req = CutRequest(src, Path.Combine(dir, fmt == AnimationExporter.Format.Gif ? "anim.gif" : "anim.webp"), 1, 12, Cuts20, 1, false)
                with { Target = TargetPlatform.Gif };
            var r = await AnimationExporter.ExportAsync(req, fmt, 10_000_000, CutW, CutNoProgress, CancellationToken.None);
            double d = await CutAnimDurationAsync(r.Path);
            Check(Math.Abs(d - req.Length) < 0.25, $"{fmt}: długość {d:0.00} s (po wycięciu {req.Length:0.00} s)");
        }
    }

    private static async Task<double> CutAnimDurationAsync(string file)
    {
        // liczba klatek × czas klatki (ffprobe -count_frames), dla GIF i WebP tak samo
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-hide_banner", "-i", file, "-c:v", "rawvideo", "-f", "null", "-" });
        var line = r.StdErr.Split('\n').LastOrDefault(l => l.Contains("time=")) ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(line, @"time=(\d+):(\d+):([\d.]+)");
        return m.Success ? int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : -1;
    }

    // ---------- 6) bez trzasków ----------

    private static async Task CutClickTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- sklejenia bez trzasków (ciągły ton 440 Hz, wycięcia w dowolnej fazie) ---");
        var src = await CutSourceAsync(dir, "zrodlo-ton.mkv", 12, tracks: false, beep: false);
        var cuts = new[] { new TimeRange(1.0113, 2.5071), new TimeRange(4.2037, 4.9001), new TimeRange(7.3333, 7.4412), new TimeRange(9.1, 10.0057) };
        var req = CutRequest(src, Path.Combine(dir, "wynik-ton.mp4"), 0, 12, cuts);
        var res = await VideoConverter.ConvertAsync(req, CutNoProgress, CancellationToken.None);
        var a = await CutAudioAsync(res.Path);
        var joins = Cuts.Kept(req.LocalCuts, 12).Select(k => Cuts.LocalToKept(req.LocalCuts, k.Start)).Where(t => t > 0.05).ToList();
        // druga różnica (ostre załamania przebiegu = trzask); szczyt przy sklejeniach kontra szczyty w zwykłych miejscach
        double D2(int i) => Math.Abs(a[i + 1] - 2 * a[i] + a[i - 1]);
        double PeakAround(double t, double half) { int c = (int)(t * 48000), h = (int)(half * 48000); double m = 0; for (int i = Math.Max(1, c - h); i < Math.Min(a.Length - 1, c + h); i++) m = Math.Max(m, D2(i)); return m; }
        double atJoins = joins.Max(t => PeakAround(t, 0.012));
        var normal = Enumerable.Range(0, 40).Select(k => 0.3 + k * 0.17).Where(t => joins.All(j => Math.Abs(j - t) > 0.05) && t < a.Length / 48000.0 - 0.1).Select(t => PeakAround(t, 0.012)).ToList();
        double typical = normal.OrderBy(x => x).ElementAt(normal.Count * 9 / 10);
        L($"     sklejenia: {string.Join(", ", joins.Select(j => j.ToString("0.000", CultureInfo.InvariantCulture)))} s; szczyt przy sklejeniu {atJoins:0.00000}, zwykle (90. centyl) {typical:0.00000}");
        Check(atJoins < typical * 2.5, $"przy sklejeniach bez trzasku (szczyt {atJoins / typical:0.00}× zwykłego)");
        // dla porównania: to samo sklejenie bez wyciszania dałoby skok przebiegu – ile? (liczone na źródle)
        double step = cuts.Max(c => Math.Abs(Math.Sin(2 * Math.PI * 440 * c.End) - Math.Sin(2 * Math.PI * 440 * c.Start)) / 8);
        L($"     (bez wyciszenia przy sklejeniu skok przebiegu sięgałby {step:0.000} – ok. {step / Math.Max(1e-9, typical):0}× zwykłego szczytu)");
    }

    // ---------- 7) edytor ----------

    private async Task CutEditorTestAsync(string dir, string src, Action<string> L, Action<bool, string> Check)
    {
        L("--- edytor: ✂ na osi, przywracanie, Ctrl+Z, podgląd przeskakuje wycięcia (bez dźwięku, okno na spodzie, bez fokusu) ---");
        var settings = AppSettings.Load();
        settings.Target = TargetPlatform.Discord; settings.Codec = VideoCodec.H264; settings.IncludeAudio = false; settings.ConvertImmediately = false;
        settings.MaxHeight = 0; settings.Fps = "auto"; settings.Speed = 1;
        var session = TempFiles.NewSession();
        var copy = Path.Combine(session, "nagranie.mp4");
        // podgląd (Media Foundation) nie odtworzy bezstratnego H.264 – kopia w zwykłym H.264, bez dźwięku (nic nie gra z głośników)
        await Ff190("-y", "-v", "error", "-i", src, "-an", "-c:v", "libx264", "-crf", "16", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "15", copy);
        var ed = new EditorWindow(copy, session, settings)
        {
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1200, Height = 900,
        };
        ed.Show();
        var h = new System.Windows.Interop.WindowInteropHelper(ed).Handle;
        ToBottom(h);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await ed.TestWaitMediaReadyAsync(sw, 8000);
        await Task.Delay(600);
        var cutBtn = (FrameworkElement)ed.FindName("CutButton");
        bool mutedBefore = ed.TestMuted;
        double full = ed.TestKeptLength;
        Check(ed.TestCuts.Count == 0 && Math.Abs(full - 20) < 0.1, $"na starcie bez wycięć, długość {ed.TestLengthText}");

        ed.TestSeek(2.0);
        L($"     ✂ przy 2,0 s: {RoutedClick(cutBtn)}");
        Check(ed.TestPendingCut is { } p0 && Math.Abs(p0 - 2.0) < 1e-6 && ed.TestTimeline.PendingCut != null && ed.TestCuts.Count == 0,
            $"pierwsze ✂ zaznacza początek ({ed.TestPendingCut:0.000} s), nic jeszcze nie wycina; podpowiedź: {ed.TestStatusText}");
        ed.TestSeek(3.5);
        L($"     ✂ przy 3,5 s: {RoutedClick(cutBtn)}");
        Check(ed.TestCuts.Count == 1 && Math.Abs(ed.TestCuts[0].Start - 2.0) < 1e-6 && Math.Abs(ed.TestCuts[0].End - 3.5) < 1e-6 && ed.TestPendingCut == null,
            $"drugie ✂ wycina 2,0–3,5 s: {string.Join(" ", ed.TestCuts)}");
        Check(Math.Abs(ed.TestKeptLength - 18.5) < 0.01 && ed.TestRangeText.Contains("wycięty fragment"), $"długość {ed.TestLengthText}, opis: {ed.TestRangeText}");
        Check(ed.TestTimeline.RestoreButtons.Count == 1, "na osi czerwony pasek z przyciskiem ↺");
        // drugie wycięcie od końca do początku (znacznik cofnięty) i nachodzące na pierwsze – scalenie
        ed.TestSeek(9.0); RoutedClick(cutBtn); ed.TestSeek(8.0); RoutedClick(cutBtn);
        Check(ed.TestCuts.Count == 2 && Math.Abs(ed.TestCuts[1].Start - 8) < 1e-6 && Math.Abs(ed.TestCuts[1].End - 9) < 1e-6, $"wycięcie zaznaczone od końca: {string.Join(" ", ed.TestCuts)}");
        ed.TestSeek(3.0); RoutedClick(cutBtn); ed.TestSeek(4.0); RoutedClick(cutBtn);
        Check(ed.TestCuts.Count == 2 && Math.Abs(ed.TestCuts[0].End - 4.0) < 1e-6, $"nachodzące wycięcia scalone: {string.Join(" ", ed.TestCuts)}");
        // całego filmu nie da się wyciąć
        ed.TestSeek(0); RoutedClick(cutBtn); ed.TestSeek(20); RoutedClick(cutBtn);
        Check(ed.TestCuts.Count == 2, $"wycięcie całości odrzucone: {ed.TestStatusText}");
        // ↺ przywraca jeden fragment; Ctrl+Z cofa (także scalenie)
        ed.UpdateLayout();
        var restore = ed.TestTimeline.RestoreButtons.First(b => b.Tag is TimeRange t && Math.Abs(t.Start - 8) < 1e-6);
        L($"     ↺ na 8–9 s: {RoutedClick(restore)}");
        Check(ed.TestCuts.Count == 1 && Math.Abs(ed.TestKeptLength - 18) < 0.01, $"↺ przywrócił 8–9 s: {string.Join(" ", ed.TestCuts)}, długość {ed.TestLengthText}");
        ed.TestCtrlZ();
        Check(ed.TestCuts.Count == 2, $"Ctrl+Z: przywrócenie cofnięte ({string.Join(" ", ed.TestCuts)})");
        ed.TestCtrlZ();
        Check(ed.TestCuts.Count == 2 && Math.Abs(ed.TestCuts[0].End - 3.5) < 1e-6, $"Ctrl+Z: scalenie cofnięte ({string.Join(" ", ed.TestCuts)})");
        var req = ed.TestBuildRequest();
        Check(req.Cuts?.Count == 2 && Math.Abs(req.Length - 17.5) < 0.01, $"konwersja dostaje wycięcia, długość {req.Length:0.00} s");
        Check(ed.TestRangeText.Contains("szacunkowo") || ed.TestRangeText.Contains("wycięte"), $"szacunek liczony z długości po wycięciu: {ed.TestRangeText}");

        // podgląd: odtwarzanie przez wycięcie 2,0–3,5 s
        ed.TestSeek(1.4);
        int skips0 = ed.TestSkips;
        ed.TestPlay();
        mutedBefore = ed.TestMuted; // 2.1.3: podgląd wyciszony przy pauzie, dźwięk od Play – porównanie z trakcie odtwarzania
        var seen = new List<double>();
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        while (t0.ElapsedMilliseconds < 3500 && ed.TestTimeline.Position < 4.2) { seen.Add(ed.TestTimeline.Position); await Task.Delay(15); }
        double reached = ed.TestTimeline.Position;
        ed.TestPause();
        int inside = seen.Count(x => x > 2.08 && x < 3.45);
        L($"     odtwarzanie od 1,4 s: {seen.Count} odczytów, w wycięciu {inside}, doszło do {reached:0.00} s w {t0.ElapsedMilliseconds} ms, przeskoków {ed.TestSkips - skips0}");
        Check(ed.TestSkips > skips0 && inside == 0 && reached > 3.6, "podgląd przeskakuje wycięty kawałek (znacznik nie wchodzi w czerwony pasek)");
        await Task.Delay(300);
        Check(ed.TestPlayerPosition > 3.4 && ed.TestMuted == mutedBefore, $"po pauzie podgląd zostaje w miejscu ({ed.TestPlayerPosition:0.00} s), wyciszenie bez zmian przy samej pauzie (błąd 1.6.4 nie wraca)");
        // start w środku wycięcia – od jego końca
        ed.TestSeek(2.6);
        ed.TestPlay();
        await Task.Delay(250);
        double startedAt = ed.TestTimeline.Position;
        ed.TestPause();
        Check(startedAt >= 3.5, $"odtwarzanie z wyciętego miejsca rusza od końca wycięcia ({startedAt:0.00} s)");
        ed.TestCloseQuietly();
    }
}
#endif
