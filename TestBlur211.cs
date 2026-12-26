#if DEBUG
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nagrywarka;

/// <summary>
/// --test-rozmycie211 "folder" – 2.1.1: zielone paski w rozmyciu (gblur w FFmpeg psuje płaszczyzny niższe niż 16 wierszy).
/// Sztuczny ciemny interfejs z tekstem; dla wielu rozmiarów / położeń / filmów: brak barw, których nie ma w źródle,
/// nic nie zmienione poza prostokątem, tekst pod prostokątem nieczytelny (także przy krawędziach); stare polecenie – paski widać.
/// </summary>
public partial class App
{
    private bool RunBlur211TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-rozmycie211", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Blur211TestAsync(e.Args[i + 1]);
        return true;
    }

    private static string BlurSource(string dir, int w, int h)
    {
        var png = Path.Combine(dir, $"ui_{w}x{h}.png");
        if (File.Exists(png)) return png;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2B, 0x2D, 0x31)), null, new Rect(0, 0, w, h));
            var tf = new Typeface("Segoe UI");
            var rnd = new Random(7);
            for (int y = 4; y < h - 10; y += 22)
                for (int x = 0; x < w; x += 260)
                {
                    var txt = new FormattedText($"Hasło {rnd.Next(100000, 999999)} tajny tekst", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 15,
                        rnd.Next(2) == 0 ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xDB, 0xDE, 0xE1)), 1);
                    dc.DrawText(txt, new Point(x + 3, y));
                }
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(png)) enc.Save(fs);
        return png;
    }

    private async Task Blur211TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-rozmycie211.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        try
        {
            var sizes = new[] { (2560, 1392), (1920, 1080), (640, 360), (1366, 768) };
            double maxCorr = 0;
            int cases = 0, green = 0, outside = 0, readable = 0, oldGreen = 0, oldCases = 0;
            foreach (var (vw, vh) in sizes)
            {
                var png = BlurSource(dir, vw, vh);
                // źródło: ten sam obraz w yuv420p (jak nagranie) – porównujemy z nim
                var src = Path.Combine(dir, $"ui_{vw}x{vh}.mkv");
                if (!File.Exists(src))
                    await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-loop", "1", "-framerate", "30", "-t", "0.2", "-i", png, "-c:v", "libx264", "-qp", "0", "-pix_fmt", "yuv420p", src });
                var orig = await RawRgb(src, "null", vw, vh);
                foreach (int h in new[] { 2, 4, 8, 12, 14, 16, 20, 26, 30, 32, 34, 40, 64 })
                    foreach (int w in new[] { 2, 10, 146, 600 })
                        foreach (var (px, py) in new[] { (40, 60), (0, 0), (vw - w, vh - h), (vw / 2 & ~1, 4) })
                        {
                            if (px < 0 || py < 0 || px + w > vw || py + h > vh) continue;
                            int blk = BlurSpec.BlockFor(w, h, vh);
                            var b = new BlurArea(px, py, w, h, blk, blk * 0.75, 0, 1);
                            foreach (bool old in new[] { false, true })
                            {
                                if (old && (w != 146 || px != 40)) continue; // stare polecenie – tylko kilka przypadków (dowód, że test widzi paski)
                                VideoConverter.TestOldGblur = old;
                                var graph = VideoConverter.BlurFragment(b, 0, "[0:v]", "", 12345) + "[bo0]null";
                                VideoConverter.TestOldGblur = false;
                                var o = await RawRgb(src, graph, vw, vh, complex: true);
                                var (g, outs, read) = Judge(orig, o, vw, vh, b);
                                if (old) { oldCases++; if (g > 0) oldGreen++; continue; }
                                cases++;
                                if (g > 0) { green++; if (green <= 5) L($"     zielone: {vw}x{vh} {w}×{h} w {px},{py}: {g} px"); }
                                if (outs > 0) { outside++; if (outside <= 5) L($"     zmiana poza prostokątem: {vw}x{vh} {w}×{h} w {px},{py}: {outs} px"); }
                                if (read > 0.5) { readable++; if (readable <= 5) L($"     tekst czytelny? {vw}x{vh} {w}×{h} w {px},{py}: zgodność z tekstem {read:0.00}"); }
                                maxCorr = Math.Max(maxCorr, read);
                            }
                        }
            }
            Check(oldGreen > 0, $"stare polecenie (2.1.0 i wcześniej): zielone paski w {oldGreen}/{oldCases} niskich przypadków – test je wykrywa");
            Check(green == 0, $"2.1.1: brak barw spoza źródła w {cases} przypadkach (4 rozmiary filmu, wysokości 2–64 px, szerokości 2–600, krawędzie)");
            Check(outside == 0, $"nic nie zmienione poza prostokątem ({cases - outside}/{cases})");
            Check(readable == 0, $"tekst pod prostokątem nieczytelny, także przy krawędziach ({cases - readable}/{cases}; największa zgodność z tekstem {maxCorr:0.00}, czytelny tekst ≈ 1)");
            // wysokie prostokąty: dokładnie to samo polecenie co w 2.1.0
            Check(VideoConverter.GblurSafe(300, 32, 15) == "gblur=sigma=15" && VideoConverter.GblurSafe(300, 400, 22.5) == "gblur=sigma=22.5", "prostokąty od 32 px – polecenie bez zmian");

            // prawdziwa konwersja: niski prostokąt + przycięcie, przyspieszenie, wycięcie (cała droga programu)
            var src2 = Path.Combine(dir, "ui_2560x1392_3s.mkv");
            await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-loop", "1", "-framerate", "30", "-t", "3", "-i", BlurSource(dir, 2560, 1392), "-c:v", "libx264", "-qp", "0", "-pix_fmt", "yuv420p", src2 });
            var blurs = new[] { new BlurArea(48, 96, 146, 26, 26, 19.5, 0, 3), new BlurArea(700, 300, 400, 12, 12, 9, 0, 3) };
            foreach (var (name, speed, cuts) in new[] { ("zwykla", 1.0, (IReadOnlyList<TimeRange>?)null), ("przyspieszona-wyciecie", 1.5, new[] { new TimeRange(1, 1.5) }) })
            {
                var outp = Path.Combine(dir, $"konwersja-{name}.mp4");
                var req = new ConvertRequest(src2, outp, 0, 3, TargetPlatform.NoLimit, VideoCodec.H264, false, "30", 0, speed, null, null, null, null, null, blurs, null, cuts);
                var res = await VideoConverter.ConvertAsync(req, CutNoProgress, CancellationToken.None);
                var fr = await RawRgb(res.Path, "null", 2560, 1392, seek: 0.5);
                int g = 0;
                for (int i = 0; i < fr.Length; i += 3) if (fr[i + 1] > fr[i] + 40 && fr[i + 1] > fr[i + 2] + 40) g++;
                Check(g == 0, $"konwersja ({name}): brak zielonych pikseli w całej klatce ({g})");
            }
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            VideoConverter.TestOldGblur = false;
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }

    private static async Task<byte[]> RawRgb(string src, string graph, int w, int h, bool complex = false, double seek = 0)
    {
        var raw = Path.GetTempFileName();
        try
        {
            var a = new List<string> { "-y", "-v", "error" };
            if (seek > 0) a.AddRange(new[] { "-ss", FFmpeg.Inv(seek, "0.000") });
            a.AddRange(new[] { "-i", src });
            if (complex) a.AddRange(new[] { "-filter_complex", graph + "[v]", "-map", "[v]" });
            else a.AddRange(new[] { "-vf", graph });
            a.AddRange(new[] { "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", raw });
            var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, a);
            var b = File.ReadAllBytes(raw);
            if (b.Length != w * h * 3) throw new InvalidOperationException($"klatka {b.Length} B zamiast {w * h * 3}: {r.StdErr}");
            return b;
        }
        finally { File.Delete(raw); }
    }

    /// <summary>(zielone piksele w całej klatce, zmienione piksele poza prostokątem ±2 px, zgodność obrazu w prostokącie z tekstem źródła)</summary>
    private static (int Green, int Outside, double Sharpness) Judge(byte[] src, byte[] o, int w, int h, BlurArea b)
    {
        int green = 0, outside = 0;
        var ps = new List<double>(); var po = new List<double>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 3;
                bool inside = x >= b.X && x < b.X + b.W && y >= b.Y && y < b.Y + b.H;
                // źródło jest szare (ciemne tło, biały / jasnoszary tekst) – zielony odcień = zepsute piksele
                if (o[i + 1] > o[i] + 30 && o[i + 1] > o[i + 2] + 30) green++;
                bool near = x >= b.X - 2 && x < b.X + b.W + 2 && y >= b.Y - 2 && y < b.Y + b.H + 2;
                if (!near && (Math.Abs(o[i] - src[i]) > 3 || Math.Abs(o[i + 1] - src[i + 1]) > 3 || Math.Abs(o[i + 2] - src[i + 2]) > 3)) outside++;
                if (inside) { ps.Add(src[i] + src[i + 1] + src[i + 2]); po.Add(o[i] + o[i + 1] + o[i + 2]); }
            }
        // czytelność: zgodność kształtu (korelacja jasności piksel po pikselu) obrazu w prostokącie z tekstem źródła
        double ms = ps.Average(), mo = po.Average(), sso = 0, sss = 0, soo = 0;
        for (int k = 0; k < ps.Count; k++) { double a = ps[k] - ms, c = po[k] - mo; sso += a * c; sss += a * a; soo += c * c; }
        double corr = sss < 1e-6 || soo < 1e-6 ? 0 : sso / Math.Sqrt(sss * soo);
        return (green, outside, corr);
    }
}
#endif
