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
        var parts = e.Args.Skip(i + 3).SelectMany(a => a.ToLowerInvariant().Split(',', ' ')).Where(a => a.Length > 0).ToHashSet();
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
            var ff = FFmpeg.FfmpegPath!;
            async Task Gen(string file, params string[] a)
            {
                var r = await FFmpeg.RunAsync(ff, new[] { "-y", "-hide_banner", "-loglevel", "error" }.Concat(a).Append(file));
                if (r.ExitCode != 0) throw new InvalidOperationException("generowanie próbki: " + r.StdErr);
            }
            static string Sha(string f) { using var st = File.OpenRead(f); return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(st))[..16]; }
            string Ok(bool b) => b ? "OK" : "ŹLE";

            if (All("plan"))
            {
                // szacunek w edytorze (PlanFor / PartsFor) kontra prawdziwy wynik konwersji – kilka długości i tryby podziału
                var dw = s.Window(TargetPlatform.Discord)!;
                foreach (var (sec, mode) in new[] { (30.0, VideoConverter.SplitMode.Auto), (150.0, VideoConverter.SplitMode.Auto), (150.0, VideoConverter.SplitMode.On),
                                                      (300.0, VideoConverter.SplitMode.Auto), (300.0, VideoConverter.SplitMode.Off) })
                {
                    var src = Path.Combine(dir, $"plan_{sec:0}.mp4");
                    if (!File.Exists(src)) await Gen(src, "-stream_loop", "20", "-i", video, "-t", FFmpeg.Inv(sec), "-c", "copy");
                    var si = await MediaInfo.ProbeAsync(src);
                    var outF = Path.Combine(TempFiles.NewSession(), "plan.mp4");
                    var req = new ConvertRequest(src, outF, 0, si.Duration, TargetPlatform.Discord, VideoCodec.H264, true, "auto", 0, 1.0, dw);
                    // 1.7.7: edytor bierze pod uwagę próbkę ruchu – szacunek i konwersja z tym samym współczynnikiem
                    var factor = await MotionSampler.FactorAsync(req, CancellationToken.None);
                    req = req with { ContentFactor = factor };
                    int nParts = VideoConverter.PartsFor(si.Width, si.Height, si.Duration, 1.0, "auto", 0, VideoCodec.H264, dw, si.HasAudio, mode, factor ?? 1);
                    var plan = VideoConverter.PlanFor(si.Width, si.Height, si.Duration / nParts, 1.0, "auto", 0, VideoCodec.H264, dw, si.HasAudio, factor ?? 1);
                    var res = await VideoConverter.ConvertSplitAsync(req, new Progress<ConvertProgress>(), CancellationToken.None, mode);
                    var hs = new List<string>();
                    bool match = res.Count == nParts;
                    foreach (var r in res)
                    {
                        var pr = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=height,avg_frame_rate", "-of", "csv=p=0", r.Path });
                        var parts2 = pr.StdOut.Trim().Split(',');
                        int h = int.Parse(parts2[0]);
                        var fr = parts2[1].Split('/'); double fpsOut = double.Parse(fr[0]) / double.Parse(fr[1]);
                        hs.Add($"{h}p@{fpsOut:0.#}, {r.Bytes / 1e6:0.0} MB");
                        match &= h == plan.Height && Math.Abs(fpsOut - plan.Fps) < 0.6 && r.Bytes <= dw.Safe;
                    }
                    L($"plan {sec:0} s, tryb {mode}: szacunek {nParts} × {plan.Height}p@{plan.Fps:0.#} | wynik {res.Count} × [{string.Join("; ", hs)}] → {Ok(match)}");
                }
            }

            if (All("catbox"))
            {
                // lokalny serwer udający catbox.moe – nic nie trafia do internetu
                int port = 18000 + Random.Shared.Next(1000);
                var listener = new System.Net.HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                listener.Start();
                Environment.SetEnvironmentVariable("NAGRYWARKA_CATBOX_URL", $"http://127.0.0.1:{port}/user/api.php");
                string mode = "ok"; string? lastBody = null; string? lastUa = null; long lastLen = 0;
                _ = Task.Run(async () =>
                {
                    while (listener.IsListening)
                    {
                        System.Net.HttpListenerContext ctx;
                        try { ctx = await listener.GetContextAsync(); } catch { break; }
                        lastUa = ctx.Request.UserAgent;
                        using var ms = new MemoryStream();
                        if (mode == "wolno") { var buf = new byte[65536]; int rd; while ((rd = await ctx.Request.InputStream.ReadAsync(buf)) > 0) { ms.Write(buf, 0, rd); await Task.Delay(20); } }
                        else await ctx.Request.InputStream.CopyToAsync(ms);
                        lastLen = ms.Length;
                        lastBody = System.Text.Encoding.Latin1.GetString(ms.ToArray(), 0, (int)Math.Min(ms.Length, 2000));
                        var (code, text) = mode switch { "blad" => (500, "Internal Server Error"), "smieci" => (200, "<html>błąd</html>"), _ => (200, "https://files.catbox.moe/abc123.mp4") };
                        ctx.Response.StatusCode = code;
                        var outB = System.Text.Encoding.UTF8.GetBytes(text);
                        await ctx.Response.OutputStream.WriteAsync(outB);
                        ctx.Response.Close();
                    }
                });
                var f = Path.Combine(dir, "Moje_prywatne_nagranie.mp4");
                File.Copy(video, f, true);
                var progressSeen = new List<double>();
                var link = await CatboxUploader.UploadAsync(f, new Progress<double>(v => progressSeen.Add(v)), CancellationToken.None);
                await Task.Delay(200);
                bool fieldOk = lastBody!.Contains("name=reqtype") && lastBody.Contains("fileupload") && lastBody.Contains("name=fileToUpload");
                bool nameHidden = !lastBody.Contains("Moje_prywatne") && System.Text.RegularExpressions.Regex.IsMatch(lastBody, "filename=\"?[0-9a-f]{10}\\.mp4");
                L($"catbox (lokalny serwer): link „{link}”, pola {Ok(fieldOk)}, nazwa pliku losowa {Ok(nameHidden)}, wysłano {lastLen / 1e6:0.00} MB (plik {new FileInfo(f).Length / 1e6:0.00}), User-Agent „{lastUa}”, postęp do {(progressSeen.Count > 0 ? progressSeen.Max() : 0):0}% {Ok(progressSeen.Count > 0)}");
                foreach (var m in new[] { "blad", "smieci" })
                {
                    mode = m;
                    try { await CatboxUploader.UploadAsync(f, null, CancellationToken.None); L($"catbox tryb {m}: brak błędu → ŹLE"); }
                    catch (Exception ex) { L($"catbox tryb {m}: komunikat „{ex.Message.Split('\n')[0]}” → OK"); }
                }
                mode = "wolno";
                using (var cts = new CancellationTokenSource(400))
                {
                    try { await CatboxUploader.UploadAsync(f, null, cts.Token); L("catbox anulowanie: nie przerwano → ŹLE"); }
                    catch (OperationCanceledException) { L("catbox anulowanie: przerwane → OK"); }
                    catch (Exception ex) { L($"catbox anulowanie: {ex.GetType().Name} {ex.Message.Split('\n')[0]}"); }
                }
                var big = Path.Combine(dir, "duzy.mp4");
                using (var fs = File.Create(big)) fs.SetLength(210L * 1024 * 1024);
                L($"catbox plik 210 MB: „{CatboxUploader.CheckFile(big)?.Split('\n')[0] ?? "przepuszczony"}” → {Ok(CatboxUploader.CheckFile(big) != null)}");
                File.Delete(big);
                var bigGif = Path.Combine(dir, "duzy.gif");
                using (var fs = File.Create(bigGif)) fs.SetLength(25L * 1024 * 1024);
                L($"catbox GIF 25 MB: „{CatboxUploader.CheckFile(bigGif) ?? "przepuszczony"}” → {Ok(CatboxUploader.CheckFile(bigGif) != null)}");
                File.Delete(bigGif);
                Environment.SetEnvironmentVariable("NAGRYWARKA_CATBOX_URL", "http://example.com/api.php");
                try { await CatboxUploader.UploadAsync(f, null, CancellationToken.None); L("catbox bez HTTPS: wysłano → ŹLE"); }
                catch (Exception ex) { L($"catbox bez HTTPS: „{ex.Message}” → OK"); }
                listener.Stop();
            }

            if (All("postep"))
            {
                // błąd z 1.7.0: każda linia postępu (GIF, WebP, film, części) przechodzi przez to samo co w edytorze
                var seen = new List<string>();
                int errors = 0;
                var check = new Progress<ConvertProgress>(p =>
                {
                    try { EditorWindow.ParseAttempt(p.Message); if (p.Message.StartsWith("[")) seen.Add(p.Message); }
                    catch (Exception ex) { errors++; L("   BŁĄD postępu: " + ex.Message + " ← " + p.Message); }
                });
                foreach (var msg in new[] { "[Próba 1] GIF 1280 px, 15 FPS", "[Próba 12/12] CQ/CRF: 20", "[Próba", "[Próba x]", "Część 2/9: [Próba 1/12]" })
                    L($"   ParseAttempt(„{msg}”) = {EditorWindow.ParseAttempt(msg)?.ToString() ?? "brak"}");
                var outDir = Path.Combine(dir, "gif-25s"); Directory.CreateDirectory(outDir);
                var outFile = Path.Combine(outDir, "gra.gif");
                var req = new ConvertRequest(video, outFile, 0, Math.Min(24.5, info.Duration), TargetPlatform.Gif, VideoCodec.AV1, false, "auto", 0, 1.0, null);
                var sw = Stopwatch.StartNew();
                var r = await AnimationExporter.ExportAsync(req, AnimationExporter.Format.Gif, s.AnimationLimitBytes, info.Width, check, CancellationToken.None);
                await Task.Delay(300); // Progress<T> dostarcza na wątku UI
                L($"GIF 24,5 s (jak u Marcina): {r.Summary} w {sw.Elapsed.TotalSeconds:0} s; ffprobe: {await Probe(r.Path)}; błędy postępu: {errors} → {Ok(errors == 0)}");
                foreach (var m in seen) L("   " + m);
            }

            if (All("ostatnie"))
            {
                // 7 wpisów → zostaje 5; sprzątanie plików tymczasowych ich nie rusza; odczyt „po restarcie” (od nowa z dysku)
                var made = new List<string>();
                for (int i = 0; i < 7; i++)
                {
                    var f = TempFiles.NewClipboardFile($"_test{i}");
                    File.WriteAllText(f, "x");
                    RecentFiles.Register(new[] { f }, $"test {i}");
                    made.Add(f);
                    await Task.Delay(1100); // różne czasy
                }
                TempFiles.Cleanup();
                var all = RecentFiles.All();
                bool five = all.Count(e => e.Name.Contains("_test")) == 5;
                bool newest = all.Take(5).All(e => e.Name.Contains("_test6") || e.Name.Contains("_test5") || e.Name.Contains("_test4") || e.Name.Contains("_test3") || e.Name.Contains("_test2"));
                bool oldGone = !File.Exists(made[0]) && !File.Exists(made[1]);
                L($"ostatnie: zostało {all.Count} (5 najnowszych: {Ok(five && newest)}), dwa najstarsze usunięte: {Ok(oldGone)}, folder {RecentFiles.Root}");
                foreach (var e in all.Where(e => e.Name.Contains("_test"))) try { Directory.Delete(e.Dir, true); } catch { }
            }

            if (All("plik"))
            {
                // pliki „z telefonu” i nietypowe: obrót, zmienny FPS, bez dźwięku, VP9 w WebM bez czasu w nagłówku, AVI/MPEG-4
                var src = Path.Combine(dir, "zrodla"); Directory.CreateDirectory(src);
                var rot = Path.Combine(src, "telefon_obrot90.mp4");
                await Gen(Path.Combine(src, "tmp_land.mp4"), "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30", "-f", "lavfi", "-i", "sine=f=500", "-t", "8", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
                await Gen(rot, "-display_rotation", "90", "-i", Path.Combine(src, "tmp_land.mp4"), "-c", "copy");
                var vfr = Path.Combine(src, "zmienny_fps.mp4");
                await Gen(vfr, "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=60", "-t", "8", "-vf", "setpts='PTS+0.02*sin(N)/TB'", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p");
                var noa = Path.Combine(src, "bez_dzwieku.mp4");
                await Gen(noa, "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30", "-t", "8", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an");
                var webm = Path.Combine(src, "przegladarka.webm");
                await Gen(webm, "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30", "-f", "lavfi", "-i", "sine=f=400", "-t", "8", "-c:v", "libvpx-vp9", "-deadline", "realtime", "-b:v", "1M", "-c:a", "libopus", "-shortest", "-f", "webm", "-live", "1");
                var avi = Path.Combine(src, "stary.avi");
                await Gen(avi, "-f", "lavfi", "-i", "testsrc2=s=640x480:r=25", "-t", "8", "-c:v", "mpeg4", "-q:v", "5");
                foreach (var f in new[] { rot, vfr, noa, webm, avi })
                {
                    var before = Sha(f); var mtime = File.GetLastWriteTimeUtc(f);
                    var i2 = await MediaInfo.ProbeAsync(f);
                    var sess = TempFiles.NewSession();
                    string prev = i2.NeedsPreviewProxy ? Path.GetFileName(await MediaInfo.MakePreviewAsync(f, i2, sess, null, CancellationToken.None)) : "nie trzeba";
                    var outFile = Path.Combine(sess, "wynik.mp4");
                    var req = new ConvertRequest(f, outFile, 1, i2.Duration - 1, TargetPlatform.Discord, VideoCodec.H264, true, "auto", 0, 1.0, s.Window(TargetPlatform.Discord));
                    var r = await VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(), CancellationToken.None);
                    var oi = await MediaInfo.ProbeAsync(r.Path);
                    TempFiles.Cleanup(); TempFiles.DeleteSession(sess);
                    bool intact = File.Exists(f) && Sha(f) == before && File.GetLastWriteTimeUtc(f) == mtime;
                    bool dimsOk = Math.Abs(oi.Width / (double)oi.Height - i2.Width / (double)i2.Height) < 0.02;
                    L($"plik {Path.GetFileName(f)}: {i2.Codec} {i2.Width}×{i2.Height} obrót {i2.Rotation}° VFR {i2.VariableFps} dźwięk {i2.HasAudio} czas {i2.Duration:0.00} s; podgląd: {prev}; " +
                      $"wynik {oi.Width}×{oi.Height} {oi.Duration:0.00} s (oczekiwane {i2.Duration - 2:0.00}) {Ok(Math.Abs(oi.Duration - (i2.Duration - 2)) < 0.15 && dimsOk)}; dźwięk {oi.HasAudio}; oryginał nietknięty {Ok(intact)}");
                }
            }

            if (All("kadr"))
            {
                // rysunek: czerwony prostokąt 200×200 w (1000,400) na obrazie 1920×1080; kadr (800,300) 800×600 → w wyniku w (200,100)
                var png = Path.Combine(dir, "rysunek.png");
                await Gen(png, "-f", "lavfi", "-i", "color=c=red:s=200x200,format=rgba", "-vf", "pad=1920:1080:1000:400:color=black@0", "-frames:v", "1");
                var outFile = Path.Combine(dir, "kadr.mp4");
                var req = new ConvertRequest(video, outFile, 0, 5, TargetPlatform.NoLimit, VideoCodec.H264, false, "30", 0, 1.0, null,
                    new[] { new OverlayImage(png, 0, 5) }, new CropRect(800, 300, 800, 600).Normalized(info.Width, info.Height));
                var r = await VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(), CancellationToken.None);
                var oi = await MediaInfo.ProbeAsync(r.Path);
                async Task<(int R, int G, int B)> Pixel(int x, int y)
                {
                    var raw = Path.Combine(dir, "px.raw");
                    await Gen(raw, "-ss", "2", "-i", r.Path, "-frames:v", "1", "-vf", $"format=rgb24,crop=2:2:{x}:{y}", "-f", "rawvideo", "-pix_fmt", "rgb24");
                    var b = File.ReadAllBytes(raw);
                    return (b[0], b[1], b[2]);
                }
                var inside = await Pixel(300, 200);   // środek rysunku po kadrze
                var outside = await Pixel(100, 500);  // poza rysunkiem
                bool red = inside.R > 180 && inside.G < 80 && inside.B < 80;
                bool notRed = !(outside.R > 180 && outside.G < 80);
                L($"kadr + rysunek: wynik {oi.Width}×{oi.Height} ({Ok(oi.Width == 800 && oi.Height == 600)}), piksel w miejscu rysunku {inside} → {Ok(red)}, obok {outside} → {Ok(notRed)}");
            }

            if (All("skala"))
            {
                // logika: 1440p, 60 s, Discord → ile wychodzi; potem prawdziwa konwersja trudnego 1080p (ruch) H.264 2 min
                var w = s.Window(TargetPlatform.Discord)!;
                foreach (var (codec, sec) in new[] { (VideoCodec.AV1, 60.0), (VideoCodec.H264, 60.0), (VideoCodec.H264, 110.0), (VideoCodec.AV1, 300.0) })
                {
                    double kbps = VideoConverter.EstimateVideoKbps(w, sec, true);
                    int h = VideoConverter.SmartHeight(2560, 1440, 1440, kbps, VideoConverter.AutoFps("auto", sec), codec);
                    L($"skala (logika): 2560×1440, {sec:0} s, {codec}, Discord → {kbps:0} kb/s → {h}p");
                }
                var hard = Path.Combine(dir, "ruch_110s.mp4");
                await Gen(hard, "-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=30", "-f", "lavfi", "-i", "sine=f=300", "-t", "110", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
                var outFile = Path.Combine(dir, "skala.mp4");
                var req = new ConvertRequest(hard, outFile, 0, 110, TargetPlatform.Discord, VideoCodec.H264, true, "auto", 0, 1.0, w);
                var r = await VideoConverter.ConvertAsync(req, log, CancellationToken.None);
                var oi = await MediaInfo.ProbeAsync(r.Path);
                L($"skala (konwersja): 1920×1080 110 s H.264 → {oi.Width}×{oi.Height}, {r.Bytes / 1e6:0.00} MB, {oi.Duration:0.0} s → mniejsza rozdzielczość {Ok(oi.Height < 1080)}, w limicie {Ok(r.Bytes <= w.Safe)}");
            }

            if (All("podzial"))
            {
                // logika
                var dw = s.Window(TargetPlatform.Discord)!;
                foreach (var sec in new[] { 60.0, 300.0, 600.0, 1200.0 })
                    L($"podział (logika): 1920×1080, {sec / 60:0} min, AV1, Discord → {VideoConverter.SuggestParts(1920, 1080, sec, 1.0, "auto", dw, true, VideoCodec.AV1)} części");
                // prawdziwy podział: 3 min, limit 4 MB, H.264
                var longF = Path.Combine(dir, "dlugi_3min.mp4");
                await Gen(longF, "-stream_loop", "5", "-i", video, "-t", "180", "-c", "copy");
                var lim = SizeWindow.FromLimit(4_000_000);
                var outDir = TempFiles.NewClipboardFile("_test_podzial");
                var req = new ConvertRequest(longF, outDir, 0, 180, TargetPlatform.Custom, VideoCodec.H264, true, "auto", 0, 1.0, lim);
                var res = await VideoConverter.ConvertSplitAsync(req, log, CancellationToken.None);
                double sum = 0; bool allIn = true;
                foreach (var p in res)
                {
                    var oi = await MediaInfo.ProbeAsync(p.Path);
                    sum += oi.Duration; allIn &= p.Bytes <= lim.Safe;
                    L($"   {Path.GetFileName(p.Path)}: {p.Bytes / 1e6:0.00} MB, {oi.Duration:0.0} s, {oi.Width}×{oi.Height}");
                }
                L($"podział (konwersja): {res.Count} części, razem {sum:0.0} s (180) {Ok(Math.Abs(sum - 180) < 1)}, każda w limicie 4 MB {Ok(allIn)}");
                // schowka nie ruszamy w teście (to schowek Marcina) – sprawdzamy tylko listę plików, która by do niego trafiła
                var data = new DataObject();
                var sc = new System.Collections.Specialized.StringCollection(); foreach (var p in res) sc.Add(p.Path);
                data.SetFileDropList(sc);
                L($"   do schowka trafiłoby {data.GetFileDropList().Count} plików {Ok(data.GetFileDropList().Count == res.Count)}");
                try { Directory.Delete(Path.GetDirectoryName(res[0].Path)!, true); } catch { }
            }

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
