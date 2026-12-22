using System.Globalization;

namespace Nagrywarka;

/// <summary>
/// Animacja zamiast filmu (karta „GIF”): odtwarza się sama w Discordzie i Messengerze, bez klikania „play”.
///  - GIF: paleta liczona dla całego klipu (palettegen), zapisywane tylko zmienione piksele (stats_mode=diff,
///    diff_mode=rectangle), dopasowanie do limitu przez mniejszą szerokość / mniej klatek;
///    gdy plik jest niewiele za duży – gifsicle --lossy (najpierw delikatnie), o ile jest obok programu.
///  - WebP (animowany): mniejszy przy tej samej jakości; dopasowanie przez jakość, potem szerokość / klatki.
/// Długie klipy (np. 30 s poradnika) nie są blokowane – po prostu dostają mniejszą szerokość lub mniej klatek.
/// </summary>
public static class AnimationExporter
{
    public enum Format { Gif, WebP }

    /// <summary>Szerokości i FPS próbowane od najlepszej jakości. Tekst ma być czytelny, więc najpierw mniej klatek, potem szerokość.</summary>
    private static readonly int[] Widths = { 1280, 1080, 960, 800, 720, 640, 560, 480, 400, 320 };
    private static readonly int[] Fpses = { 15, 12, 10, 8 };
    private static readonly int[] LossyLevels = { 30, 80 };

