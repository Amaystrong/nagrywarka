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
        if (e.Args.Skip(i + 2).Any(a => a == "aplikacja")) _ = AppAudioTestAsync(e.Args[i + 1]);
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
