#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// --test-edytor190 "folder" – 1.9.0: rozmycie fragmentu i płynne przybliżenie.
/// 1) tor przybliżenia liczbowo (położenie, prędkość, przyspieszenie, granice kadru) i to samo zmierzone na klatkach FFmpeg;
/// 2) rozmycie na małym tekście (dwa różne teksty → prawie ten sam obraz), z kadrem, przycięciem, częściami, GIF/WebP;
/// 3) edytor: narzędzie „Rozmyj”, przełącznik przybliżenia, bloki na osi (przesuwanie, długość, usuwanie, +), ustawianie miejsca;
/// 4) podgląd kontra wynik (okno edytora na spodzie ekranu, przechwycone przez WGC – bez fokusu, nic nie zasłania).
/// Sztuczne filmy, osobny folder, bez dźwięku.
/// </summary>
public partial class App
{
    private bool RunEditor190TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-edytor190", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Editor190TestAsync(e.Args[i + 1]);
        return true;
    }

    private static readonly IProgress<ConvertProgress> NoProgress = new VideoConverter.SyncProgress<ConvertProgress>(_ => { });

    private static async Task Ff190(params string[] args)
    {
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args);
        if (r.ExitCode != 0) throw new InvalidOperationException("ffmpeg: " + r.StdErr.Trim());
    }

    /// <summary>Klatka (albo jej fragment) jako RGB24, opcjonalnie przeskalowana.</summary>
    internal static async Task<byte[]> FrameRgbAsync(string video, double t, string vf)
    {
        var raw = Path.GetTempFileName();
        try
        {
            var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-ss", FFmpeg.Inv(t, "0.000"), "-i", video, "-frames:v", "1",
                "-vf", vf + ",format=rgb24", "-f", "rawvideo", raw });
            if (r.ExitCode != 0) throw new InvalidOperationException(r.StdErr);
            return File.ReadAllBytes(raw);
        }
        finally { try { File.Delete(raw); } catch { } }
    }

    /// <summary>Wyrównanie jasności i kontrastu (każdy kanał do średniej 128, odchylenia 40).</summary>
    private static void Normalize(byte[] rgb)
    {
        for (int c = 0; c < 3; c++)
        {
            double s = 0, s2 = 0; int n = rgb.Length / 3;
            for (int i = c; i < rgb.Length; i += 3) { s += rgb[i]; s2 += rgb[i] * (double)rgb[i]; }
            double m = s / n, sd = Math.Sqrt(Math.Max(1, s2 / n - m * m));
            for (int i = c; i < rgb.Length; i += 3) rgb[i] = (byte)Math.Clamp(128 + (rgb[i] - m) / sd * 40, 0, 255);
        }
    }

    private static double MeanAbsDiff(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n == 0) return 999;
        long s = 0;
        for (int i = 0; i < n; i++) s += Math.Abs(a[i] - b[i]);
        return s / (double)n;
    }

    /// <summary>Energia drobnych szczegółów: średnia |Laplasjan| jasności (tekst = dużo, gładka plama = prawie 0).</summary>
    private static double Detail(byte[] rgb, int w, int h)
    {
        double Y(int x, int y) { int i = (y * w + x) * 3; return 0.299 * rgb[i] + 0.587 * rgb[i + 1] + 0.114 * rgb[i + 2]; }
        double s = 0; int n = 0;
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++) { s += Math.Abs(4 * Y(x, y) - Y(x - 1, y) - Y(x + 1, y) - Y(x, y - 1) - Y(x, y + 1)); n++; }
        return n > 0 ? s / n : 0;
    }

    private async Task Editor190TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-edytor190.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        try
        {
            FFmpeg.Locate();
            await ZoomMathTestAsync(dir, L, Check);
            await ZoomFfmpegTestAsync(dir, L, Check);
            await BlurOutputTestAsync(dir, L, Check);
            await EditorUiTestAsync(dir, L, Check);
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        L($"WYNIK: {ok} OK, {bad} błędów");
        _tray?.Dispose();
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    // ---------- 1) tor przybliżenia: liczby ----------

    private static readonly (double T, double X, double Y)[] SampleClicks =
    {
        (1.2, 300, 200), (2.0, 1500, 820), (3.1, 1550, 860), // trzy blisko – jeden blok z przejazdem (drugi i trzeci: martwa strefa)
        (8.0, 30, 1060),                                     // róg – dociśnięcie do krawędzi
        (12.0, 960, 540), (12.4, 970, 545),                  // podwójne kliknięcie w środku
    };

    private Task ZoomMathTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- przybliżenie: tor (liczby, 60 kl./s) ---");
        var blocks = ZoomPath.FromClicks(SampleClicks, 16);
        L($"bloki z kliknięć: {string.Join("; ", blocks.Select(b => $"{b.Start:0.00}–{b.End:0.00} s, {b.Focus.Count} pkt"))}");
        Check(blocks.Count == 3, $"6 kliknięć → 3 bloki (bliskie scalone): {blocks.Count}");
        Check(blocks.Zip(blocks.Skip(1)).All(p => p.First.End <= p.Second.Start + 1e-9), "bloki nie nachodzą na siebie");
        var frame = new Rect(0, 0, 1920, 1080);
        var path = new ZoomPath(blocks, frame);
        double dt = 1 / 60.0;
        var pos = new List<ZoomPath.View>();
        for (double t = 0; t <= 16; t += dt) pos.Add(path.At(t));
        bool inBounds = pos.All(v => v.X >= -1e-6 && v.Y >= -1e-6 && v.X + v.W <= 1920 + 1e-6 && v.Y + v.W * 1080 / 1920 <= 1080 + 1e-6 && v.W > 100);
        Check(inBounds, "widok zawsze w granicach kadru (bez czarnych brzegów)");
        // prędkość i przyspieszenie (px/kl., px/kl.²) środka i szerokości
        double maxV = 0, maxA = 0, maxJ = 0;
        var c = pos.Select(v => (X: v.X + v.W / 2, Y: v.Y + v.W * 9 / 32, W: v.W)).ToList();
        var vel = new List<(double, double, double)>();
        for (int i = 1; i < c.Count; i++) vel.Add((c[i].X - c[i - 1].X, c[i].Y - c[i - 1].Y, c[i].W - c[i - 1].W));
        var acc = new List<(double, double, double)>();
        for (int i = 1; i < vel.Count; i++) acc.Add((vel[i].Item1 - vel[i - 1].Item1, vel[i].Item2 - vel[i - 1].Item2, vel[i].Item3 - vel[i - 1].Item3));
        static double M((double, double, double) v) => Math.Max(Math.Abs(v.Item1), Math.Max(Math.Abs(v.Item2), Math.Abs(v.Item3)));
        maxV = vel.Max(M); maxA = acc.Max(M);
        for (int i = 1; i < acc.Count; i++) maxJ = Math.Max(maxJ, M((acc[i].Item1 - acc[i - 1].Item1, acc[i].Item2 - acc[i - 1].Item2, acc[i].Item3 - acc[i - 1].Item3)));
        L($"     największa prędkość {maxV:0.0} px/kl., przyspieszenie {maxA:0.00} px/kl.², zmiana przyspieszenia {maxJ:0.000} px/kl.³");
        // skok położenia = prędkość > 60 px/kl.; skok prędkości = przyspieszenie > 3 px/kl.²; skok przyspieszenia (szarpnięcie) > 0,6
        // skok położenia: przesunięcie o ponad 4 % szerokości w jednej klatce; skok prędkości: zmiana prędkości w jednej klatce
        // większa niż 20 % największej prędkości; skok przyspieszenia: zmiana w jednej klatce > 35 % największego przyspieszenia
        // (zwykłe przejście liniowe ma skok prędkości 100 %, „smoothstep” – skok przyspieszenia 100 %)
        Check(maxV < 1920 * 0.04, $"bez skoków położenia (maks. {maxV:0.0} px na klatkę)");
        Check(maxA / maxV < 0.2, $"prędkość bez skoków (maks. zmiana w klatce {maxA / maxV:P0} największej prędkości)");
        Check(maxJ / maxA < 0.35, $"przyspieszenie bez skoków (maks. zmiana w klatce {maxJ / maxA:P0} największego przyspieszenia)");
        // prędkość w klatkach kluczowych = 0 (start i stop bez szarpnięcia)
        double edgeV = path.Keys.Select(k => M(Vel(path, k.T, dt))).Max();
        Check(edgeV < 0.05, $"start i zatrzymanie kamery łagodne (prędkość w punktach kluczowych ≤ {edgeV:0.000} px/kl.)");
        // w chwili kliknięcia punkt kliknięcia jest w widoku
        bool seen = SampleClicks.All(k => { var v = path.At(k.T + 0.01); return k.X >= v.X - 1 && k.X <= v.X + v.W + 1 && k.Y >= v.Y - 1 && k.Y <= v.Y + v.W * 9 / 16 + 1; });
        Check(seen, "w chwili każdego kliknięcia miejsce kliknięcia jest w przybliżonym widoku");
        var corner = path.At(9.0);
        Check(corner.X < 0.01 && Math.Abs(corner.Y + corner.W * 9 / 16 - 1080) < 0.01, $"kliknięcie w rogu: widok dociśnięty do krawędzi ({corner.X:0.0},{corner.Y:0.0})");
        Check(path.At(0.2).W == 1920 && path.At(15.9).W == 1920, "poza blokami cały kadr");
        File.WriteAllLines(Path.Combine(dir, "tor-przyblizenia.csv"), pos.Select((v, i) => FormattableString.Invariant($"{i * dt:0.0000};{v.X:0.000};{v.Y:0.000};{v.W:0.000}")).Prepend("t;x;y;szer"));
        return Task.CompletedTask;
    }

    private static (double, double, double) Vel(ZoomPath p, double t, double dt)
    {
        var a = p.At(t - dt / 2); var b = p.At(t + dt / 2);
        return (b.X + b.W / 2 - a.X - a.W / 2, b.Y - a.Y, b.W - a.W);
    }

    // ---------- 1b) to samo zmierzone na klatkach z FFmpeg ----------

    private async Task ZoomFfmpegTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- przybliżenie: klatki z FFmpeg kontra tor ---");
        // obraz-gradient: R = x, G = y – ze średnich kolorów klatki da się odczytać, który fragment źródła widać
        const int W = 1280, H = 720;
        var grad = Path.Combine(dir, "gradient.png");
        var src = Path.Combine(dir, "gradient-60fps.mkv");
        if (!File.Exists(src))
        {
            await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", $"color=black:s={W}x{H},format=rgb24", "-vf", "geq=r='X/W*255':g='Y/H*255':b=128", "-frames:v", "1", grad);
            await Ff190("-y", "-v", "error", "-loop", "1", "-framerate", "60", "-t", "10", "-i", grad, "-c:v", "ffv1", "-pix_fmt", "bgr0", src);
        }
        var clicks = new (double T, double X, double Y)[] { (2.0, 200, 150), (3.0, 1100, 600), (7.0, 640, 360) };
        var blocks = ZoomPath.FromClicks(clicks, 10);
        double trim = 1.0; // przycięty początek – czas w filtrze musi się przesunąć
        var req = new ConvertRequest(src, "", trim, 9.5, TargetPlatform.NoLimit, VideoCodec.H264, false, "60", 0, 1, null,
            Zoom: new ZoomRequest(blocks, W, H, 60));
        var args = new List<string> { "-y", "-v", "error" };
        const int ow = 320, oh = 180;
        VideoConverter.AddInputAndGraph(args, req, $"scale={ow}:{oh}:flags=area,format=rgb24", false);
        var raw = Path.Combine(dir, "zoom-klatki.rgb");
        args.AddRange(new[] { "-f", "rawvideo", raw });
        var sw = Stopwatch.StartNew();
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args);
        Check(r.ExitCode == 0, $"FFmpeg z filtrem przybliżenia: {sw.ElapsedMilliseconds} ms {r.StdErr.Trim()}");
        if (r.ExitCode != 0) return;
        var bytes = File.ReadAllBytes(raw);
        int fs = ow * oh * 3, frames = bytes.Length / fs;
        Check(Math.Abs(frames - 8.5 * 60) <= 2, $"liczba klatek {frames} (8,5 s × 60)");
        var path = new ZoomPath(blocks, new Rect(0, 0, W, H));
        double maxErr = 0, maxErrW = 0; int worst = 0;
        var meas = new List<(double Cx, double Cy, double Wd)>();
        for (int f = 0; f < frames; f++)
        {
            int o = f * fs;
            double sr = 0, sg = 0, l = 0, rr = 0;
            for (int i = 0; i < ow * oh; i++) { sr += bytes[o + i * 3]; sg += bytes[o + i * 3 + 1]; }
            for (int y = 0; y < oh; y++) { l += bytes[o + (y * ow) * 3]; rr += bytes[o + (y * ow + ow - 1) * 3]; }
            double cx = sr / (ow * oh) / 255 * W, cy = sg / (ow * oh) / 255 * H;
            double wd = (rr - l) / oh / 255 * W * ow / (ow - 1.0);
            meas.Add((cx, cy, wd));
            var v = path.At(trim + f / 60.0);
            double ex = v.X + v.W / 2, ey = v.Y + v.W * H / W / 2;
            double err = Math.Max(Math.Abs(cx - ex), Math.Abs(cy - ey));
            if (err > maxErr) { maxErr = err; worst = f; }
            maxErrW = Math.Max(maxErrW, Math.Abs(wd - v.W));
        }
        L($"     największa różnica środka widoku: {maxErr:0.0} px (klatka {worst}), szerokości: {maxErrW:0.0} px");
        Check(maxErr < 6 && maxErrW < 12, "klatki z FFmpeg idą dokładnie torem z edytora (także po przycięciu początku)");
        // płynność zmierzona na samych klatkach: przyspieszenie (druga różnica) takie jak w torze, bez dodatkowych skoków
        // szum pomiaru (8-bitowy gradient) = odchyłka w klatkach, w których kamera się porusza jednostajnie albo stoi w przybliżeniu
        double maxA = 0, maxDev = 0, noise = 0;
        double C(int f) { var v = path.At(trim + f / 60.0); return v.X + v.W / 2; }
        for (int i = 2; i < meas.Count; i++)
        {
            double am = meas[i].Cx - 2 * meas[i - 1].Cx + meas[i - 2].Cx;
            double ap = C(i) - 2 * C(i - 1) + C(i - 2);
            maxA = Math.Max(maxA, Math.Abs(ap));
            maxDev = Math.Max(maxDev, Math.Abs(am - ap));
            var v = path.At(trim + i / 60.0);
            if (v.W < W - 1 && Math.Abs(C(i) - C(i - 2)) < 1e-6) noise = Math.Max(noise, Math.Abs(am));
        }
        File.WriteAllLines(Path.Combine(dir, "zoom-klatki.csv"), meas.Select((m, i) => FormattableString.Invariant($"{i};{m.Cx:0.00};{C(i):0.00};{m.Cy:0.00};{m.Wd:0.0};{path.At(trim + i / 60.0).W:0.0}")).Prepend("kl;cx;cx_tor;cy;szer;szer_tor"));
        L($"     przyspieszenie w torze do {maxA:0.00} px/kl.², odchyłka na klatkach do {maxDev:0.00}, szum pomiaru (kamera stoi) {noise:0.00}");
        // zgubiona / powtórzona klatka albo skok = odchyłka prędkości rzędu całej prędkości (tu do ~20 px/kl.)
        double maxV = 0, velDev = 0;
        for (int i = 1; i < meas.Count; i++) { maxV = Math.Max(maxV, Math.Abs(C(i) - C(i - 1))); velDev = Math.Max(velDev, Math.Abs(meas[i].Cx - meas[i - 1].Cx - (C(i) - C(i - 1)))); }
        L($"     prędkość w torze do {maxV:0.0} px/kl., odchyłka prędkości na klatkach do {velDev:0.00} px/kl.");
        Check(velDev < Math.Max(1.0, maxV * 0.05), "na klatkach bez szarpnięć, zgubionych i powtórzonych klatek (prędkość zgodna z torem)");
        // ułamki piksela: przy powolnym ruchu położenie zmienia się o mniej niż 1 px na klatkę, ale nie stoi i nie skacze o całe piksele
        int slow = 0, frac = 0;
        for (int i = 1; i < meas.Count; i++)
        {
            double d = Math.Abs(meas[i].Cx - meas[i - 1].Cx);
            if (d > 0.05 && d < 0.95) frac++;
            if (d > 0.05) slow++;
        }
        Check(frac > 10, $"ruch z dokładnością do ułamka piksela ({frac} klatek z przesunięciem < 1 px)");
        try { File.Delete(raw); } catch { }
    }

    // ---------- 2) rozmycie: wynik ----------

    private async Task<(string A, string B)> TextClipsAsync(string dir)
    {
        // dwa filmy z małym tekstem (14 px) – różna treść w tym samym miejscu; reszta obrazu taka sama (kolorowe pasy, ruchomy kwadrat)
        var a = Path.Combine(dir, "tekst-a.mp4"); var b = Path.Combine(dir, "tekst-b.mp4");
        string Font = "C\\:/Windows/Fonts/arial.ttf";
        string Vf(string t1, string t2) =>
            $"drawbox=x=0:y=0:w=1280:h=60:color=0x3050A0:t=fill,drawbox=x='mod(t*200,1200)':y=600:w=60:h=60:color=yellow:t=fill," +
            $"drawtext=fontfile='{Font}':text='{t1}':x=200:y=300:fontsize=14:fontcolor=black," +
            $"drawtext=fontfile='{Font}':text='{t2}':x=200:y=320:fontsize=14:fontcolor=black";
        if (!File.Exists(a))
            await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", "color=0xF0F0F0:s=1280x720:r=30:d=6", "-vf", Vf("Haslo\\: kot123 bank PL61 1090", "login\\: jan.kowalski"), "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", a);
        if (!File.Exists(b))
            await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", "color=0xF0F0F0:s=1280x720:r=30:d=6", "-vf", Vf("PIN\\: 9904 karta 4111 2222", "email\\: ola@poczta.xx"), "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", b);
        return (a, b);
    }

    private static readonly Rect TextRect = new(190, 290, 260, 50); // obejmuje oba wiersze tekstu

    private async Task BlurOutputTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- rozmycie: wynik konwersji ---");
        var (a, b) = await TextClipsAsync(dir);
        var ann = new Annotation { Kind = AnnotationKind.Blur, P1 = TextRect.TopLeft, P2 = TextRect.BottomRight, Start = 0.5, End = 4.5 };
        var blur = BlurArea.From(ann, new Size(1280, 720));
        L($"     prostokąt {blur.X},{blur.Y} {blur.W}×{blur.H}, blok {blur.Block} px, σ {blur.Sigma:0.#}");
        Check(blur.Block >= 20, $"blok pikselozy ≥ 20 px (litery mają ~10 px): {blur.Block}");
        async Task<string> Conv(string input, string name, Func<ConvertRequest, ConvertRequest>? tweak = null)
        {
            var outp = Path.Combine(dir, name);
            var req = new ConvertRequest(input, outp, 0, 6, TargetPlatform.NoLimit, VideoCodec.H264, false, "30", 0, 1, null, Blurs: new[] { blur });
            if (tweak != null) req = tweak(req);
            var res = await VideoConverter.ConvertAsync(req, NoProgress, CancellationToken.None);
            return res.Path;
        }
        var oa = await Conv(a, "rozmyte-a.mp4");
        var ob = await Conv(b, "rozmyte-b.mp4");
        string crop = $"crop={blur.W}:{blur.H}:{blur.X}:{blur.Y}";
        var srcA = await FrameRgbAsync(a, 2, crop); var srcB = await FrameRgbAsync(b, 2, crop);
        var fa = await FrameRgbAsync(oa, 2, crop); var fb = await FrameRgbAsync(ob, 2, crop);
        double before = MeanAbsDiff(srcA, srcB), after = MeanAbsDiff(fa, fb);
        L($"     różnica dwóch różnych tekstów: przed {before:0.00}, po rozmyciu {after:0.00} (0–255)");
        // ten sam tekst w dwóch konwersjach: szum inny za każdym razem (dopasowywanie „na próbę” nie zadziała)
        var oa2 = await Conv(a, "rozmyte-a2.mp4");
        var fa2 = await FrameRgbAsync(oa2, 2, crop);
        double same = MeanAbsDiff(fa, fa2);
        L($"     ten sam tekst, dwie konwersje: różnica {same:0.00}");
        Check(same > 0.3, "szum na blokach inny przy każdej konwersji");
        // szum jest losowy przy każdej konwersji, więc „after” to głównie szum – porównanie z „same” wystarcza
        // (wcześniejszy warunek after < before/3 przy mocniejszym szumie dawał fałszywy błąd: 8,05 wobec 7,55 tego samego tekstu)
        Check(after < same * 1.6 + 0.5, "dwa różne teksty po rozmyciu różnią się nie bardziej niż ten sam tekst w dwóch konwersjach – nie da się ich odróżnić ani odczytać");
        double dSrc = Detail(srcA, blur.W, blur.H), dOut = Detail(fa, blur.W, blur.H);
        L($"     drobne szczegóły (|Laplasjan|): tekst {dSrc:0.00}, rozmyty {dOut:0.00}");
        Check(dOut < dSrc / 25, "w rozmytym miejscu nie zostają krawędzie liter");
        // poza prostokątem obraz bez zmian; poza czasem – tekst widoczny
        var outsideSrc = await FrameRgbAsync(a, 2, "crop=400:60:0:0"); var outsideOut = await FrameRgbAsync(oa, 2, "crop=400:60:0:0");
        Check(MeanAbsDiff(outsideSrc, outsideOut) < 3, $"poza prostokątem obraz bez zmian (różnica {MeanAbsDiff(outsideSrc, outsideOut):0.00})");
        var lateSrc = await FrameRgbAsync(a, 5.2, crop); var lateOut = await FrameRgbAsync(oa, 5.2, crop);
        Check(MeanAbsDiff(lateSrc, lateOut) < 3, "po czasie rozmycia (5,2 s) tekst znów widoczny");
        // przycięty początek: czas rozmycia liczony od nowego początku
        var trimmed = await Conv(a, "rozmyte-przyciete.mp4", r => r with { TrimStart = 2.0, TrimEnd = 6 });
        var t1 = await FrameRgbAsync(trimmed, 1.0, crop); // = 3,0 s źródła, w czasie rozmycia
        var t3 = await FrameRgbAsync(trimmed, 3.2, crop); // = 5,2 s źródła, po
        Check(Detail(t1, blur.W, blur.H) < dSrc / 25 && Detail(t3, blur.W, blur.H) > dSrc / 2, $"z przyciętym początkiem rozmycie w dobrym czasie ({Detail(t1, blur.W, blur.H):0.00} / {Detail(t3, blur.W, blur.H):0.00})");
        // kadr: rozmycie zostaje na tekście (prostokąt w układzie źródła, kadr po nim)
        var cropped = await Conv(a, "rozmyte-kadr.mp4", r => r with { Crop = new CropRect(100, 200, 640, 360) });
        var cc = await FrameRgbAsync(cropped, 2, $"crop={blur.W}:{blur.H}:{blur.X - 100}:{blur.Y - 200}");
        Check(Detail(cc, blur.W, blur.H) < dSrc / 25, $"z kadrem rozmycie zostaje na tekście ({Detail(cc, blur.W, blur.H):0.00})");
        // części: każda część rozmyta we właściwym czasie
        var parts = await VideoConverter.ConvertSplitAsync(new ConvertRequest(a, Path.Combine(dir, "rozmyte-czesci.mp4"), 0, 6, TargetPlatform.Custom, VideoCodec.H264,
            false, "30", 0, 1, SizeWindow.FromLimit(400_000), Blurs: new[] { blur }), NoProgress, CancellationToken.None, VideoConverter.SplitMode.On);
        if (parts.Count > 1)
        {
            var p2 = parts[1].Path;
            var info2 = await MediaInfo.ProbeAsync(p2);
            var f2 = await FrameRgbAsync(p2, 0.5, $"scale=1280:720,{crop}");
            L($"     części: {parts.Count}, druga {info2.Width}×{info2.Height}");
            Check(Detail(f2, blur.W, blur.H) < dSrc / 15, $"druga część też rozmyta ({Detail(f2, blur.W, blur.H):0.00})");
        }
        else L($"     części: {parts.Count} (film zmieścił się w jednym pliku – podział nie sprawdzony)");
        // GIF i WebP z rozmyciem, kadrem i przybliżeniem naraz
        var zoom = new ZoomRequest(new List<ZoomBlock> { new() { Start = 1, End = 4, Level = 2, Focus = { new ZoomFocus(2, 320, 315) } } }, 1280, 720, 30);
        foreach (var fmt in new[] { AnimationExporter.Format.Gif, AnimationExporter.Format.WebP })
        {
            var outp = Path.Combine(dir, fmt == AnimationExporter.Format.Gif ? "anim.gif" : "anim.webp");
            var req = new ConvertRequest(a, outp, 0, 5, TargetPlatform.Gif, VideoCodec.H264, false, "15", 0, 1, null,
                Crop: new CropRect(100, 200, 640, 360), Blurs: new[] { blur }, Zoom: zoom);
            try
            {
                var res = await AnimationExporter.ExportAsync(req, fmt, 8_000_000, 1280, NoProgress, CancellationToken.None);
                // klatka 2 s: przybliżony (2×) kadr, środek na tekście – rozmyty, więc bez szczegółów
                // wzór ditheringu GIF-a to też „szczegóły” – przed pomiarem lekkie rozmycie, to samo dla porównania na źródle z tym samym kadrem i przybliżeniem
                const string m = "scale=640:360:flags=area,gblur=sigma=1.5,crop=200:60:120:150";
                var fr = await FrameRgbAsync(res.Path, 2.0, m);
                var plain = await AnimationExporter.ExportAsync(req with { Output = outp + ".bez" + Path.GetExtension(outp), Blurs = null }, fmt, 8_000_000, 1280, NoProgress, CancellationToken.None);
                var fp = await FrameRgbAsync(plain.Path, 2.0, m);
                double dB = Detail(fr, 200, 60), dP = Detail(fp, 200, 60);
                Check(File.Exists(res.Path) && dB < dP / 5, $"{fmt}: z kadrem, przybliżeniem i rozmyciem ({res.Summary}), tekst nieczytelny (szczegóły {dB:0.00}, bez rozmycia {dP:0.00})");
            }
            catch (Exception ex) { Check(false, $"{fmt}: {ex.Message}"); }
        }
    }

    // ---------- 3+4) edytor ----------

    private async Task EditorUiTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- edytor: narzędzie „Rozmyj”, przybliżenie, podgląd kontra wynik ---");
        {
            // sam efekt pikselozy (renderowanie programowe): tekst → bloki
            var tb = new System.Windows.Controls.TextBlock { Text = "Haslo: kot123 bank", FontSize = 14, Background = Brushes.White, Width = 260, Height = 50 };
            var host = new System.Windows.Controls.Border { Child = tb, Effect = null };
            tb.Effect = new PixelateEffect { Cells = new Point(13, 3) };
            host.Measure(new Size(260, 50)); host.Arrange(new Rect(0, 0, 260, 50));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(260, 50, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(host);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var fs = File.Create(Path.Combine(dir, "pikseloza-efekt.png"))) enc.Save(fs);
        }
        var (a, _) = await TextClipsAsync(dir);
        var settings = AppSettings.Load();
        settings.Target = TargetPlatform.NoLimit; settings.Codec = VideoCodec.H264; settings.IncludeAudio = false; settings.ConvertImmediately = false;
        settings.MaxHeight = 0; settings.Fps = "30"; settings.Speed = 1;
        var session = TempFiles.NewSession();
        var copy = Path.Combine(session, "nagranie.mp4");
        File.Copy(a, copy, true);
        // kliknięcia jak z nagrywania (piksele filmu, sekundy)
        File.WriteAllText(Path.Combine(session, InputLog.ClicksFile), JsonSerializer.Serialize(new InputLog.SavedClicks(1280, 720,
            new List<InputLog.SavedClick> { new(1.5, 320, 315, 0), new(2.2, 330, 318, 0) })));
        // okno na ekranie, ale na spodzie i bez fokusu – WGC przechwyci podgląd (okna poza ekranem system nie rysuje)
        var ed = new EditorWindow(copy, session, settings)
        {
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1300, Height = 980,
        };
        ed.Show();
        var h = new WindowInteropHelper(ed).Handle;
        ToBottom(h);
        var sw = Stopwatch.StartNew();
        await ed.TestWaitMediaReadyAsync(sw, 8000);
        await Task.Delay(800);
        ToBottom(h);

        // narzędzie „Rozmyj”: prawdziwe kliknięcie przycisku, potem przeciągnięcie na podglądzie
        L($"     przycisk „Rozmyj”: {RoutedClick(ed.TestBlurToolButton)}");
        Check(ed.TestTool == AnnotationKind.Blur, $"narzędzie po kliknięciu: {ed.TestTool}");
        ed.TestSeek(1.0);
        var layer = ed.TestAnnotationLayer;
        layer.TestDown(layer.VideoToLayer(TextRect.TopLeft));
        layer.TestMove(layer.VideoToLayer(new Point(TextRect.X + 100, TextRect.Y + 20)));
        layer.TestMove(layer.VideoToLayer(TextRect.BottomRight));
        layer.TestUp(layer.VideoToLayer(TextRect.BottomRight));
        Check(ed.TestCount == 1 && ed.TestDescribe(0).StartsWith("Blur"), $"przeciągnięcie dodało rozmycie: {ed.TestDescribe(0)}");
        // przesunięcie zaznaczonego rozmycia (jak ramka) i powrót
        ed.TestSetToolSelect();
        var mid = new Point(TextRect.X + TextRect.Width / 2, TextRect.Y + TextRect.Height / 2);
        layer.TestDown(layer.VideoToLayer(mid)); layer.TestMove(layer.VideoToLayer(mid + new Vector(40, 0))); layer.TestUp(layer.VideoToLayer(mid + new Vector(40, 0)));
        bool moved = ed.TestDescribe(0).Contains($"({TextRect.X + 40:0},");
        layer.TestDown(layer.VideoToLayer(mid + new Vector(40, 0))); layer.TestMove(layer.VideoToLayer(mid)); layer.TestUp(layer.VideoToLayer(mid));
        Check(moved && ed.TestDescribe(0).Contains($"({TextRect.X:0},"), $"rozmycie da się przesunąć jak ramkę: {ed.TestDescribe(0)}");

        // przybliżenie: przełącznik domyślnie wyłączony; włączenie → bloki z kliknięć
        var zoomBox = (System.Windows.Controls.CheckBox)ed.FindName("ZoomBox");
        Check(zoomBox.IsChecked != true && ed.TestZoomBlocks.Count == 0, "przybliżenie domyślnie wyłączone");
        L($"     „Przybliżenie”: {RoutedClick(zoomBox)}");
        var blocks = ed.TestZoomBlocks;
        Check(zoomBox.IsChecked == true && blocks.Count == 1 && blocks[0].Focus.Count == 2, $"po włączeniu: {blocks.Count} blok z 2 kliknięć ({(blocks.Count > 0 ? $"{blocks[0].Start:0.00}–{blocks[0].End:0.00} s" : "-")})");
        var track = ed.TestZoomTrack;
        await Task.Delay(200);
        if (blocks.Count == 1)
        {
            var b0 = blocks[0];
            double s0 = b0.Start, e0 = b0.End, f0 = b0.Focus[0].T;
            track.TestDown((s0 + e0) / 2); track.TestMove((s0 + e0) / 2 + 0.5); track.TestUp();
            Check(Math.Abs(b0.Start - s0 - 0.5) < 0.05 && Math.Abs(b0.Focus[0].T - f0 - 0.5) < 0.05, $"przesunięcie bloku o 0,5 s (z punktami kliknięć): {b0.Start:0.00}–{b0.End:0.00}");
            track.TestDown(b0.End); track.TestMove(b0.End + 0.8); track.TestUp();
            Check(Math.Abs(b0.End - (e0 + 1.3)) < 0.06, $"wydłużenie końca: {b0.End:0.00} s");
            Check(track.Selected == b0 && ed.TestZoomLayer.Visibility == Visibility.Visible, "zaznaczony blok – na podglądzie ramka miejsca przybliżenia");
            // przeciągnięcie ramki przybliżenia na podglądzie
            var zl = ed.TestZoomLayer;
            ed.UpdateLayout();
            double fx = b0.Focus[0].X;
            var p0 = zl.VideoToLayer(new Point(b0.Focus[0].X, b0.Focus[0].Y));
            zl.TestDrag(p0, p0 + (zl.VideoToLayer(new Point(100, 0)) - zl.VideoToLayer(new Point(0, 0))));
            Check(Math.Abs(b0.Focus[0].X - fx - 100) < 1, $"ramka przybliżenia przesunięta o 100 px: x {fx:0} → {b0.Focus[0].X:0}");
            zl.TestDrag(zl.VideoToLayer(new Point(b0.Focus[0].X, b0.Focus[0].Y)), zl.VideoToLayer(new Point(b0.Focus[0].X - 100, b0.Focus[0].Y)));
            zl.StepLevel(0.5);
            Check(Math.Abs(b0.Level - 2.5) < 0.01, $"kółko myszy: siła {b0.Level:0.##}×");
            zl.StepLevel(-0.5);
            // Ctrl+Z cofa ostatnią zmianę przybliżenia
            ed.TestUndo();
            Check(Math.Abs(b0.Level - 2.5) < 0.01 || ed.TestZoomBlocks[0].Level == 2.5, "Ctrl+Z cofa zmianę przybliżenia");
            ed.TestZoomBlocks[0].Level = 2;
            // + dodaje blok w miejscu odtwarzania; Delete usuwa zaznaczony
            ed.TestSeek(0.0); // przed blokiem jest 1,35 s wolnego miejsca
            L($"     „+”: {RoutedClick((FrameworkElement)ed.FindName("ZoomAddButton"))}");
            Check(ed.TestZoomBlocks.Count == 2, $"„+” dodał drugi blok: {string.Join("; ", ed.TestZoomBlocks.Select(x => $"{x.Start:0.0}–{x.End:0.0}"))}");
            ed.TestDeleteZoom();
            Check(ed.TestZoomBlocks.Count == 1, "Delete usunął zaznaczony blok");
            // bloki nie nachodzą na siebie przy przeciąganiu
            track.TestSelectNone();
        }

        // podgląd kontra wynik: rozmycie (bez przybliżenia) i przybliżenie
        var outVideo = Path.Combine(dir, "edytor-wynik.mp4");
        var req = ed.TestRequest(outVideo);
        var res = await VideoConverter.ConvertAsync(req, NoProgress, CancellationToken.None);
        Check(File.Exists(res.Path), $"konwersja z edytora: {res.Summary}");
        var pr = ed.TestPlayerClientRect(); // obszar obrazu w oknie (piksele ekranu)
        L($"     podgląd w oknie: {pr}");
        foreach (var (t, what) in new[] { (1.1, "rozmycie, bez przybliżenia"), (2.4, "rozmycie w przybliżeniu") })
        {
            ed.TestSeek(t);
            await Task.Delay(900);
            ToBottom(h);
            L("     warstwa rozmycia: " + ed.TestBlurInfo());
            var shot = Path.Combine(dir, $"podglad-{t:0.0}.png".Replace(',', '.'));
            var cap = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-filter_complex",
                $"gfxcapture=hwnd={(ulong)h.ToInt64()}:capture_cursor=0:capture_border=0:max_framerate=30,hwdownload,format=bgra,crop={(int)pr.Width}:{(int)pr.Height}:{(int)pr.X}:{(int)pr.Y},scale=640:360:flags=area[v]",
                "-map", "[v]", "-frames:v", "1", shot });
            if (cap.ExitCode != 0 || !File.Exists(shot)) { Check(false, $"przechwycenie podglądu ({what}): {cap.StdErr.Trim()}"); continue; }
            var prev = await FrameRgbAsync(shot, 0, "scale=640:360:flags=area");
            await Ff190("-y", "-v", "error", "-i", shot, Path.Combine(dir, $"podglad-{(t < 2 ? "rozmycie" : "przyblizenie")}.png"));
            var outF = await FrameRgbAsync(res.Path, t, "scale=640:360:flags=area");
            var srcF = await FrameRgbAsync(copy, t, "scale=640:360:flags=area");
            if (t < 2)
            {
                // samo rozmyte miejsce (w podglądzie bez przybliżenia): bez krawędzi liter, jak w wyniku
                byte[] Cut(byte[] img) { var r = new byte[130 * 25 * 3]; for (int y = 0; y < 25; y++) Array.Copy(img, ((145 + y) * 640 + 95) * 3, r, y * 130 * 3, 130 * 3); return r; }
                var rp = Cut(prev); var ro = Cut(outF); var rs = Cut(srcF);
                double mp = rp.Average(x => (double)x), mo = ro.Average(x => (double)x);
                double off = 0; for (int i = 0; i < rp.Length; i++) off += Math.Abs(rp[i] - mp - (ro[i] - mo)); off /= rp.Length;
                L($"     rozmyte miejsce w podglądzie: szczegóły {Detail(rp, 130, 25):0.00} (wynik {Detail(ro, 130, 25):0.00}, źródło {Detail(rs, 130, 25):0.00}), różnica od wyniku {off:0.00}");
                Check(Detail(rp, 130, 25) < Detail(rs, 130, 25) / 5 && off < 9, "podgląd: rozmyte miejsce tak samo nieczytelne jak w wyniku (różnica na poziomie losowego szumu wyniku)");
            }
            // podgląd (MediaElement) ma trochę inną jasność niż FFmpeg – porównanie po wyrównaniu średniej i kontrastu
            Normalize(prev); Normalize(outF); Normalize(srcF);
            double dOut = MeanAbsDiff(prev, outF), dSrc = MeanAbsDiff(prev, srcF);
            // tylko rozmyte miejsce (w przybliżeniu – środek widoku)
            L($"     {what} ({t:0.0} s): podgląd–wynik {dOut:0.00}, podgląd–źródło {dSrc:0.00}");
            Check(dOut < 12 && (t < 2 || dOut < dSrc * 0.7), $"podgląd zgodny z wynikiem: {what}");
            await Ff190("-y", "-v", "error", "-ss", FFmpeg.Inv(t, "0.000"), "-i", res.Path, "-frames:v", "1", "-vf", "scale=640:360", Path.Combine(dir, $"wynik-{(t < 2 ? "rozmycie" : "przyblizenie")}.png"));
        }
        // zrzut całego okna edytora (do obejrzenia): zaznaczony blok przybliżenia, ramka miejsca na podglądzie
        if (ed.TestZoomBlocks.Count > 0)
        {
            ed.TestZoomTrack.TestDown((ed.TestZoomBlocks[0].Start + ed.TestZoomBlocks[0].End) / 2); ed.TestZoomTrack.TestUp();
            await Task.Delay(700); ToBottom(h);
            await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-filter_complex",
                $"gfxcapture=hwnd={(ulong)h.ToInt64()}:capture_cursor=0:capture_border=0:max_framerate=30,hwdownload,format=bgra[v]", "-map", "[v]", "-frames:v", "1", Path.Combine(dir, "edytor-190.png") });
            ed.TestZoomTrack.TestSelectNone();
        }
        // płynność podglądu w trakcie odtwarzania: transformacja co klatkę ekranu
        ed.TestSeek(1.0);
        int changes = 0; Matrix last = Matrix.Identity;
        EventHandler count = (_, _) => { var m = ed.TestZoomTransform.Value; if (m != last) { changes++; last = m; } };
        CompositionTarget.Rendering += count;
        ed.TestTogglePlay();
        await Task.Delay(1000);
        ed.TestTogglePlay();
        CompositionTarget.Rendering -= count;
        L($"     podgląd w trakcie odtwarzania: {changes} zmian przybliżenia w 1 s");
        Check(changes > 35, "podgląd przybliżenia odświeżany z każdą klatką ekranu (płynnie, nie co 40 ms)");

        typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed, true);
        ed.Close();
    }
}
#endif
