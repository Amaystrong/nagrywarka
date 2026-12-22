#if DEBUG
using System.Globalization;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// --test-dzwiek "folder" [dryf] – osobne ścieżki dźwięku (1.8.0) na sztucznych sygnałach, bez mikrofonu i bez dźwięku komputera:
/// „system” = ton 440 Hz, „mic” = ton 1000 Hz. Sprawdza: skład nagrania (mix + osobne ścieżki z tytułami), konwersję
/// z suwakami w domyślnym położeniu (ta sama ścieżka co 1.7.6), wyciszenie każdej ze ścieżek, 200 % bez przesterowania,
/// przyspieszenie i rysunki. „dryf”: 30 min z tyknięciami co minutę – czy po złożeniu i konwersji tyknięcia są na miejscu.
/// </summary>
public partial class App
{
    private bool RunAudioTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-dzwiek", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        if (e.Args.Skip(i + 2).Any(a => a == "laczony")) _ = JointTestAsync(e.Args[i + 1], e.Args[i + 3]);
        else if (e.Args.Skip(i + 2).Any(a => a == "aplikacja")) _ = AppAudioTestAsync(e.Args[i + 1]);
        else if (e.Args.Skip(i + 2).FirstOrDefault(a => a.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) is { } speech) _ = DenoiseTestAsync(e.Args[i + 1], speech);
        else _ = AudioTestAsync(e.Args[i + 1], e.Args.Skip(i + 2).Any(a => a == "dryf"));
        return true;
    }

    private static async Task<string> Ff(params string[] args)
    {
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args);
        if (r.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", args) + "\n" + r.StdErr);
        return r.StdErr;
    }

    /// <summary>Głośność (dB) tonu o danej częstotliwości w ścieżce a:0 pliku – wąski filtr pasmowy + volumedetect.</summary>
    private static async Task<double> ToneDb(string file, int hz, double start = 0, double len = 0)
    {
        var a = new List<string> { "-hide_banner", "-nostats" };
        if (start > 0) a.AddRange(new[] { "-ss", FFmpeg.Inv(start) });
        if (len > 0) a.AddRange(new[] { "-t", FFmpeg.Inv(len) });
        a.AddRange(new[] { "-i", file, "-map", "0:a:0", "-af", $"bandpass=f={hz}:width_type=q:w=8,bandpass=f={hz}:width_type=q:w=8,volumedetect", "-f", "null", "-" });
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, a);
        var line = r.StdErr.Split('\n').FirstOrDefault(l => l.Contains("mean_volume:"));
        return line == null ? double.NaN : double.Parse(line[(line.IndexOf(':') + 1)..].Replace("dB", "").Trim(), CultureInfo.InvariantCulture);
    }

    private static async Task<double> PeakDb(string file)
    {
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-hide_banner", "-nostats", "-i", file, "-map", "0:a:0", "-af", "volumedetect", "-f", "null", "-" });
        var line = r.StdErr.Split('\n').FirstOrDefault(l => l.Contains("max_volume:"));
        return line == null ? double.NaN : double.Parse(line[(line.IndexOf(':') + 1)..].Replace("dB", "").Trim(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Dźwięk z jednej aplikacji bez słuchania czegokolwiek: drzewo procesów (cmd → cmd), ciągłość zapisu, gdy aplikacji nie ma
    /// (sama cisza wg zegara), podłączenie do procesu testowego, który nic nie gra (łapie tylko ten proces), jego zamknięcie
    /// i ponowne uruchomienie w trakcie. Nie dotyka mikrofonu ani dźwięku innych aplikacji.
    /// </summary>
    private async Task AppAudioTestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-aplikacja.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        var started = new List<System.Diagnostics.Process>();
        System.Diagnostics.Process Spawn()
        {
            // drzewo: cmd (zewnętrzny) → cmd (wewnętrzny) → ping (czeka ~60 s)
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c cmd.exe /c ping -n 60 127.0.0.1 >nul")
            { CreateNoWindow = true, UseShellExecute = false })!;
            started.Add(p);
            return p;
        }
        try
        {
            Check(ProcessLoopbackCapture.Supported, $"Windows {Environment.OSVersion.Version} obsługuje dźwięk aplikacji");
            var outer = Spawn();
            await Task.Delay(800);
            var root = AppAudio.FindRootProcess("cmd");
            Check(root != null, $"drzewo procesów: najstarszy cmd = {root}");
            var pingRoot = AppAudio.FindRootProcess("PING");
            Check(pingRoot != null, $"proces potomny (ping) znaleziony: {pingRoot}");
            Check(AppAudio.FindRootProcess("nie-ma-takiego-programu") == null, "nieistniejący program → brak");
            int playing = AppAudio.Playing().Count; // tylko liczba – bez nazw cudzych aplikacji w logu
            L($"     aplikacje grające teraz: {playing} (lista działa)");

            async Task<double> Record(string app, int ms, Func<Task>? during = null)
            {
                var wav = Path.Combine(dir, $"{app}-{ms}.wav");
                var rec = AudioRecorder.SystemAudioFor(wav, app, m => L("     status: " + m));
                rec.Start();
                if (during != null) await during(); else await Task.Delay(ms);
                await rec.StopAsync();
                rec.Dispose();
                return rec.DurationSeconds();
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double d1 = await Record("nie-ma-takiego-programu", 5000);
            Check(Math.Abs(d1 - sw.Elapsed.TotalSeconds) < 0.25 && d1 > 4.7, $"aplikacja nie działa: {d1:0.00} s ciszy przy {sw.Elapsed.TotalSeconds:0.00} s zegara");
            sw.Restart();
            double d2 = await Record("PING", 4000);
            Check(Math.Abs(d2 - sw.Elapsed.TotalSeconds) < 0.25 && d2 > 3.7, $"proces bez dźwięku (ping): {d2:0.00} s przy {sw.Elapsed.TotalSeconds:0.00} s");
            // zamknięcie i ponowne uruchomienie w trakcie
            sw.Restart();
            double d3 = await Record("PING", 0, async () =>
            {
                await Task.Delay(2000);
                foreach (var p in started) { try { p.Kill(true); } catch { } }
                await Task.Delay(2500);
                Spawn();
                await Task.Delay(3000);
            });
            Check(Math.Abs(d3 - sw.Elapsed.TotalSeconds) < 0.3, $"zamknięcie i ponowne uruchomienie w trakcie: {d3:0.00} s przy {sw.Elapsed.TotalSeconds:0.00} s");
            var log = File.ReadAllText(Path.Combine(dir, "test-aplikacja.txt"));
            Check(log.Contains("zamknięty") && log.Split("nagrywam (proces").Length >= 3, "status: zamknięty → ponownie podłączony");

            // okno główne poza ekranem: wybór źródła pod „Dźwięk z komputera” (powtórka wyłączona, żeby nic nie nagrywała)
            var main = _main!;
            var ms = (AppSettings)typeof(MainWindow).GetField("_settings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(main)!;
            ms.ReplayEnabled = false; ms.RecordSystemAudio = true; ms.SystemAudioApp = "";
            main.ShowActivated = false; main.WindowStartupLocation = WindowStartupLocation.Manual; main.Left = -30000; main.Top = -30000;
            main.Show();
            await Task.Delay(1500);
            var box = (System.Windows.Controls.ComboBox)main.FindName("AudioSourceBox");
            var panel = (FrameworkElement)main.FindName("AudioSourcePanel");
            var sysBox = (FrameworkElement)main.FindName("SystemAudioBox");
            Check(panel.Visibility == Visibility.Visible && box.Items.Count >= 1 && ((System.Windows.Controls.ComboBoxItem)box.Items[0]).Tag as string == "", "„Skąd”: widoczne, pierwsza pozycja „Cały komputer”");
            L($"     klik „Dźwięk z komputera”: {RoutedClick(sysBox)}");
            Check(panel.Visibility == Visibility.Collapsed && !ms.RecordSystemAudio, "wyłączony dźwięk komputera → wybór źródła ukryty");
            RoutedClick(sysBox);
            Check(panel.Visibility == Visibility.Visible && ms.RecordSystemAudio, "włączony ponownie → wybór źródła widoczny");
            ms.SystemAudioApp = "PING";
            typeof(MainWindow).GetMethod("FillAudioSources", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(main, new object[] { false });
            Check(box.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: "PING" }, "zapamiętana aplikacja, która teraz nie gra – na liście i wybrana");
            box.SelectedIndex = 0;
            Check(ms.SystemAudioApp == "", "wybór „Cały komputer” → ustawienie puste");
        }
        catch (Exception ex) { bad++; L("BŁĄD wyjątek: " + ex); }
        foreach (var p in started) { try { p.Kill(true); } catch { } }
        L($"koniec: {ok} OK, {bad} błędów");
        _tray?.Dispose();
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    /// <summary>
    /// Odszumianie na sztucznej próbce: mowa z syntezatora Windows (nie nagranie użytkownika) + szum wentylatora (szum różowy
    /// i brązowy) + buczenie 50 Hz. Mierzy: o ile spadł sam szum (plik z samym szumem), czy mowa nie straciła głośności,
    /// zostawia pliki „przed/po” do odsłuchu. Każda dostępna metoda (bez pobierania: tylko podstawowa FFmpeg).
    /// </summary>
    private async Task DenoiseTestAsync(string dir, string speech)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-odszumianie.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        try
        {
            double len = await FFmpeg.GetDurationAsync(speech) + 1;
            var noise = Path.Combine(dir, "szum.wav");
            await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"anoisesrc=c=pink:a=0.03:d={FFmpeg.Inv(len)}:r=48000",
                "-f", "lavfi", "-i", $"anoisesrc=c=brown:a=0.05:d={FFmpeg.Inv(len)}:r=48000", "-f", "lavfi", "-i", $"sine=f=50:sample_rate=48000:d={FFmpeg.Inv(len)}",
                "-f", "lavfi", "-i", $"anoisesrc=c=white:a=0.08:d={FFmpeg.Inv(len)}:r=48000",
                // [3] klawiatura: krótkie trzaski 12 ms co ~0,23 s
                "-filter_complex", "[2:a]volume=0.15[h];[3:a]volume='if(lt(mod(t,0.23),0.012),1,0)':eval=frame[k];[0:a][1:a][h][k]amix=inputs=4:normalize=0", "-ac", "1", noise);
            var clean = Path.Combine(dir, "mowa.wav");
            await Ff("-y", "-hide_banner", "-loglevel", "error", "-i", speech, "-af", $"aresample=48000,apad=whole_dur={FFmpeg.Inv(len)}", "-ac", "1", clean);
            var noisy = Path.Combine(dir, "PRZED_mowa_z_szumem.wav");
            await Ff("-y", "-hide_banner", "-loglevel", "error", "-i", clean, "-i", noise, "-filter_complex", "amix=inputs=2:normalize=0:duration=first", "-ac", "1", noisy);
            // „nagranie” jak z Nagrywarki: mix + system (cisza) + mic
            async Task<string> Rec(string mic, string name)
            {
                var v = Path.Combine(dir, "obraz.mp4");
                if (!File.Exists(v)) await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"color=c=gray:s=640x360:r=30:d={FFmpeg.Inv(len)}", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", v);
                var silent = Path.Combine(dir, "cisza.wav");
                if (!File.Exists(silent)) await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"anullsrc=r=48000:cl=stereo", "-t", FFmpeg.Inv(len), silent);
                var sess = Path.Combine(dir, name); Directory.CreateDirectory(sess);
                var rec = Path.Combine(sess, "nagranie.mp4");
                var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", v, "-i", silent, "-i", mic, "-map", "0:v:0" };
                AudioTracks.AddMux(args, new List<(int, string)> { (1, AudioTracks.System), (2, AudioTracks.Mic) });
                args.AddRange(new[] { "-c:v", "copy", "-shortest", rec });
                await Ff(args.ToArray());
                return rec;
            }
            async Task<double> Mean(string f)
            {
                var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-hide_banner", "-nostats", "-i", f, "-af", "volumedetect", "-f", "null", "-" });
                var line = r.StdErr.Split('\n').First(l => l.Contains("mean_volume:"));
                return double.Parse(line[(line.IndexOf(':') + 1)..].Replace("dB", "").Trim(), CultureInfo.InvariantCulture);
            }
            var recNoise = await Rec(noise, "sam-szum");
            var recNoisy = await Rec(noisy, "mowa-z-szumem");
            var recClean = await Rec(clean, "czysta-mowa");
            // próbki jako float mono 48 kHz – do miar zniekształcenia i przesunięcia
            async Task<float[]> Pcm(string f)
            {
                var raw = Path.Combine(dir, "pcm.f32");
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-i", f, "-map", "0:a:0", "-ac", "1", "-ar", "48000", "-f", "f32le", raw);
                var by = File.ReadAllBytes(raw); var x = new float[by.Length / 4]; Buffer.BlockCopy(by, 0, x, 0, by.Length); return x;
            }
            // SDR względem czystej mowy (dB, z najlepszym wzmocnieniem): ile „nie-mowy” (szum + zniekształcenie) zostaje
            static double Sdr(float[] refS, float[] y, int lag = 0)
            {
                int n = Math.Min(refS.Length, y.Length) - Math.Abs(lag); double ry = 0, rr = 0;
                for (int i = Math.Max(0, -lag); i < n; i++) { double r = refS[i], v = y[i + lag]; ry += r * v; rr += r * r; }
                double g = ry / Math.Max(rr, 1e-12), err = 0, sig = 0;
                for (int i = Math.Max(0, -lag); i < n; i++) { double r = g * refS[i], v = y[i + lag]; sig += r * r; err += (v - r) * (v - r); }
                return 10 * Math.Log10(sig / Math.Max(err, 1e-12));
            }
            static int Lag(float[] a, float[] b) // przesunięcie b względem a (próbki, ±100 ms)
            {
                int best = 0; double bv = double.MinValue; int n = Math.Min(Math.Min(a.Length, b.Length), 48000 * 8);
                for (int l = -4800; l <= 4800; l += 8) { double c = 0; for (int i = 4800; i < n - 4800; i += 4) c += a[i] * b[i + l]; if (c > bv) { bv = c; best = l; } }
                for (int l = best - 8; l <= best + 8; l++) { double c = 0; for (int i = 4800; i < n - 4800; i += 2) c += a[i] * b[i + l]; if (c > bv) { bv = c; best = l; } }
                return best;
            }
            var methods = new List<MicDenoiser.Method> { MicDenoiser.Method.Basic };
            if (File.Exists(MicDenoiser.DeepFilterExe)) methods.Add(MicDenoiser.Method.DeepFilterNet);
            L($"     dostępne metody: {string.Join(", ", methods.Select(MicDenoiser.Describe))}; najlepsza: {MicDenoiser.Describe(MicDenoiser.Best)}");
            double n0 = await Mean(noise), s0 = await Mean(clean);
            var refPcm = await Pcm(clean);
            double sdrRaw = Sdr(refPcm, await Pcm(noisy));
            L($"     surowy mikrofon: szum {n0:0.0} dB, mowa {s0:0.0} dB, SDR mowy z szumem {sdrRaw:0.0} dB");
            MicDenoiser.TestSkipLeveling = true;
            var gains = new Dictionary<MicDenoiser.Method, (double Gain, double SdrNoisy, double SdrClean)>();
            foreach (var m in methods)
            {
                var nOut = await MicDenoiser.DenoiseAsync(recNoise, 2, 1.0, m);
                var sOut = await MicDenoiser.DenoiseAsync(recClean, 2, 1.0, m);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var after = await MicDenoiser.DenoiseAsync(recNoisy, 2, 1.0, m);
                double secPerMin = sw.Elapsed.TotalSeconds / (len / 60);
                double n1 = await Mean(nOut), s1 = await Mean(sOut);
                double gain = (s1 - s0) - (n1 - n0); // wyrównanie głośności podnosi też szum – liczy się różnica mowa – szum
                var cleanOut = await Pcm(sOut); var afterOut = await Pcm(after);
                int lag = Lag(refPcm, afterOut);
                double sdrC = Sdr(refPcm, cleanOut, lag), sdrN = Sdr(refPcm, afterOut, lag);
                gains[m] = (gain, sdrN, sdrC);
                L($"     {MicDenoiser.Describe(m)}: szum {n0:0.0} → {n1:0.0} dB, czysta mowa {s0:0.0} → {s1:0.0} dB, SDR mowy z szumem {sdrRaw:0.0} → {sdrN:0.0} dB, " +
                  $"czysta mowa po filtrze SDR {sdrC:0.0} dB (zniekształcenie), przesunięcie {lag / 48.0:0.0} ms, {secPerMin:0.0} s na minutę");
                double need = m == MicDenoiser.Method.Basic ? 3 : 15; // podstawowe: szum stały tak, trzasków klawiatury prawie nie rusza
                Check(gain > need, $"{MicDenoiser.Describe(m)}: przewaga mowy nad szumem wzrosła o {gain:0.0} dB (wymagane > {need})");
                Check(Math.Abs(lag) <= 48, $"{MicDenoiser.Describe(m)}: mikrofon nie przesunięty ({lag / 48.0:0.0} ms)");
            }
            if (gains.ContainsKey(MicDenoiser.Method.DeepFilterNet))
            {
                var (bg, bn, _) = gains[MicDenoiser.Method.Basic]; var (dg, dn, _) = gains[MicDenoiser.Method.DeepFilterNet];
                Check(dg > bg + 3 && dn > bn + 1, $"DeepFilterNet wyraźnie lepszy od podstawowego: szum {dg:0.0} vs {bg:0.0} dB, SDR {dn:0.0} vs {bn:0.0} dB");

                // długie nagranie (10 min): czas, pamięć osobnego procesu, długość wyniku = surowy
                var longMic = Path.Combine(dir, "dlugi_mic.wav");
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-stream_loop", "-1", "-i", noisy, "-t", "600", "-ac", "1", "-ar", "48000", longMic);
                var longDir = Path.Combine(dir, "dlugi"); Directory.CreateDirectory(longDir);
                var psi = new System.Diagnostics.ProcessStartInfo(MicDenoiser.DeepFilterExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var a in new[] { "-D", "-a", "100", "-o", longDir, longMic }) psi.ArgumentList.Add(a);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using (var pr = System.Diagnostics.Process.Start(psi)!)
                {
                    KillOnExitJob.Add(pr);
                    _ = pr.StandardError.ReadToEndAsync(); _ = pr.StandardOutput.ReadToEndAsync();
                    long peak = 0;
                    while (!pr.HasExited) { try { pr.Refresh(); peak = Math.Max(peak, pr.PeakWorkingSet64); } catch { } await Task.Delay(100); }
                    double dl = await FFmpeg.GetDurationAsync(Path.Combine(longDir, "dlugi_mic.wav"));
                    L($"     DeepFilterNet, 10 min mikrofonu: {sw.Elapsed.TotalSeconds:0.0} s ({sw.Elapsed.TotalSeconds / 10:0.0} s na minutę), szczyt pamięci procesu {peak / 1048576.0:0} MB, wynik {dl:0.00} s");
                    Check(pr.ExitCode == 0 && Math.Abs(dl - 600) < 0.05, "DeepFilterNet: 10 min – długość wyniku = surowy mikrofon");
                    Check(peak < 600L * 1048576, $"DeepFilterNet: pamięć {peak / 1048576.0:0} MB (< 600 MB), tylko na czas odszumiania");
                }
                // przerwanie: proces kończy się od razu
                using (var cts = new CancellationTokenSource(700))
                {
                    var recLong = await Rec(longMic, "dlugi-nagranie");
                    bool cancelled = false;
                    try { await MicDenoiser.DenoiseAsync(recLong, 2, 0.7, MicDenoiser.Method.DeepFilterNet, null, cts.Token); } catch (OperationCanceledException) { cancelled = true; }
                    await Task.Delay(500);
                    Check(cancelled && System.Diagnostics.Process.GetProcessesByName("deep-filter").Length == 0, "przerwanie odszumiania: deep-filter.exe zamknięty");
                }
                // nie wystartuje (uszkodzony plik) → podstawowe
                var broken = Path.Combine(dir, "zly", "deep-filter.exe"); Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
                File.WriteAllText(broken, "to nie jest program");
                MicDenoiser.TestDeepFilterExe = broken;
                var fb = await MicDenoiser.DenoiseAsync(await Rec(noisy, "zastepcze"), 2, 0.7);
                MicDenoiser.TestDeepFilterExe = null;
                Check(Path.GetFileName(fb).Contains("Basic") && new FileInfo(fb).Length > 1000, $"uszkodzony DeepFilterNet → podstawowe ({Path.GetFileName(fb)})");
            }
            MicDenoiser.TestSkipLeveling = false;
            foreach (var d in Directory.GetDirectories(dir)) foreach (var f in Directory.GetFiles(d, "mikrofon_odszumiony_*")) File.Delete(f);
            foreach (var m in methods)
                File.Copy(await MicDenoiser.DenoiseAsync(recNoisy, 2, 1.0, m), Path.Combine(dir, $"PO_{(m == MicDenoiser.Method.Basic ? "podstawowe" : "DeepFilterNet")}.wav"), true);
            File.Copy(await MicDenoiser.DenoiseAsync(recNoisy, 2, 0.7), Path.Combine(dir, "PO_domyslne_70proc.wav"), true);
            // surowy mikrofon zostaje w nagraniu; konwersja z odszumionym
            var info = await MediaInfo.ProbeAsync(recNoisy);
            Check(info.Tracks.Mic == 2, "surowy mikrofon nadal w nagraniu (ścieżka „mic”)");
            var micFile = await MicDenoiser.DenoiseAsync(recNoisy, 2, 0.7);
            var outF = Path.Combine(dir, "wynik-odszumiony.mp4");
            await VideoConverter.ConvertAsync(new ConvertRequest(recNoisy, outF, 1, len - 1, TargetPlatform.Discord, VideoCodec.H264, true, "auto", 0, 1,
                AppSettings.Load().Window(TargetPlatform.Discord), null, null, new AudioMix(1, 1, info.Tracks.System, info.Tracks.Mic, micFile)), new Progress<ConvertProgress>(), CancellationToken.None);
            var outRaw = Path.Combine(dir, "wynik-surowy.mp4");
            await VideoConverter.ConvertAsync(new ConvertRequest(recNoisy, outRaw, 1, len - 1, TargetPlatform.Discord, VideoCodec.H264, true, "auto", 0, 1,
                AppSettings.Load().Window(TargetPlatform.Discord), null, null, null), new Progress<ConvertProgress>(), CancellationToken.None);
            double dOut = await FFmpeg.GetDurationAsync(outF), dRaw = await FFmpeg.GetDurationAsync(outRaw);
            Check(Math.Abs(dOut - dRaw) < 0.1, $"konwersja z odszumionym mikrofonem: {dOut:0.00} s (surowy {dRaw:0.00} s)");
        }
        catch (Exception ex) { bad++; L("BŁĄD wyjątek: " + ex); }
        L($"koniec: {ok} OK, {bad} błędów");
        _tray?.Dispose();
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    /// <summary>
    /// --test-dzwiek "folder" laczony "spokojny.mp4" – miejsca, gdzie 1.7.7 (próbka ruchu, pętla prób, podział) spotyka 1.8.0
    /// (3 ścieżki, suwaki, odszumianie): szacunek = wynik, rozmiar w limicie, jedna ścieżka w każdej części, proporcje głośności,
    /// długość dźwięku = obraz, GIF / WebP z nagrania z 3 ścieżkami.
    /// </summary>
    private async Task JointTestAsync(string dir, string video)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-laczony.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        async Task<(int H, double Fps, double VDur, double ADur, int ATracks)> ProbeOut(string f)
        {
            var r = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[] { "-v", "error", "-show_entries", "stream=codec_type,height,avg_frame_rate,duration", "-of", "csv=p=0", f });
            int h = 0, at = 0; double fps = 0, vd = 0, ad = 0;
            foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var c = line.Trim().Split(',');
                if (c[0] == "video") { h = int.Parse(c[1]); var fr = c[2].Split('/'); fps = double.Parse(fr[0]) / double.Parse(fr[1]); double.TryParse(c[3], NumberStyles.Float, CultureInfo.InvariantCulture, out vd); }
                else if (c[0] == "audio") { at++; double.TryParse(c[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out ad); }
            }
            return (h, fps, vd, ad, at);
        }
        try
        {
            var s = AppSettings.Load();
            var dw = s.Window(TargetPlatform.Discord)!;
            // nagranie: spokojny obraz 240 s + dźwięk komputera 300 Hz + mikrofon 3000 Hz (umiarkowanie głośno – bez ogranicznika)
            const double sec = 240;
            var v = Path.Combine(dir, "obraz.mp4");
            await Ff("-y", "-hide_banner", "-loglevel", "error", "-i", video, "-t", FFmpeg.Inv(sec), "-an", "-c", "copy", v);
            var sys = Path.Combine(dir, "system.wav"); var mic = Path.Combine(dir, "mic.wav");
            await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"sine=f=300:sample_rate=48000:d={sec},volume=0.5", "-ac", "2", sys);
            await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"sine=f=3000:sample_rate=48000:d={sec},volume=0.5", "-ac", "1", mic);
            var rec = Path.Combine(dir, "nagranie.mp4");
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", v, "-i", sys, "-i", mic, "-map", "0:v:0" };
            AudioTracks.AddMux(args, new List<(int, string)> { (1, AudioTracks.System), (2, AudioTracks.Mic) });
            args.AddRange(new[] { "-c:v", "copy", "-shortest", "-movflags", "+faststart", rec });
            await Ff(args.ToArray());
            var info = await MediaInfo.ProbeAsync(rec);
            var lay = info.Tracks;
            Check(lay.System == 1 && lay.Mic == 2, $"nagranie: ścieżki {string.Join(",", info.AudioTitles)}, {info.Width}×{info.Height}, {info.Duration:0.0} s");
            double baseDiff = await ToneDb(rec, 300, 10, 20) - await ToneDb(rec, 3000, 10, 20);

            // 1) próbka ruchu przy nagraniu z 3 ścieżkami + szacunek edytora = wynik (podział auto i wymuszony), suwaki 150 % / 50 %
            var mix = new AudioMix(1.5, 0.5, lay.System, lay.Mic);
            var probeReq = new ConvertRequest(rec, Path.Combine(dir, "x.mp4"), 0, info.Duration, TargetPlatform.Discord, VideoCodec.H264, true, "auto", 0, 1.0, dw, null, null, mix);
            var factor = await MotionSampler.FactorAsync(probeReq, CancellationToken.None);
            L($"     próbka ruchu: {MotionSampler.Describe(factor)} (współczynnik {factor?.ToString("0.00") ?? "brak"})");
            Check(factor is > 0 and <= 1, "próbka ruchu działa na nagraniu z 3 ścieżkami");
            foreach (var mode in new[] { VideoConverter.SplitMode.Auto, VideoConverter.SplitMode.On })
            {
                int n = VideoConverter.PartsFor(info.Width, info.Height, info.Duration, 1.0, "auto", 0, VideoCodec.H264, dw, true, mode, factor ?? 1);
                var plan = VideoConverter.PlanFor(info.Width, info.Height, info.Duration / n, 1.0, "auto", 0, VideoCodec.H264, dw, true, factor ?? 1);
                var outF = Path.Combine(TempFiles.NewSession(), $"laczony_{mode}.mp4");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var res = await VideoConverter.ConvertSplitAsync(probeReq with { Output = outF, ContentFactor = factor }, new Progress<ConvertProgress>(), CancellationToken.None, mode);
                var desc = new List<string>();
                bool match = res.Count == n, inLimit = true, oneTrack = true, sync = true;
                double ratioErr = 0;
                foreach (var r in res)
                {
                    var o = await ProbeOut(r.Path);
                    desc.Add($"{o.H}p@{o.Fps:0.#} {r.Bytes / 1e6:0.0} MB obraz {o.VDur:0.00} s / dźwięk {o.ADur:0.00} s");
                    match &= o.H == plan.Height && Math.Abs(o.Fps - plan.Fps) < 0.6;
                    inLimit &= r.Bytes <= dw.Safe;
                    oneTrack &= o.ATracks == 1;
                    sync &= Math.Abs(o.VDur - o.ADur) < 0.15;
                    double diff = await ToneDb(r.Path, 300, 2, 10) - await ToneDb(r.Path, 3000, 2, 10);
                    ratioErr = Math.Max(ratioErr, Math.Abs(diff - baseDiff - 20 * Math.Log10(1.5 / 0.5)));
                }
                L($"     {mode}: szacunek {n} × {plan.Height}p@{plan.Fps:0.#} | wynik {res.Count} × [{string.Join("; ", desc)}] w {sw.Elapsed.TotalSeconds:0} s");
                Check(match, $"{mode}: szacunek edytora = wynik");
                Check(inLimit, $"{mode}: każda część w limicie Discorda");
                Check(oneTrack, $"{mode}: w każdej części jedna (zmiksowana) ścieżka");
                Check(sync, $"{mode}: dźwięk tak długi jak obraz w każdej części");
                Check(ratioErr < 1.5, $"{mode}: suwaki 150 % / 50 % w każdej części (odchyłka {ratioErr:0.0} dB od +9,5 dB)");
            }

            // 2) odszumiony mikrofon + próbka ruchu liczona w konwersji (ContentFactor = null) + podział
            var den = await MicDenoiser.DenoiseAsync(rec, lay.Mic!.Value, 0.7, MicDenoiser.Method.Basic);
            var dReq = probeReq with { Output = Path.Combine(TempFiles.NewSession(), "odszumiony.mp4"), Mix = mix with { MicFile = den } };
            var dres = await VideoConverter.ConvertSplitAsync(dReq, new Progress<ConvertProgress>(), CancellationToken.None, VideoConverter.SplitMode.On);
            bool dOk = dres.Count >= 1;
            foreach (var r in dres) { var o = await ProbeOut(r.Path); dOk &= o.ATracks == 1 && Math.Abs(o.VDur - o.ADur) < 0.15 && r.Bytes <= dw.Safe; }
            Check(dOk, $"odszumiony mikrofon + podział na {dres.Count} cz.: jedna ścieżka, dźwięk = obraz, w limicie");

            // 3) wycięty fragment (2 min) – mikrofon odszumiony z całego nagrania, a i tak w miejscu
            var cut = probeReq with { TrimStart = 60, TrimEnd = 180, Output = Path.Combine(TempFiles.NewSession(), "fragment.mp4"), Mix = mix with { MicFile = den } };
            var cr = await VideoConverter.ConvertAsync(cut, new Progress<ConvertProgress>(), CancellationToken.None);
            var co = await ProbeOut(cr.Path);
            Check(Math.Abs(co.VDur - 120) < 0.2 && Math.Abs(co.ADur - co.VDur) < 0.15, $"fragment 60–180 s z odszumionym mikrofonem: obraz {co.VDur:0.00} s, dźwięk {co.ADur:0.00} s");

            // 4) GIF i WebP z nagrania z 3 ścieżkami
            foreach (var fmt in new[] { AnimationExporter.Format.Gif, AnimationExporter.Format.WebP })
            {
                var ext = fmt == AnimationExporter.Format.WebP ? ".webp" : ".gif";
                var gReq = new ConvertRequest(rec, Path.Combine(TempFiles.NewSession(), "anim" + ext), 30, 36, TargetPlatform.Gif, VideoCodec.H264, false, "auto", 0, 1.0, null, null, null, mix);
                var gr = await AnimationExporter.ExportAsync(gReq, fmt, s.AnimationLimitBytes, info.Width, new Progress<ConvertProgress>(), CancellationToken.None);
                Check(File.Exists(gr.Path) && gr.Bytes > 0 && gr.Bytes <= s.AnimationLimitBytes, $"{fmt} z nagrania z 3 ścieżkami: {gr.Bytes / 1e6:0.00} MB");
            }
        }
        catch (Exception ex) { bad++; L("BŁĄD wyjątek: " + ex); }
        L($"koniec: {ok} OK, {bad} błędów");
        _tray?.Dispose();
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    private async Task AudioTestAsync(string dir, bool drift)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-dzwiek.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        try
        {
            if (!drift)
            {
                // sztuczne nagranie: obraz 20 s + dwa źródła (głośne, żeby 200 % musiało dotknąć ogranicznika)
                var v = Path.Combine(dir, "obraz.mp4");
                var sys = Path.Combine(dir, "system.wav");
                var mic = Path.Combine(dir, "mic.wav");
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=20", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", v);
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=f=300:sample_rate=48000:d=20,volume=6", "-ac", "2", sys);
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=f=3000:sample_rate=48000:d=20,volume=6", "-ac", "1", mic);
                var rec = Path.Combine(dir, "nagranie.mp4");
                var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", v, "-i", sys, "-i", mic, "-map", "0:v:0" };
                AudioTracks.AddMux(args, new List<(int, string)> { (1, AudioTracks.System), (2, AudioTracks.Mic) });
                args.AddRange(new[] { "-c:v", "copy", "-shortest", "-movflags", "+faststart", rec });
                await Ff(args.ToArray());
                var info = await MediaInfo.ProbeAsync(rec);
                Check(string.Join(",", info.AudioTitles) == "mix,system,mic", $"nagranie: ścieżki {string.Join(",", info.AudioTitles)}");
                Check(info.Tracks.System == 1 && info.Tracks.Mic == 2, "układ ścieżek odczytany");
                double mix440 = await ToneDb(rec, 300), mix1000 = await ToneDb(rec, 3000);
                Check(mix440 > -30 && mix1000 > -30, $"mix ma oba tony ({mix440:0.0} / {mix1000:0.0} dB)");

                // jedno źródło – jedna ścieżka z tytułem
                var one = Path.Combine(dir, "jedno.mp4");
                args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", v, "-i", mic, "-map", "0:v:0" };
                AudioTracks.AddMux(args, new List<(int, string)> { (1, AudioTracks.Mic) });
                args.AddRange(new[] { "-c:v", "copy", "-shortest", one });
                await Ff(args.ToArray());
                var info1 = await MediaInfo.ProbeAsync(one);
                Check(string.Join(",", info1.AudioTitles) == "mic" && info1.Tracks.Mic == 0 && info1.Tracks.System == null, $"jedno źródło: {string.Join(",", info1.AudioTitles)}");

                async Task<string> Conv(string name, AudioMix? mix, double speed = 1, OverlayImage[]? ov = null, string? input = null)
                {
                    var outF = Path.Combine(dir, name + ".mp4");
                    var req = new ConvertRequest(input ?? rec, outF, 2, 12, TargetPlatform.Discord, VideoCodec.H264, true, "auto", 0, speed,
                        AppSettings.Load().Window(TargetPlatform.Discord), ov, null, mix);
                    var res = await VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(), CancellationToken.None);
                    return res.Path;
                }
                var lay = info.Tracks;
                var d = await Conv("domyslnie", new AudioMix(1, 1, lay.System, lay.Mic));
                var dInfo = await MediaInfo.ProbeAsync(d);
                double d440 = await ToneDb(d, 300), d1000 = await ToneDb(d, 3000);
                Check(dInfo.AudioTitles.Count == 1, $"wynik: jedna ścieżka dźwięku ({dInfo.AudioTitles.Count})");
                Check(Math.Abs(d440 - mix440) < 1.5 && Math.Abs(d1000 - mix1000) < 1.5, $"suwaki 100/100 = jak dotąd (mix): 440 {d440:0.0} dB, 1000 {d1000:0.0} dB");
                var noSys = await Conv("bez-systemu", new AudioMix(0, 1, lay.System, lay.Mic));
                double n440 = await ToneDb(noSys, 300), n1000 = await ToneDb(noSys, 3000);
                Check(n440 < d440 - 25 && Math.Abs(n1000 - d1000) < 2, $"dźwięk komputera 0 %: 440 {n440:0.0} dB, 1000 {n1000:0.0} dB");
                var noMic = await Conv("bez-mikrofonu", new AudioMix(1, 0, lay.System, lay.Mic));
                double m440 = await ToneDb(noMic, 300), m1000 = await ToneDb(noMic, 3000);
                Check(m1000 < d1000 - 25 && Math.Abs(m440 - d440) < 2, $"mikrofon 0 %: 440 {m440:0.0} dB, 1000 {m1000:0.0} dB");
                var loud = await Conv("200", new AudioMix(2, 2, lay.System, lay.Mic));
                double peak = await PeakDb(loud);
                Check(peak <= 0.0, $"200 %/200 % bez przesterowania (szczyt {peak:0.0} dBFS)");
                var mic50 = await Conv("mikrofon-50", new AudioMix(1, 0.5, lay.System, lay.Mic));
                double h1000 = await ToneDb(mic50, 3000);
                Check(Math.Abs(h1000 - (d1000 - 6)) < 1.5, $"mikrofon 50 % ≈ −6 dB ({h1000 - d1000:0.0} dB)");
                var fast = await Conv("x2", new AudioMix(1, 0, lay.System, lay.Mic), 2);
                double fdur = await FFmpeg.GetDurationAsync(fast), f1000 = await ToneDb(fast, 3000), f440 = await ToneDb(fast, 300);
                Check(Math.Abs(fdur - 5) < 0.3 && f1000 < f440 - 25, $"przyspieszenie 2× z suwakiem: {fdur:0.00} s, mic wyciszony");
                var png = Path.Combine(dir, "rys.png");
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=red@0.5:s=1280x720,format=rgba", "-frames:v", "1", png);
                var ov = await Conv("rysunek", new AudioMix(0, 1, lay.System, lay.Mic), 1, new[] { new OverlayImage(png, 3, 6) });
                double o440 = await ToneDb(ov, 300);
                Check(o440 < d440 - 25, $"z rysunkiem (filter_complex): dźwięk komputera wyciszony ({o440:0.0} dB)");
                var none = await Conv("oba-wyciszone", new AudioMix(0, 0, lay.System, lay.Mic));
                var noneInfo = await MediaInfo.ProbeAsync(none);
                Check(!noneInfo.HasAudio, "oba wyciszone – wynik bez dźwięku");
                var oneOut = await Conv("jedno-120", new AudioMix(1, 1.2, info1.Tracks.System, info1.Tracks.Mic), input: one);
                double o1 = await ToneDb(oneOut, 3000), o0 = await ToneDb(await Conv("jedno-100", null, input: one), 3000);
                Check(Math.Abs(o1 - o0 - 1.58) < 0.5, $"jedna ścieżka (mic) 120 %: +{o1 - o0:0.0} dB (≈ +1,6)");
                var old = await Conv("bez-mix", null);
                Check(Math.Abs(await ToneDb(old, 300) - d440) < 0.5, "Mix = null daje to samo co 100/100");

                // edytor (poza ekranem, bez aktywacji): suwaki tylko dla istniejących ścieżek, wyciszanie prawdziwym kliknięciem
                async Task<EditorWindow> Open(string file)
                {
                    var session = TempFiles.NewSession();
                    var copy = Path.Combine(session, "nagranie.mp4");
                    File.Copy(file, copy, true);
                    var ed = new EditorWindow(copy, session, AppSettings.Load())
                    { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
                    ed.Show();
                    await Task.Delay(3000);
                    return ed;
                }
                // bez pytania „usunąć nagranie?” (okno dialogowe nie może się pokazać w teście)
                void Shut(EditorWindow ed)
                {
                    typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(ed, true);
                    ed.Close();
                }
                FrameworkElement F(EditorWindow ed, string n) => (FrameworkElement)ed.FindName(n);
                var e1 = await Open(rec);
                Check(F(e1, "SysVolPanel").Visibility == Visibility.Visible && F(e1, "MicVolPanel").Visibility == Visibility.Visible,
                    "dwie ścieżki: oba suwaki pokazane");
                var micSlider = (System.Windows.Controls.Slider)F(e1, "MicVolSlider");
                L($"     klik wycisz mikrofon: {RoutedClick(F(e1, "MicVolMute"))}");
                Check(micSlider.Value == 0 && e1.TestMix is { MicVolume: 0, SystemVolume: 1 }, $"wyciszenie mikrofonu → {e1.TestMix}");
                RoutedClick(F(e1, "MicVolMute"));
                Check(micSlider.Value == 100, $"przywrócenie mikrofonu → {micSlider.Value} %");
                ((System.Windows.Controls.Slider)F(e1, "SysVolSlider")).Value = 150;
                Check(((System.Windows.Controls.TextBlock)F(e1, "SysVolText")).Text == "150 %" && e1.TestMix is { SystemVolume: 1.5 }, "suwak 150 % → opis i miks");
                L($"     klik „Odszumianie”: {RoutedClick(F(e1, "DenoiseBox"))}");
                for (int w = 0; w < 50 && e1.TestMix?.MicFile == null; w++) await Task.Delay(100);
                Check(e1.TestMix?.MicFile is { } mf && File.Exists(mf), $"odszumianie w tle → miks z odszumionym mikrofonem ({Path.GetFileName(e1.TestMix?.MicFile ?? "brak")})");
                RoutedClick(F(e1, "DenoiseBox"));
                Check(e1.TestMix?.MicFile == null, "wyłączone odszumianie → surowy mikrofon");
                Shut(e1);
                var e2 = await Open(one);
                Check(F(e2, "SysVolPanel").Visibility == Visibility.Collapsed && F(e2, "MicVolPanel").Visibility == Visibility.Visible, "tylko mikrofon: suwak dźwięku komputera ukryty");
                Shut(e2);
                var plain = Path.Combine(dir, "stare.mp4"); // nagranie jak z 1.7.6: jedna ścieżka bez tytułu
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-i", v, "-i", sys, "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "aac", "-shortest", plain);
                var e3 = await Open(plain);
                Check(F(e3, "SysVolPanel").Visibility == Visibility.Collapsed && F(e3, "MicVolPanel").Visibility == Visibility.Collapsed && e3.TestMix == null,
                    "nagranie z 1.7.6 / plik z dysku: bez suwaków, konwersja jak dotąd");
                Shut(e3);
            }
            else
            {
                // 30 min: tyknięcie 2 kHz co 60 s w „system”, 3 kHz w „mic” przesunięte o 30 s; po złożeniu i konwersji tyknięcia
                // mają być w tym samym miejscu (± 1 klatka audio). Sprawdza nasz tor (skład + konwersja), nie zegar karty dźwiękowej.
                const int min = 30;
                var v = Path.Combine(dir, "obraz30.mp4");
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"color=c=gray:s=640x360:r=30:d={min * 60}", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", v);
                string Tick(int hz, int offs) => $"sine=f={hz}:sample_rate=48000:d={min * 60},volume='if(lt(mod(t-{offs},60),0.05),1,0)':eval=frame";
                var sys = Path.Combine(dir, "sys30.wav"); var mic = Path.Combine(dir, "mic30.wav");
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", Tick(2000, 0), "-ac", "2", sys);
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", Tick(3000, 30), "-ac", "1", mic);
                var rec = Path.Combine(dir, "nagranie30.mp4");
                var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", v, "-i", sys, "-i", mic, "-map", "0:v:0" };
                AudioTracks.AddMux(args, new List<(int, string)> { (1, AudioTracks.System), (2, AudioTracks.Mic) });
                args.AddRange(new[] { "-c:v", "copy", "-shortest", rec });
                await Ff(args.ToArray());
                var info = await MediaInfo.ProbeAsync(rec);
                var outF = Path.Combine(dir, "wynik30.mp4");
                var req = new ConvertRequest(rec, outF, 0, min * 60, TargetPlatform.Custom, VideoCodec.H264, true, "auto", 0, 1, null, null, null,
                    new AudioMix(1.5, 0.8, info.Tracks.System, info.Tracks.Mic));
                await VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(), CancellationToken.None);
                foreach (var (hz, offs) in new[] { (2000, 0), (3000, 30) })
                    foreach (var m in new[] { 1, 15, 29 })
                    {
                        // gdzie wypada tyknięcie w wyniku: silencedetect na paśmie tonu w oknie ±1 s
                        double expect = m * 60 + offs; if (expect >= min * 60) expect -= 60;
                        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-hide_banner", "-nostats", "-ss", FFmpeg.Inv(expect - 1), "-t", "2", "-i", outF,
                            "-af", $"bandpass=f={hz}:width_type=q:w=8,silencedetect=n=-35dB:d=0.02", "-f", "null", "-" });
                        var end = r.StdErr.Split('\n').FirstOrDefault(l => l.Contains("silence_end:"));
                        double at = end == null ? double.NaN : expect - 1 + double.Parse(end[(end.IndexOf("silence_end:") + 12)..].Split('|')[0].Trim(), CultureInfo.InvariantCulture);
                        Check(Math.Abs(at - expect) < 0.03, $"tyknięcie {hz} Hz w {expect:0} s: jest w {at:0.000} s (różnica {(at - expect) * 1000:0} ms)");
                    }
            }
        }
        catch (Exception ex) { bad++; L("BŁĄD wyjątek: " + ex); }
        L($"koniec: {ok} OK, {bad} błędów");
        _tray?.Dispose();
        Environment.Exit(bad == 0 ? 0 : 1);
    }
}
#endif