    public static string? GifsiclePath
    {
        get
        {
            var p = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "gifsicle.exe");
            return File.Exists(p) ? p : null;
        }
    }

    /// <param name="maxBytes">Limit rozmiaru (null = bez limitu: pierwsza, najlepsza wersja).</param>
    public static async Task<ConvertResult> ExportAsync(ConvertRequest req, Format format, long? maxBytes, int srcWidth,
        IProgress<ConvertProgress> progress, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(req.Output)!;
        var work = Path.Combine(dir, format == Format.Gif ? "praca.gif" : "praca.webp");
        var palette = Path.Combine(dir, "paleta.png");
        double outSeconds = Math.Max(0.1, (req.TrimEnd - req.TrimStart) / req.Speed);
        int maxW = Math.Max(2, srcWidth);

        // kandydaci: (szerokość, fps) od najlepszego; szerokość nie większa niż źródło (po kadrze)
        var candidates = new List<(int W, int Fps)>();
        foreach (var w in Widths.Where(w => w < maxW).Prepend(Math.Min(maxW, Widths[0])).Distinct())
            foreach (var f in Fpses) candidates.Add((w & ~1, f));
        // kolejność: najpierw obniżamy FPS przy tej samej szerokości (tekst zostaje ostry), potem szerokość
        int quality = 80; // WebP

        string summaryExtra = "";
        long size = 0;
        int idx = 0, attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (w, fps) = candidates[idx];
            attempt++;
            progress.Report(new ConvertProgress($"[Próba {attempt}] {(format == Format.Gif ? "GIF" : "WebP")} {w} px, {fps} FPS" +
                (format == Format.WebP ? $", jakość {quality}" : ""), 0, true));
            if (format == Format.Gif) size = await EncodeGifAsync(req, w, fps, palette, work, outSeconds, attempt, progress, ct);
            else size = await EncodeWebpAsync(req, w, fps, quality, work, outSeconds, attempt, progress, ct);
            progress.Report(new ConvertProgress($"    Wynik: {Mb(size)} MB", null, true));
            summaryExtra = $"{w} px · {fps} FPS";
            if (maxBytes is not { } limit || size <= limit) break;

            // GIF tylko odrobinę za duży (do ~15%) → gifsicle --lossy, od najdelikatniejszego.
            // Zmierzone: na GIF-ie z paletą i zapisem tylko zmian zyskuje 5–8%, a przy dużych plikach trwa długo – więc tylko przy „prawie się mieści”.
            if (format == Format.Gif && size <= limit * 1.15 && GifsiclePath is { } gs)
            {
                bool fit = false;
                foreach (var lossy in LossyLevels)
                {
                    var lossyFile = Path.Combine(dir, "praca-lossy.gif");
                    var r = await FFmpeg.RunAsync(gs, new[] { "-O2", $"--lossy={lossy}", "-o", lossyFile, work }, ct);
                    if (r.ExitCode != 0 || !File.Exists(lossyFile)) { progress.Report(new ConvertProgress("    gifsicle nie zadziałał: " + r.StdErr.Trim(), null, true)); break; }
                    long ls = new FileInfo(lossyFile).Length;
                    progress.Report(new ConvertProgress($"    gifsicle --lossy={lossy}: {Mb(ls)} MB", null, true));
                    if (ls <= limit)
                    {
                        File.Delete(work);
                        File.Move(lossyFile, work);
                        size = ls;
                        summaryExtra += $" · lossy {lossy}";
                        fit = true;
                        break;
                    }
                }
                if (fit) break;
            }
            // WebP: najpierw jakość (do 50), potem mniejsza animacja
            if (format == Format.WebP && quality > 50 && size <= limit * 1.6) { quality -= 15; continue; }

            // przewidywanie: rozmiar ~ piksele × (fps^0,7) – przeskakujemy kandydatów, którzy na pewno się nie zmieszczą
            double cur = (double)w * w * Math.Pow(fps, 0.7);
            int next = idx + 1;
            while (next < candidates.Count)
            {
                var (nw, nf) = candidates[next];
                double pred = size * ((double)nw * nw * Math.Pow(nf, 0.7)) / cur;
                if (pred <= limit * 0.95) break;
                next++;
            }
            if (next >= candidates.Count)
            {
                if (idx == candidates.Count - 1)
                    throw new InvalidOperationException($"Animacja nie mieści się w {Mb(limit)} MB nawet w najmniejszej wersji ({Mb(size)} MB). Przytnij ją bardziej albo przyspiesz.");
                next = candidates.Count - 1;
            }
            idx = next;
        }

        if (File.Exists(req.Output)) File.Delete(req.Output);
        File.Move(work, req.Output);
        try { File.Delete(palette); } catch { }
        var bytes = new FileInfo(req.Output).Length;
        return new ConvertResult(req.Output, bytes, $"{Mb(bytes)} MB · {(format == Format.Gif ? "GIF" : "WebP")} · {summaryExtra}");
    }

    private static string Scale(int w) => $"scale='min({w},iw)':-2:flags=lanczos";

    private static async Task<long> EncodeGifAsync(ConvertRequest req, int w, int fps, string palette, string work, double total,
        int attempt, IProgress<ConvertProgress> progress, CancellationToken ct)
    {
        // 1) paleta dla całego klipu (kolory liczone z tego, co się zmienia – lepsze odcienie tekstu i kursora)
        var a1 = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1" };
        VideoConverter.AddInputAndGraph(a1, req, $"fps={fps},{Scale(w)},palettegen=max_colors=256:stats_mode=diff", false);
        a1.AddRange(new[] { "-frames:v", "1", "-update", "1", palette });
        var r1 = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, a1, ct, Progress(progress, total, 0, 40, attempt));
        if (r1.ExitCode != 0 || !File.Exists(palette)) throw new InvalidOperationException("Błąd tworzenia palety GIF.\n" + r1.StdErr.Trim());

        // 2) GIF: tylko zmienione prostokąty kolejnych klatek, delikatny wzór (bayer) zamiast szumu – czytelny tekst
        var a2 = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1" };
        // paleta jako drugie (albo ostatnie) wejście – AddInputAndGraph dodaje wejścia rysunków, więc paletę dokładamy na końcu
        var graphArgs = new List<string>();
        VideoConverter.AddInputAndGraph(graphArgs, req, $"fps={fps},{Scale(w)}", false);
        int overlayInputs = graphArgs.Count(x => x == "-i") - 1;
        int palIdx = overlayInputs + 1;
        // przerobienie „-vf łańcuch” / „-filter_complex … [vout]” na wersję z paletą
        int vfAt = graphArgs.IndexOf("-vf");
        if (vfAt >= 0)
        {
            var chain = graphArgs[vfAt + 1];
            graphArgs.RemoveRange(vfAt, 2);
            graphArgs.RemoveAll(x => x == "-map" || x == "0:v:0");
            graphArgs.AddRange(new[] { "-i", palette, "-filter_complex", $"[0:v]{chain}[x];[x][{palIdx}:v]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle[vout]", "-map", "[vout]" });
        }
        else
        {
            int fcAt = graphArgs.IndexOf("-filter_complex");
            var fc = graphArgs[fcAt + 1];
            fc = fc[..fc.LastIndexOf("[vout]", StringComparison.Ordinal)] + $"[x];[x][{palIdx}:v]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle[vout]";
            graphArgs[fcAt + 1] = fc;
            // paleta musi być wejściem przed -filter_complex
            graphArgs.InsertRange(fcAt, new[] { "-i", palette });
        }
        a2.AddRange(graphArgs);
        a2.AddRange(new[] { "-loop", "0", "-f", "gif", work });
        var r2 = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, a2, ct, Progress(progress, total, 40, 60, attempt));
        if (r2.ExitCode != 0 || !File.Exists(work)) throw new InvalidOperationException("Błąd tworzenia GIF.\n" + r2.StdErr.Trim());
        return new FileInfo(work).Length;
    }

    private static async Task<long> EncodeWebpAsync(ConvertRequest req, int w, int fps, int quality, string work, double total,
        int attempt, IProgress<ConvertProgress> progress, CancellationToken ct)
    {
        var a = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1" };
        VideoConverter.AddInputAndGraph(a, req, $"fps={fps},{Scale(w)}", false);
        a.AddRange(new[] { "-c:v", "libwebp_anim", "-quality", quality.ToString(), "-compression_level", "4", "-preset", "picture",
            "-loop", "0", "-an", "-f", "webp", work });
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, a, ct, Progress(progress, total, 0, 100, attempt));
        if (r.ExitCode != 0 || !File.Exists(work)) throw new InvalidOperationException("Błąd tworzenia WebP.\n" + r.StdErr.Trim());
        return new FileInfo(work).Length;
    }

    private static Action<string> Progress(IProgress<ConvertProgress> p, double total, double from, double span, int attempt) => line =>
    {
        if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us) && us > 0)
        {
            var pct = from + Math.Clamp(us / 1e6 / total, 0, 1) * span;
            p.Report(new ConvertProgress($"Próba {attempt}: animacja… {pct:0}%", pct));
        }
    };

    private static string Mb(long b) => (b / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture);
}
