#if DEBUG
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// --test-przycinanie "folder" "plik.mp4" – przycinanie bez prawdziwej myszy: uchwyty i znacznik „przeciągane” tymi samymi
/// zdarzeniami co myszą, po puszczeniu i 0,5 s sprawdzamy podgląd (zrzut ekranu porównany z klatkami wzorcowymi),
/// pozycję i zakres; na końcu konwersja i długość pliku.
/// </summary>
public partial class App
{
    private bool RunTrimTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-przycinanie", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 2 < e.Args.Length) { _ = TestTrimAsync(e.Args[i + 1], e.Args[i + 2]); return true; }
        return false;
    }

    private async Task TestTrimAsync(string dir, string video)
    {
        var L = TestLog(dir, "test-przycinanie.txt");
        try
        {
            var session = TempFiles.NewSession();
            var copy = Path.Combine(session, "nagranie.mp4");
            File.Copy(video, copy, true);
            var ed = new EditorWindow(copy, session, _main!.Settings);
            ed.Show();
            ed.Activate();
            await Task.Delay(3000);

            System.Drawing.Bitmap Grab()
            {
                var r = ed.TestPlayerScreenRect();
                var bmp = new System.Drawing.Bitmap((int)r.Width, (int)r.Height);
                using var g = System.Drawing.Graphics.FromImage(bmp);
                g.CopyFromScreen((int)r.X, (int)r.Y, 0, 0, bmp.Size);
                return bmp;
            }
            static double Diff(System.Drawing.Bitmap a, System.Drawing.Bitmap b)
            {
                double sum = 0; int n = 0;
                for (int y = 0; y < Math.Min(a.Height, b.Height); y += 6)
                    for (int x = 0; x < Math.Min(a.Width, b.Width); x += 6)
                    {
                        var p = a.GetPixel(x, y); var q = b.GetPixel(x, y);
                        sum += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B); n++;
                    }
                return n == 0 ? 0 : sum / n;
            }
            // klatki wzorcowe: zwykłe przewinięcie i chwila na wyświetlenie
            async Task<System.Drawing.Bitmap> RefAt(double t) { ed.TestSeek(t); await Task.Delay(900); return Grab(); }
            double D = ed.TestDuration;
            L("stan odtwarzacza: " + ed.TestMediaState);
            ed.TestSeek(10); await Task.Delay(300);
            L("po TestSeek(10): " + ed.TestMediaState);
            var ref0 = await RefAt(0);
            var refEnd = await RefAt(18.1);
            var refStart = await RefAt(5.0);
            var refMid = await RefAt(12.0);
            L($"film {D:0.0} s; różnica wzorców 0 s ↔ 18,1 s = {Diff(ref0, refEnd):0} (musi być wyraźna)");
            string Which(System.Drawing.Bitmap b, params (string Name, System.Drawing.Bitmap Ref)[] refs) =>
                string.Join(", ", refs.Select(r => $"{r.Name}: {Diff(b, r.Ref):0}"));

            // 1) prawy uchwyt → 18,1 s, puszczenie, 0,5 s
            ed.TestDragTrimEnd(18.1);
            await Task.Delay(500);
            var a1 = Grab();
            L($"prawy uchwyt: koniec {ed.TestTrimEnd:0.00} s, znacznik {ed.TestPosition:0.00} s, podgląd {ed.TestPlayerPosition:0.00} s; obraz ~ {Which(a1, ("18,1 s", refEnd), ("0 s", ref0))}");
            await Task.Delay(700);
            var a1b = Grab();
            L($"  po 1,2 s: podgląd {ed.TestPlayerPosition:0.00} s; obraz ~ {Which(a1b, ("18,1 s", refEnd), ("0 s", ref0))}");

            // 2) lewy uchwyt → 5 s
            ed.TestDragTrimStart(5.0);
            await Task.Delay(500);
            var a2 = Grab();
            L($"lewy uchwyt: początek {ed.TestTrimStart:0.00} s, znacznik {ed.TestPosition:0.00} s, podgląd {ed.TestPlayerPosition:0.00} s; obraz ~ {Which(a2, ("5 s", refStart), ("0 s", ref0))}");

            // 3) znacznik → 12 s (wciśnięcie, ruch, puszczenie)
            ed.TestDragPlayhead(12.0);
            await Task.Delay(500);
            var a3 = Grab();
            L($"znacznik: {ed.TestPosition:0.00} s, podgląd {ed.TestPlayerPosition:0.00} s; obraz ~ {Which(a3, ("12 s", refMid), ("0 s", ref0))}");

            // 4) odtwarzanie od początku przycięcia do końca
            ed.TestSeek(17.5);
            ed.TestTogglePlay();
            await Task.Delay(1500);
            L($"odtwarzanie od 17,5 s: po 1,5 s gra {ed.TestPlaying}, pozycja {ed.TestPosition:0.00} s (koniec przycięcia 18,1 → wraca na początek 5,0)");
            if (ed.TestPlaying) ed.TestTogglePlay();

            // 5) konwersja z tym przycięciem – długość wyniku
            var outFile = Path.Combine(dir, "przyciete.mp4");
            var req = new ConvertRequest(copy, outFile, ed.TestTrimStart, ed.TestTrimEnd, TargetPlatform.NoLimit, VideoCodec.H264, true, "auto", 0, 1.0, null);
            var r = await Task.Run(() => VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(_ => { }), CancellationToken.None));
            double len = await FFmpeg.GetDurationAsync(r.Path);
            L($"konwersja: {len:0.00} s (oczekiwane {ed.TestTrimEnd - ed.TestTrimStart:0.00} s) → {(Math.Abs(len - (ed.TestTrimEnd - ed.TestTrimStart)) < 0.2 ? "OK" : "ŹLE")}");
            L($"wyciszenie po wszystkim: {ed.TestMuted}");
            ed.Hide();
        }
        catch (Exception ex) { L(ex.ToString()); }
        L("koniec testu");
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
