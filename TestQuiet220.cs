#if DEBUG
using System.Diagnostics;
using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Nagrywarka;

/// <summary>
/// --test-bez-odsluchu220 "folder" – 2.2.0: nagrywanie bez odsłuchu i wskaźnik dźwięku.
/// Dźwięk grają WYŁĄCZNIE pomocnicze procesy testu (ton 1 kHz −90 dBFS, niesłyszalny); ściszane są tylko ich sesje,
/// nagrywany tylko proces testu z potomkami. Cudzych aplikacji, ich głośności ani urządzeń test nie rusza.
/// </summary>
public partial class App
{
    private bool RunQuiet220TestMode(StartupEventArgs e)
    {
        int h = Array.FindIndex(e.Args, a => a.Equals("--test-pomocnik-ton", StringComparison.OrdinalIgnoreCase));
        if (h >= 0) { _ = HelperToneAsync(double.Parse(e.Args[h + 1], System.Globalization.CultureInfo.InvariantCulture), int.Parse(e.Args[h + 2]), e.Args.Length > h + 3 ? e.Args[h + 3] : null); return true; }
        int w = Array.FindIndex(e.Args, a => a.Equals("--test-pomocnik-wycisz", StringComparison.OrdinalIgnoreCase));
        if (w >= 0) { HelperSilence(int.Parse(e.Args[w + 1]), e.Args[w + 2]); return true; }
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-bez-odsluchu220", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Quiet220TestAsync(e.Args[i + 1]);
        return true;
    }

