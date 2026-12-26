#if DEBUG
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nagrywarka;

/// <summary>
/// --test-krawedzie212 "folder" – 2.1.2: czy rozmycie zakrywa tekst aż do krawędzi (podgląd w edytorze i plik po konwersji).
/// Tekst w liniach co 22 px przez cały obraz, więc linie przecinają brzegi prostokątów. Czytelność mierzona w paskach
/// 4 / 8 / 16 / 32 px wzdłuż każdego boku i w rogach (zgodność jasności z ostrym tekstem źródła; ostry tekst ≈ 1).
/// </summary>
public partial class App
{
    private bool RunEdge212TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-krawedzie212", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Edge212TestAsync(e.Args[i + 1]);
        return true;
    }

    private const int EdgeW = 1280, EdgeH = 720;
    private const double EdgeLimit = 0.5;

    private async Task Edge212TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-krawedzie212.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        Window? host = null;
        try
        {
            var png = BlurSource(dir, EdgeW, EdgeH);
            var srcPx = ReadBgr(new BitmapImage(new Uri(png)));
            var mkv = Path.Combine(dir, "ui.mkv");
            if (!File.Exists(mkv))
                await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-loop", "1", "-framerate", "30", "-t", "0.2", "-i", png, "-c:v", "libx264", "-qp", "0", "-pix_fmt", "yuv444p", mkv });

            // podgląd: obraz + warstwa rozmycia, jak w edytorze (okno poza ekranem, bez fokusu)
            var img = new Image { Source = new BitmapImage(new Uri(png)), Stretch = Stretch.Fill, Width = EdgeW, Height = EdgeH };
            var layer = new BlurLayer { Width = EdgeW, Height = EdgeH, VideoSize = new Size(EdgeW, EdgeH), Source = img };
            var grid = new Grid { Width = EdgeW, Height = EdgeH, Background = Brushes.Black };
            grid.Children.Add(img); grid.Children.Add(layer);
            host = new Window { Content = grid, SizeToContent = SizeToContent.WidthAndHeight, WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
                Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };
            host.Show();
            await Task.Delay(300);

            var rects = new (string Name, Int32Rect R)[]
            {
                ("środek 740×600", new Int32Rect(270, 54, 740, 600)),
                ("cała wysokość (jak u Marcina) 740×720", new Int32Rect(270, 0, 740, 720)),
                ("lewy górny róg 300×100", new Int32Rect(0, 0, 300, 100)),
                ("prawy dolny róg 300×100", new Int32Rect(EdgeW - 300, EdgeH - 100, 300, 100)),
                ("cały obraz", new Int32Rect(0, 0, EdgeW, EdgeH)),
                ("linijka 146×26", new Int32Rect(48, 96, 146, 26)),
                ("przy górze 600×40", new Int32Rect(200, 0, 600, 40)),
            };
            double worstPrev = 0, worstFile = 0;
            // odniesienie poza prostokątem: ten sam film tylko w yuv420p (overlay i tak zamienia klatkę na 4:2:0, jak cała konwersja)
            var refPx = await RawBgr(mkv, "[0:v]format=yuv420p,format=bgr24");
            int idx = 0;
            foreach (var (name, r) in rects)
            {
                var ann = new Annotation { Kind = AnnotationKind.Blur, P1 = new Point(r.X, r.Y), P2 = new Point(r.X + r.Width, r.Y + r.Height), Start = 0, End = 10 };
                var spec = BlurSpec.For(ann, new Size(EdgeW, EdgeH));
                var R = new Int32Rect(spec.X, spec.Y, spec.W, spec.H);
                layer.Items = new List<Annotation> { ann };
                layer.Refresh();
                grid.UpdateLayout();
                await Task.Delay(100);
                var rtb = new RenderTargetBitmap(EdgeW, EdgeH, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(grid);
                var prev = ReadBgr(rtb);
                SaveCrop(rtb, R, Path.Combine(dir, $"podglad-{idx}.png"));
                var area = BlurArea.From(ann, new Size(EdgeW, EdgeH));
                var graph = VideoConverter.BlurFragment(area, 0, "[0:v]", "", 4242) + "[bo0]format=bgr24";
                var file = await RawBgr(mkv, graph);
                SaveCrop(BitmapSource.Create(EdgeW, EdgeH, 96, 96, PixelFormats.Bgr24, null, file, EdgeW * 3), R, Path.Combine(dir, $"plik-{idx}.png"));
                idx++;

                var (pw, pwhere) = Worst(srcPx, prev, R);
                var (fw, fwhere) = Worst(srcPx, file, R);
                worstPrev = Math.Max(worstPrev, pw); worstFile = Math.Max(worstFile, fw);
                Check(pw < EdgeLimit, $"podgląd, {name}: najczytelniejszy pasek {pwhere} – zgodność z tekstem {pw:0.00}");
                Check(fw < EdgeLimit, $"plik, {name}: najczytelniejszy pasek {fwhere} – zgodność z tekstem {fw:0.00}");
                // podgląd ≈ plik (bez szumu pliku: średnia różnica jasności w prostokącie)
                double diff = 0; int n = 0;
                for (int y = R.Y; y < R.Y + R.Height; y++)
                    for (int x = R.X; x < R.X + R.Width; x++)
                    {
                        int i = (y * EdgeW + x) * 3;
                        diff += Math.Abs(prev[i] + prev[i + 1] + prev[i + 2] - file[i] - file[i + 1] - file[i + 2]) / 3.0; n++;
                    }
                Check(diff / n < 12, $"podgląd ≈ plik, {name}: średnia różnica jasności {diff / n:0.0} (z 255)");
                // nic poza prostokątem w pliku
                int outside = 0;
                for (int y = 0; y < EdgeH; y++)
                    for (int x = 0; x < EdgeW; x++)
                    {
                        if (x >= R.X - 1 && x < R.X + R.Width + 1 && y >= R.Y - 1 && y < R.Y + R.Height + 1) continue;
                        int i = (y * EdgeW + x) * 3;
                        if (Math.Abs(file[i] - refPx[i]) > 3 || Math.Abs(file[i + 1] - refPx[i + 1]) > 3 || Math.Abs(file[i + 2] - refPx[i + 2]) > 3) outside++;
                    }
                Check(outside == 0, $"plik, {name}: nic nie zmienione poza prostokątem ({outside})");
            }
            L($"     najgorzej: podgląd {worstPrev:0.00}, plik {worstFile:0.00} (granica {EdgeLimit})");
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            host?.Close();
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }

    /// <summary>Najczytelniejszy pasek przy brzegach (4/8/16/32 px, każdy bok i róg), tylko tam, gdzie w źródle jest tekst.</summary>
    private static (double Corr, string Where) Worst(byte[] src, byte[] o, Int32Rect r)
    {
        double worst = 0; string where = "-";
        foreach (int d in new[] { 4, 8, 16, 32 })
        {
            int dx = Math.Min(d, r.Width), dy = Math.Min(d, r.Height);
            var strips = new (string, Int32Rect)[]
            {
                ($"góra {d} px", new Int32Rect(r.X, r.Y, r.Width, dy)),
                ($"dół {d} px", new Int32Rect(r.X, r.Y + r.Height - dy, r.Width, dy)),
                ($"lewo {d} px", new Int32Rect(r.X, r.Y, dx, r.Height)),
                ($"prawo {d} px", new Int32Rect(r.X + r.Width - dx, r.Y, dx, r.Height)),
                ($"róg lewy górny {d}", new Int32Rect(r.X, r.Y, Math.Min(d * 4, r.Width), dy)),
                ($"róg prawy dolny {d}", new Int32Rect(r.X + r.Width - Math.Min(d * 4, r.Width), r.Y + r.Height - dy, Math.Min(d * 4, r.Width), dy)),
            };
            foreach (var (n, s) in strips)
            {
                double c = Corr(src, o, s);
                if (c > worst) { worst = c; where = n; }
            }
        }
        return (worst, where);
    }

    private static double Corr(byte[] a, byte[] b, Int32Rect s)
    {
        var pa = new List<double>(); var pb = new List<double>();
        for (int y = s.Y; y < s.Y + s.Height; y++)
            for (int x = s.X; x < s.X + s.Width; x++)
            {
                int i = (y * EdgeW + x) * 3;
                pa.Add(a[i] + a[i + 1] + a[i + 2]); pb.Add(b[i] + b[i + 1] + b[i + 2]);
            }
        double ma = pa.Average(), mb = pb.Average(), sab = 0, saa = 0, sbb = 0;
        for (int k = 0; k < pa.Count; k++) { double x = pa[k] - ma, y = pb[k] - mb; sab += x * y; saa += x * x; sbb += y * y; }
        if (saa / pa.Count < 100) return 0; // brak tekstu w tym pasku źródła
        return sbb < 1e-6 ? 0 : sab / Math.Sqrt(saa * sbb);
    }

    private static byte[] ReadBgr(BitmapSource bmp)
    {
        var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgr24, null, 0);
        var px = new byte[EdgeW * EdgeH * 3];
        conv.CopyPixels(px, EdgeW * 3, 0);
        return px;
    }

    private static void SaveCrop(BitmapSource bmp, Int32Rect r, string path)
    {
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(new CroppedBitmap(bmp, r)));
        using var fs = File.Create(path); enc.Save(fs);
    }

    private static async Task<byte[]> RawBgr(string src, string graph)
    {
        var raw = Path.GetTempFileName();
        try
        {
            var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-i", src, "-filter_complex", graph + "[v]", "-map", "[v]", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "bgr24", raw });
            var b = File.ReadAllBytes(raw);
            if (b.Length != EdgeW * EdgeH * 3) throw new InvalidOperationException("klatka: " + r.StdErr);
            return b;
        }
        finally { File.Delete(raw); }
    }
}
#endif