    /// <summary>Pomocnik: gra ton 1 kHz o podanym poziomie (dBFS) przez N sekund; gdy pojawi się plik-wyzwalacz – uruchamia
    /// proces potomny grający ton −6 dB ciszej (jak nowa karta przeglądarki).</summary>
    private async Task HelperToneAsync(double db, int seconds, string? childTrigger)
    {
        try
        {
            if (childTrigger != null)
                _ = Task.Run(async () =>
                {
                    while (!File.Exists(childTrigger)) await Task.Delay(50);
                    Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--test-pomocnik-ton {(db - 6).ToString(System.Globalization.CultureInfo.InvariantCulture)} {seconds}") { UseShellExecute = false });
                });
            var sine = new SignalGenerator(48000, 2) { Frequency = 1000, Gain = Math.Pow(10, db / 20), Type = SignalGeneratorType.Sin };
            using var dev = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            using var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 30);
            o.Init(sine);
            o.Play();
            await Task.Delay(seconds * 1000);
            o.Stop();
        }
        catch { }
        Shutdown(0);
    }

    /// <summary>Pomocnik: ścisza drzewo procesu root i czeka (test go zabija – „awaria w trakcie”).</summary>
    private void HelperSilence(int root, string marker)
    {
        var s = new AppSilencer(root, "test", marker, null);
        s.Start();
        File.WriteAllText(marker + ".gotowe", s.Sessions.ToString());
        Thread.Sleep(Timeout.Infinite);
    }

    private sealed class Tap
    {
        public readonly List<float> L = new(); // lewy kanał
        public readonly object Lock = new();
        public long Count { get { lock (Lock) return L.Count; } }
        public float[] From(long start) { lock (Lock) return L.Skip((int)Math.Min(start, L.Count)).ToArray(); }
    }

    private async Task Quiet220TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-bez-odsluchu220.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        var helpers = new List<Process>();
        ProcessLoopbackCapture? cap = null;
        int me = Environment.ProcessId;
        string marker = Path.Combine(dir, "glosnosc-przywroc.json");
        try { File.Delete(marker); } catch { }
        // pomocnik jako osobna aplikacja (inna nazwa pliku = inna aplikacja dla Windows, własne drzewo procesów)
        string helperExe = Path.Combine(AppContext.BaseDirectory, "NagrywarkaTestTon.exe");
        File.Copy(Environment.ProcessPath!, helperExe, true);
        string trigger = Path.Combine(dir, "start-dziecko");
        try { File.Delete(trigger); } catch { }
        Process Helper(double db, int sec)
        {
            var p = Process.Start(new ProcessStartInfo(helperExe, $"--test-pomocnik-ton {db.ToString(System.Globalization.CultureInfo.InvariantCulture)} {sec} \"{trigger}\"") { UseShellExecute = false })!;
            helpers.Add(p);
            return p;
        }
        Process? ChildOf(int pid)
        {
            foreach (var kv in AppAudio.Snapshot()) if (kv.Value.Parent == pid) try { var c = Process.GetProcessById(kv.Key); helpers.Add(c); return c; } catch { }
            return null;
        }
        List<AudioSessionControl> SessionsOf(int pid)
        {
            using var en = new MMDeviceEnumerator();
            var r = new List<AudioSessionControl>();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                d.AudioSessionManager.RefreshSessions();
                var ss = d.AudioSessionManager.Sessions;
                for (int k = 0; k < ss.Count; k++) if ((int)ss[k].GetProcessID == pid) r.Add(ss[k]);
            }
            return r;
        }
        void SetVol(int pid, float v) { foreach (var s in SessionsOf(pid)) s.SimpleAudioVolume.Volume = v; }
        float GetVol(int pid) => SessionsOf(pid).Select(s => s.SimpleAudioVolume.Volume).DefaultIfEmpty(-1).First();
        static double Rms(float[] x) => x.Length == 0 ? 0 : Math.Sqrt(x.Select(v => (double)v * v).Average());
        static double Db(double r) => 20 * Math.Log10(Math.Max(r, 1e-15));

        try
        {
            // ---------- 0) logika wzmocnienia bez dźwięku (symulacja) ----------
            GainSimulation(L, Check);
            MeterSimulation(L, Check);

            // ---------- 1) pomiar ściszenia na pomocniku ----------
            var h1 = Helper(-90, 120);
            await Task.Delay(1500);
            // głośność pomocnika (testowy Nagrywarka.exe – nie program użytkownika) mogła zostać zapamiętana przez Windows po przerwanym teście
            if (Math.Abs(GetVol(h1.Id) - 1) > 1e-4) { L($"     pomocnik startuje z zapamiętaną głośnością {GetVol(h1.Id):E1} – ustawiam 100 %"); SetVol(h1.Id, 1); }
            Check(SessionsOf(h1.Id).Count > 0, $"pomocnik gra (sesji: {SessionsOf(h1.Id).Count}, głośność {GetVol(h1.Id):0.00})");
            var tap = new Tap();
            cap = new ProcessLoopbackCapture("test") { TestPid = h1.Id };
            cap.DataAvailable += (_, a) => { lock (tap.Lock) for (int k = 0; k + 8 <= a.BytesRecorded; k += 8) tap.L.Add(BitConverter.ToSingle(a.Buffer, k)); };
            cap.StartRecording();
            await Task.Delay(800);
            // testowy Nagrywarka.exe mógł zostać zapamiętany przez Windows jako ściszony (przerwany wcześniejszy test) – tylko on
            if (GetVol(me) is var mv && mv >= 0 && Math.Abs(mv - 1) > 1e-4) { L($"     sesja testu miała zapamiętaną głośność {mv:E1} – ustawiam 100 %"); SetVol(me, 1); }
            async Task<float[]> Window(int ms) { long s0 = tap.Count; await Task.Delay(ms); return tap.From(s0); }
            var basis = await Window(800);
            double b = Rms(basis);
            L($"     poziom bez ściszenia: {Db(b * Math.Sqrt(2)):0.0} dBFS");
            Check(b > 1e-6, "nagrywanie pomocnika działa");
            var levels = new List<string>();
            double linErr = 0; float readBack = 0;
            foreach (var v in new[] { 0.5f, 0.1f, 0.01f, 1e-3f, 1e-4f, 1e-5f })
            {
                SetVol(h1.Id, v);
                await Task.Delay(500);
                var x = await Window(600);
                double ratio = Rms(x) / b;
                if (v == AppSilencer.Factor) readBack = GetVol(h1.Id);
                linErr = Math.Max(linErr, Math.Abs(Db(ratio) - Db(v)));
                // sygnał po wzmocnieniu z powrotem – czy to wciąż czysty ton (szum/zniekształcenia względem tonu)
                double snr = ToneSnr(x.Select(s => s / v).ToArray());
                levels.Add($"{v:0.#####}: {Db(ratio):0.0} dB, po wzmocnieniu czystość tonu {snr:0} dB");
            }
            SetVol(h1.Id, 1);
            foreach (var l in levels) L("     głośność sesji " + l);
            double snrBase = ToneSnr(basis);
            L($"     czystość tonu bez ściszenia: {snrBase:0} dB; odczytana głośność po ustawieniu {AppSilencer.Factor}: {readBack:E2}");
            Check(linErr < 0.5, $"głośność sesji działa liniowo na próbki (1 % = −40 dB, 0,01 % = −80 dB), największa odchyłka {linErr:0.00} dB");
            Check(AppSilencer.Near(readBack, AppSilencer.Factor), "Windows przyjmuje głośność 0,01 % bez zaokrąglania do zera");

            // opóźnienie: od zmiany głośności do zmiany w nagraniu
            async Task<double> Latency(float to)
            {
                await Task.Delay(400);
                long s0 = tap.Count;
                var sw = Stopwatch.StartNew();
                SetVol(h1.Id, to);
                await Task.Delay(700);
                var x = tap.From(s0);
                double before = to < 1 ? b : b * AppSilencer.Factor;
                int win = 48; // 1 ms
                for (int k = 0; k + win <= x.Length; k += win)
                {
                    double r = Rms(x.Skip(k).Take(win).ToArray());
                    if (to < 1 ? r < b * 0.1 : r > b * 0.5) return k / 48.0;
                }
                return double.NaN;
            }
            double latDown = Math.Max(await Latency(AppSilencer.Factor), 0), latUp = await Latency(1);
            L($"     opóźnienie zmiany w nagraniu: ściszenie {latDown:0} ms, powrót {latUp:0} ms (licząc od zapisanych próbek)");
            Check(!double.IsNaN(latUp) && latUp < 300, $"zmiana głośności dociera do nagrania w {latUp:0} ms (wstrzymanie wzmocnienia: {new SafeGain().HoldMs} ms)");

            // ---------- 2) cały tryb na pomocnikach: ściszenie, nowa sesja w trakcie, wyłączenie ----------
            cap.StopRecording(); cap.Dispose(); cap = null;
            await Task.Delay(300);
            var wav = Path.Combine(dir, "nagranie.wav");
            double fs = basis.Max(v => Math.Abs(v)) * 2.2; // „pełna skala” w świecie cichego sygnału testowego
            var rec = AudioRecorder.FromCapture(new ProcessLoopbackCapture("test") { TestPid = h1.Id }, wav, "test", AudioTracks.System, "test");
            rec.Gain.FullScale = fs;
            rec.Start();
            await Task.Delay(1000);
            {
                using var en = new MMDeviceEnumerator();
                var tree = AppAudio.Snapshot();
                foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    d.AudioSessionManager.RefreshSessions();
                    var ss = d.AudioSessionManager.Sessions;
                    for (int k = 0; k < ss.Count; k++)
                    {
                        int pid = (int)ss[k].GetProcessID;
                        if (AppAudio.RootOf(pid, tree) != h1.Id) continue;
                        L($"     sesja: pid {pid}{(pid == me ? " (test)" : pid == h1.Id ? " (pomocnik)" : "")}, stan {ss[k].State}, głośność {ss[k].SimpleAudioVolume.Volume:E1}, id …{ss[k].GetSessionIdentifier[^40..]}, inst …{ss[k].GetSessionInstanceIdentifier[^30..]}");
                    }
                }
            }
            var sil = new AppSilencer(h1.Id, "test", marker, null);
            string? took = null;
            sil.UserTookOver += m => took = m;
            var tOn = rec.DurationSecondsLive();
            rec.Gain.SetTarget(1 / AppSilencer.Factor);
            sil.Start();
            Check(sil.Sessions >= 1 && AppSilencer.Near(GetVol(h1.Id), AppSilencer.Factor) && File.Exists(marker),
                $"włączone: ściszone sesje {sil.Sessions}, głośność pomocnika {GetVol(h1.Id):E1}, znacznik na dysku");
            await Task.Delay(1500);
            var tNew = rec.DurationSecondsLive();
            File.WriteAllText(trigger, ""); // proces potomny pomocnika – nowa sesja w trakcie (nowa karta przeglądarki)
            await Task.Delay(1500);
            var h2 = ChildOf(h1.Id) ?? throw new InvalidOperationException("brak procesu potomnego pomocnika");
            Check(sil.Sessions >= 2 && AppSilencer.Near(GetVol(h2.Id), AppSilencer.Factor) && AppSilencer.Near(GetVol(h1.Id), AppSilencer.Factor),
                $"nowy proces tej samej aplikacji w trakcie: ściszony raz ({GetVol(h1.Id):E1} / {GetVol(h2.Id):E1}, sesji pod opieką {sil.Sessions})");
            await Task.Delay(1000);
            var tOff = rec.DurationSecondsLive();
            rec.Gain.SetTarget(1);
            sil.Stop();
            Check(Math.Abs(GetVol(h1.Id) - 1) < 1e-4 && Math.Abs(GetVol(h2.Id) - 1) < 1e-4 && !File.Exists(marker),
                $"wyłączone: głośność wróciła ({GetVol(h1.Id):0.00}, {GetVol(h2.Id):0.00}), znacznik usunięty");
            await Task.Delay(1000);
            await rec.StopAsync(); rec.Dispose();
            AnalyseRecording(wav, b, fs, tOn, tNew, tOff, L, Check, rec.Gain.Fallbacks);

            // ---------- 3) użytkownik sam zmienia głośność w trakcie ----------
            sil = new AppSilencer(h1.Id, "test", marker, null);
            took = null;
            sil.UserTookOver += m => took = m;
            sil.Start();
            await Task.Delay(500);
            SetVol(h1.Id, 0.3f); // „użytkownik” przesuwa suwak aplikacji w mikserze
            var sw2 = Stopwatch.StartNew();
            while (took == null && sw2.ElapsedMilliseconds < 2000) await Task.Delay(50);
            Check(took != null && !sil.Active, $"zmiana głośności przez użytkownika zauważona po {sw2.ElapsedMilliseconds} ms: „{took}”");
            Check(Math.Abs(GetVol(h1.Id) - 0.3f) < 1e-3 && Math.Abs(GetVol(h2.Id) - 1) < 1e-4 && !File.Exists(marker),
                $"jego głośność zostaje ({GetVol(h1.Id):0.00}), reszta przywrócona ({GetVol(h2.Id):0.00}), znacznik usunięty");
            SetVol(h1.Id, 1);
            // wyciszenie przez użytkownika
            sil = new AppSilencer(h1.Id, "test", marker, null);
            took = null; sil.UserTookOver += m => took = m;
            sil.Start();
            await Task.Delay(400);
            foreach (var s in SessionsOf(h2.Id)) s.SimpleAudioVolume.Mute = true;
            sw2.Restart();
            while (took == null && sw2.ElapsedMilliseconds < 2000) await Task.Delay(50);
            Check(took != null && SessionsOf(h2.Id).All(s => s.SimpleAudioVolume.Mute) && Math.Abs(GetVol(h1.Id) - 1) < 1e-4,
                $"wyciszenie przez użytkownika: tryb wyłączony, wyciszenie zostaje, głośność wróciła ({GetVol(h1.Id):0.00}) („{took}”)");
            foreach (var s in SessionsOf(h2.Id)) s.SimpleAudioVolume.Mute = false;
            // aplikacja była już wyciszona przed włączeniem – wyciszenia nie ruszamy, po wyłączeniu nadal wyciszona
            foreach (var s in SessionsOf(h2.Id)) s.SimpleAudioVolume.Mute = true;
            sil = new AppSilencer(h1.Id, "test", marker, null);
            sil.Start(); await Task.Delay(400); sil.Stop();
            Check(SessionsOf(h2.Id).All(s => s.SimpleAudioVolume.Mute) && Math.Abs(GetVol(h2.Id) - 1) < 1e-4, "aplikacja wyciszona wcześniej: zostaje wyciszona, głośność bez zmian");
            foreach (var s in SessionsOf(h2.Id)) s.SimpleAudioVolume.Mute = false;

            // ---------- 4) awaria w trakcie (proces ściszający zabity) → przywrócenie przy starcie ----------
            var killer = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--test-pomocnik-wycisz {h1.Id} \"{marker}\"") { UseShellExecute = false })!;
            helpers.Add(killer);
            var sw3 = Stopwatch.StartNew();
            while (!File.Exists(marker + ".gotowe") && sw3.ElapsedMilliseconds < 8000) await Task.Delay(100);
            await Task.Delay(300);
            killer.Kill(); killer.WaitForExit(3000);
            try { File.Delete(marker + ".gotowe"); } catch { }
            Check(AppSilencer.Near(GetVol(h1.Id), AppSilencer.Factor) && File.Exists(marker), $"po zabiciu w trakcie: aplikacja nadal ściszona ({GetVol(h1.Id):E1}), znacznik został");
            var r1 = AppSilencer.Recover(marker);
            Check(Math.Abs(GetVol(h1.Id) - 1) < 1e-4 && Math.Abs(GetVol(h2.Id) - 1) < 1e-4 && !File.Exists(marker), $"start programu przywraca: {r1}");

            // ---------- 4b) pasek: wskaźniki i przełącznik (pasek samego dźwięku poza ekranem) ----------
            {
                SoundBar.TestOffscreen = true;
                var wav2 = Path.Combine(dir, "pasek.wav");
                var appRec = AudioRecorder.FromCapture(new ProcessLoopbackCapture("NagrywarkaTestTon") { TestPid = h1.Id }, wav2, "test", AudioTracks.System, "NagrywarkaTestTon");
                appRec.Start();
                var clock = Stopwatch.StartNew();
                var bar = new SoundBar(() => clock.Elapsed, "test");
                var panel = new AudioPanel(new[] { appRec }, false, true);
                bar.AttachAudio(panel);
                bar.Show();
                await Task.Delay(3800);
                var st = panel.TestStates.ToList();
                L("     pasek: " + string.Join("; ", st.Select(x => $"{x.Label} – {x.State}")));
                Check(st.Count == 1 && st[0].State == "cisza", "bardzo cichy dźwięk (−90 dBFS): szara „cisza”, bez alarmu");
                Check(panel.TestQuietButton is { IsEnabled: true }, $"przełącznik dostępny dla jednej aplikacji: {panel.TestQuietButton?.ToolTip}");
                bool on = panel.TestToggleQuiet();
                await Task.Delay(500);
                Check(on && AppSilencer.Near(GetVol(h1.Id), AppSilencer.Factor) && AppSilencer.Near(GetVol(h2.Id), AppSilencer.Factor) && bar.NoteText?.Contains("Powtórka") == true,
                    $"kliknięcie: aplikacja ściszona ({GetVol(h1.Id):E1}), napis: „{bar.NoteText}”");
                panel.TestToggleQuiet();
                await Task.Delay(300);
                Check(Math.Abs(GetVol(h1.Id) - 1) < 1e-4 && Math.Abs(GetVol(h2.Id) - 1) < 1e-4 && bar.NoteText == null, "drugie kliknięcie: głośność wróciła, napis zniknął");
                panel.TestToggleQuiet();
                await Task.Delay(300);
                panel.Dispose(); // Stop w trakcie „bez odsłuchu”
                Check(Math.Abs(GetVol(h1.Id) - 1) < 1e-4, "zatrzymanie nagrania w trakcie „bez odsłuchu”: głośność wraca");
                // cały komputer: przełącznik wyłączony z wyjaśnieniem
                var sysRec = AudioRecorder.FromCapture(new ProcessLoopbackCapture("NagrywarkaTestTon") { TestPid = h1.Id }, Path.Combine(dir, "pasek2.wav"), "test", AudioTracks.System);
                var p2 = new AudioPanel(new[] { sysRec }, false, false);
                Check(p2.TestQuietButton is { IsEnabled: false } && p2.TestQuietButton.ToolTip?.ToString()?.Contains("Cały komputer") == true, $"cały komputer: przełącznik wyłączony – {p2.TestQuietButton?.ToolTip}");
                var p3 = new AudioPanel(Array.Empty<AudioRecorder>(), true, false);
                Check(p3.TestStates.Single().State == "wył.", "dźwięk wyłączony: przekreślony głośnik");
                bar.Close();
                await appRec.StopAsync(); appRec.Dispose(); sysRec.Dispose();
            }

            // ---------- 5) awaria, a aplikacja zamknięta przed przywróceniem → przy jej następnym uruchomieniu ----------
            killer = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--test-pomocnik-wycisz {h1.Id} \"{marker}\"") { UseShellExecute = false })!;
            helpers.Add(killer);
            sw3.Restart();
            while (!File.Exists(marker + ".gotowe") && sw3.ElapsedMilliseconds < 8000) await Task.Delay(100);
            await Task.Delay(300);
            killer.Kill(); killer.WaitForExit(3000);
            try { File.Delete(marker + ".gotowe"); } catch { }
            var closeRec = AudioRecorder.FromCapture(new ProcessLoopbackCapture("NagrywarkaTestTon"), Path.Combine(dir, "zamkniete.wav"), "test", AudioTracks.System, "NagrywarkaTestTon");
            closeRec.Start();
            await Task.Delay(800);
            foreach (var p in new[] { h2, h1 }) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            await Task.Delay(2500);
            var cs = closeRec.Meter.Read();
            Check(cs.State == AudioMeter.State.Failed, $"aplikacja zamknięta w trakcie: wskaźnik „nie nagrywa” ({cs.Why})");
            await closeRec.StopAsync(); closeRec.Dispose();
            await Task.Delay(800);
            var r2 = AppSilencer.Recover(marker);
            L($"     aplikacja zamknięta: {r2}");
            Check(File.Exists(marker), "aplikacja nie działa – wpis czeka w znaczniku");
            try { File.Delete(trigger); } catch { }
            var h3 = Helper(-90, 60);
            await Task.Delay(1500);
            float startVol = GetVol(h3.Id);
            L($"     ponownie uruchomiona aplikacja startuje z głośnością {startVol:E2} ({(AppSilencer.Near(startVol, AppSilencer.Factor) ? "Windows ją zapamiętał" : "Windows jej nie zapamiętał")})");
            var r3 = AppSilencer.Recover(marker); // to samo robi obserwator w tle co kilka sekund
            Check(Math.Abs(GetVol(h3.Id) - 1) < 1e-4 && !File.Exists(marker), $"po ponownym uruchomieniu aplikacji głośność wraca: {r3}");
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            try { cap?.StopRecording(); cap?.Dispose(); } catch { }
            foreach (var p in helpers) try { if (!p.HasExited) p.Kill(); } catch { }
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }

    /// <summary>Czystość tonu 1 kHz: moc tonu / moc reszty (dopasowanie sinus+cosinus), dB.</summary>
    private static double ToneSnr(float[] x)
    {
        if (x.Length < 4800) return 0;
        double w = 2 * Math.PI * 1000 / 48000, sc = 0, cc = 0, ss = 0, ys = 0, yc = 0;
        for (int n = 0; n < x.Length; n++) { double s = Math.Sin(w * n), c = Math.Cos(w * n); ss += s * s; cc += c * c; sc += s * c; ys += x[n] * s; yc += x[n] * c; }
        double det = ss * cc - sc * sc, a = (ys * cc - yc * sc) / det, bb = (yc * ss - ys * sc) / det;
        double pt = 0, pr = 0;
        for (int n = 0; n < x.Length; n++) { double t = a * Math.Sin(w * n) + bb * Math.Cos(w * n); pt += t * t; pr += (x[n] - t) * (x[n] - t); }
        return 10 * Math.Log10(pt / Math.Max(pr, 1e-30));
    }

    private static void AnalyseRecording(string wav, double baseRms, double fs, double tOn, double tNew, double tOff, Action<string> L, Action<bool, string> Check, int fallbacks)
    {
        float[] x;
        using (var r = new WaveFileReader(wav))
        {
            var all = new List<float>();
            var buf = new byte[r.WaveFormat.AverageBytesPerSecond];
            int n;
            while ((n = r.Read(buf, 0, buf.Length)) > 0) for (int k = 0; k + 8 <= n; k += 8) all.Add(BitConverter.ToSingle(buf, k));
            x = all.ToArray();
        }
        double Rms(int from, int len) { double s = 0; int c = 0; for (int k = Math.Max(0, from); k < Math.Min(x.Length, from + len); k++) { s += (double)x[k] * x[k]; c++; } return c == 0 ? 0 : Math.Sqrt(s / c); }
        int At(double t) => (int)(t * 48000);
        double peak = x.Max(v => Math.Abs(v));
        double basePeak = baseRms * Math.Sqrt(2);
        // ściszony fragment (po ustaleniu się) – poziom jak bez ściszenia
        double quiet = Rms(At(tOn + 0.6), At(0.8));
        double dbDiff = 20 * Math.Log10(quiet / baseRms);
        L($"     nagranie: poziom przed {20 * Math.Log10(Rms(At(0.2), At(0.6)) / baseRms):+0.0;-0.0} dB, po ściszeniu i wzmocnieniu {dbDiff:+0.0;-0.0} dB, szczyt {20 * Math.Log10(peak / basePeak):+0.0;-0.0} dB względem tonu, awaryjnych zmniejszeń wzmocnienia {fallbacks}");
        Check(Math.Abs(dbDiff) < 0.5, $"bez odsłuchu nagranie ma ten sam poziom co zwykle ({dbDiff:+0.00;-0.00} dB)");
        Check(peak <= fs * 1.0001, "żadna próbka ponad pełną skalę (bez „wystrzału”)");
        // przerwy przy przełączeniu (krótki spadek poziomu): ile ms poniżej −20 dB wokół włączenia / wyłączenia
        int Dip(double t) { int c = 0; for (int k = At(t - 0.05); k < At(t + 1.0); k += 48) if (Rms(k, 48) < baseRms * 0.1) c++; return c; }
        int dOn = Dip(tOn), dOff = Dip(tOff);
        L($"     przy włączeniu przerwa {dOn} ms, przy wyłączeniu {dOff} ms (dane w drodze sprzed zmiany głośności)");
        Check(dOn < 600 && dOff < 300, "przerwy przy przełączaniu krótkie");
        // nowa sesja w trakcie: nic głośniej niż oba tony razem
        double maxNew = 0; for (int k = At(tNew); k < At(tNew + 1.5); k += 480) maxNew = Math.Max(maxNew, Rms(k, 480));
        L($"     nowa sesja w trakcie: największy poziom 10 ms {20 * Math.Log10(maxNew / baseRms):+0.0;-0.0} dB względem pierwszego tonu (drugi ton −6 dB)");
        Check(maxNew < baseRms * 2.0, "nowa sesja w trakcie bez wystrzału");
    }

    private static void GainSimulation(Action<string> L, Action<bool, string> Check)
    {
        // symulacja: ton o amplitudzie A; silnik zmienia głośność z opóźnieniem 30 ms; bufory po 10 ms
        const int rate = 48000, buf = 480; const double A = 0.5;
        var g = new SafeGain();
        double vol = 1, pendingVol = 1; int pendingAt = -1;
        double maxOut = 0, n0 = 0; var outLvl = new List<double>();
        for (int b = 0; b < 600; b++) // 6 s
        {
            int frame0 = b * buf;
            if (b == 100) { g.SetTarget(1 / AppSilencer.Factor); pendingVol = AppSilencer.Factor; pendingAt = frame0 + rate * 30 / 1000; }
            if (b == 300) { pendingVol = 1; pendingAt = frame0 + rate * 30 / 1000; g.SetTarget(1); }
            if (b == 400) { g.SetTarget(1 / AppSilencer.Factor); pendingVol = AppSilencer.Factor; pendingAt = frame0 + rate * 30 / 1000; }
            var x = new float[buf * 2];
            for (int f = 0; f < buf; f++)
            {
                if (pendingAt >= 0 && frame0 + f >= pendingAt) { vol = pendingVol; pendingAt = -1; }
                double extra = b >= 500 && b < 510 ? A * Math.Sin(2 * Math.PI * 440 * (frame0 + f) / rate) : 0; // nieściszona nowa sesja 100 ms
                float s = (float)(A * vol * Math.Sin(2 * Math.PI * 1000 * (frame0 + f) / rate) + extra);
                x[2 * f] = x[2 * f + 1] = s;
            }
            g.Process(x, 2, rate);
            double m = x.Max(v => Math.Abs(v));
            maxOut = Math.Max(maxOut, m);
            outLvl.Add(m);
            n0++;
        }
        double steady = outLvl.Skip(200).Take(90).Average();
        L($"     symulacja wzmocnienia: szczyt {maxOut:0.000} (ton {A}), w ściszeniu {steady:0.000}, awaryjnych zmniejszeń {g.Fallbacks}");
        Check(maxOut <= A * 2 + 1e-6 && maxOut <= 1, "symulacja: przy włączaniu, wyłączaniu i nowej nieściszonej sesji nic nie wystrzeliwuje");
        Check(Math.Abs(steady - A) < 0.01, "symulacja: po ustaleniu ten sam poziom co bez ściszenia");
        int dip = outLvl.Skip(100).Take(60).Count(v => v < A * 0.1);
        L($"     symulacja: przerwa przy włączeniu {dip * 10} ms");
    }

    private static void MeterSimulation(Action<string> L, Action<bool, string> Check)
    {
        var m = new AudioMeter();
        m.Feed(0.5f);
        var a = m.Read();
        Check(a.State == AudioMeter.State.Playing && Math.Abs(a.Db - (-6.02)) < 0.1, $"wskaźnik: gra ({a.Db:0.0} dBFS)");
        m.Fail("aplikacja zamknięta");
        var c = m.Read();
        Check(c.State == AudioMeter.State.Failed && c.Why == "aplikacja zamknięta", "wskaźnik: „nie nagrywa”, gdy aplikacja zamknięta");
        m.Fail(null);
        m.Feed(0.5f);
        Check(m.Read().State == AudioMeter.State.Playing, "wskaźnik: znowu gra, gdy aplikacja wróciła");
    }
}
#endif
