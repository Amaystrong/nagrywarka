#if DEBUG
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using NAudio.Wave;

namespace Nagrywarka;

/// <summary>Sztuczne źródło dźwięku (ton) w czasie rzeczywistym – zamiast mikrofonu i dźwięku komputera w testach.</summary>
internal sealed class SyntheticWaveIn : IWaveIn
{
    private readonly double _hz;
    private volatile bool _stop;
    private Thread? _thread;
    private long _frames;
    public WaveFormat WaveFormat { get; set; }
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public SyntheticWaveIn(double hz, int channels = 2) { _hz = hz; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels); }
    /// <summary>Zamiast tonu: tyknięcie (10 ms) w każdej pełnej sekundzie zegara AudioHub – do sprawdzania synchronizacji.</summary>
    public bool Ticks { get; init; }

    public void StartRecording()
    {
        _thread = new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            double clock0 = AudioHub.Clock.Elapsed.TotalSeconds;
            int ch = WaveFormat.Channels;
            while (!_stop)
            {
                long due = (long)(sw.Elapsed.TotalSeconds * 48000);
                while (_frames < due && !_stop)
                {
                    int n = (int)Math.Min(due - _frames, 480);
                    var buf = new byte[n * ch * 4];
                    for (int i = 0; i < n; i++)
                    {
                        float v;
                        if (Ticks) { double t = clock0 + (_frames + i) / 48000.0; v = t - Math.Floor(t) < 0.01 ? 0.5f : 0f; }
                        else v = (float)(0.3 * Math.Sin(2 * Math.PI * _hz * (_frames + i) / 48000.0));
                        for (int c = 0; c < ch; c++) BitConverter.TryWriteBytes(buf.AsSpan((i * ch + c) * 4), v);
                    }
                    _frames += n;
                    DataAvailable?.Invoke(this, new WaveInEventArgs(buf, buf.Length));
                }
                Thread.Sleep(10);
            }
            RecordingStopped?.Invoke(this, new StoppedEventArgs());
        }) { IsBackground = true, Name = "test-ton" };
        _thread.Start();
    }

    public void StopRecording() => _stop = true;
    public void Dispose() => _stop = true;
}

/// <summary>
/// --test-dzwiek181 "folder" [pomiar] – 1.8.1: nagrywanie samego dźwięku i powtórka dźwięku na sztucznych tonach
/// (komputer = 440 Hz, mikrofon = 1000 Hz), w osobnym folderze danych testów; schowek tylko na niby.
/// „pomiar”: pamięć i procesor bufora powtórki dźwięku na prawdziwym przechwytywaniu WASAPI jednego procesu testowego,
/// który nic nie gra (bez dźwięku komputera i bez mikrofonu).
/// </summary>
public partial class App
{
    private bool RunSound181TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-dzwiek181", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        if (e.Args.Skip(i + 2).Any(a => a == "pomiar")) _ = Sound181MeasureAsync(e.Args[i + 1]);
        else _ = Sound181TestAsync(e.Args[i + 1]);
        return true;
    }

    private static T Priv<T>(object o, string name) =>
        (T)o.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(o)!;

    private async Task Sound181TestAsync(string dir)
    {
        var L = TestLog(dir, "test-dzwiek181.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        TestDryRun = new List<string>();
        AudioHub.TestSystemFactory = (clock, keep, app) => new AudioRing(new SyntheticWaveIn(app.Length == 0 ? 440 : 660), clock, keep);
        AudioHub.TestMicFactory = (clock, keep) => new AudioRing(new SyntheticWaveIn(1000, 1), clock, keep) { Kind = AudioTracks.Mic };
        Nagrywarka.MainWindow.TestSystemRecorder = p => AudioRecorder.FromCapture(new SyntheticWaveIn(440), p, "test: komputer", AudioTracks.System);
        Nagrywarka.MainWindow.TestMicRecorder = p => AudioRecorder.FromCapture(new SyntheticWaveIn(1000, 1), p, "test: mikrofon", AudioTracks.Mic);
        SoundBar.TestOffscreen = true;
        try
        {
            Check(RecentFiles.Root.StartsWith(TestDataRoot!, StringComparison.OrdinalIgnoreCase), $"ostatnie nagrania w folderze testów: {RecentFiles.Root}");

            // --- 1. ustawienia domyślne ---
            var d = new AppSettings();
            Check(!d.SoundReplayEnabled && d.SoundReplaySeconds == 60 && d.SoundReplayHotkeyLabel == "Ctrl+Win+A",
                $"domyślnie: powtórka dźwięku wyłączona, 60 s, skrót {d.SoundReplayHotkeyLabel}");
            var bak = File.Exists(AppSettings.FilePath) ? File.ReadAllText(AppSettings.FilePath) : null;
            File.WriteAllText(AppSettings.FilePath, "{\"SoundReplaySeconds\": 45}");
            Check(AppSettings.Load().SoundReplaySeconds == 60, "zła długość w settings.json (45) → 60");
            if (bak != null) File.WriteAllText(AppSettings.FilePath, bak); else File.Delete(AppSettings.FilePath);

            // --- 2. plan: bitrate / części ---
            var s = new AppSettings();
            var disc = s.Window(TargetPlatform.Discord)!;
            var mess = s.Window(TargetPlatform.Messenger)!;
            foreach (var (sec, w, name) in new[] { (60.0, disc, "Discord"), (840.0, disc, "Discord"), (1200.0, disc, "Discord"), (1680.0, disc, "Discord"),
                (2100.0, disc, "Discord"), (5400.0, disc, "Discord"), (2100.0, mess, "Messenger"), (5400.0, mess, "Messenger") })
            {
                var (parts, kbps) = SoundExport.Plan(sec, w);
                double partBytes = kbps * 1000.0 / 8 * sec / parts;
                Check(kbps >= SoundExport.MinKbps && kbps <= 192 && partBytes < w.Target, $"plan {name} {SoundExport.Length(sec)}: {parts} cz. × {kbps} kb/s (≈{partBytes / 1e6:0.00} MB / część)");
            }
            Check(SoundExport.Plan(5400, null) == (1, 192), "bez limitu: zawsze 1 plik 192 kb/s");

            // --- 3. prawdziwe kodowanie długich nagrań (sztuczna muzyka: ton + szum) ---
            var longWav = Path.Combine(dir, "dlugi_90min.wav");
            if (!File.Exists(longWav))
                await Ff("-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=5400", "-f", "lavfi", "-i", "anoisesrc=c=pink:r=48000:a=0.08:d=5400",
                    "-filter_complex", "[0:a][1:a]amix=inputs=2:normalize=0[a]", "-map", "[a]", "-ac", "1", "-c:a", "pcm_s16le", longWav);
            foreach (var (sec, target) in new[] { (60.0, TargetPlatform.Discord), (1200.0, TargetPlatform.Discord), (2100.0, TargetPlatform.Discord),
                (5400.0, TargetPlatform.Messenger), (1200.0, TargetPlatform.NoLimit), (600.0, TargetPlatform.Gif) })
            {
                var st = new AppSettings { Target = target };
                var sw = Stopwatch.StartNew();
                var r = await SoundExport.ToMp3Async(new[] { (longWav, 0.0) }, sec, st, "Dzwiek", DateTime.Now);
                var w = SoundExport.WindowFor(st);
                var sizes = r.Files.Select(f => new FileInfo(f).Length).ToList();
                double total = 0;
                foreach (var f in r.Files) total += await FFmpeg.GetDurationAsync(f);
                Check(Math.Abs(total - sec) < 0.3 && (w == null || sizes.All(z => z <= w.Safe)) && r.Files.All(f => f.EndsWith(".mp3")),
                    $"MP3 {target} {SoundExport.Length(sec)}: {r.Files.Count} plik(i), {r.Kbps} kb/s, {string.Join(" + ", sizes.Select(z => (z / 1e6).ToString("0.00")))} MB" +
                    $"{(w != null ? $" (limit {w.Safe / 1e6:0.00})" : "")}, razem {total:0.00} s, {sw.Elapsed.TotalSeconds:0.0} s kodowania");
                if (r.Files.Count > 1) Check(r.Files.Select(Path.GetFileName).SequenceEqual(r.Files.Select((f, k) => Path.GetFileName(r.Files[0]).Replace("_cz1", $"_cz{k + 1}"))), $"nazwy części: {string.Join(", ", r.Files.Select(Path.GetFileName))}");
            }
            File.Delete(longWav);
            var probe = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!.Replace("ffmpeg.exe", "ffprobe.exe"), new[] { "-v", "error", "-show_entries", "stream=codec_name,channels,sample_rate,bit_rate", "-of", "csv=p=0", RecentFiles.Latest!.Files[0] });
            Check(probe.StdOut.Trim().StartsWith("mp3,48000,2"), $"format: {probe.StdOut.Trim()} (MP3 48 kHz stereo)");

            // --- 4. wspólny bufor ---
            var l1 = AudioHub.AcquireSystem("", 36, "test-obraz");
            var l2 = AudioHub.AcquireSystem("", 66, "test-dzwiek");
            Check(AudioHub.OpenCount == 1 && ReferenceEquals(l1.Ring, l2.Ring) && Math.Abs(l1.Ring.Keep - 66) < 0.01, $"dwóch korzystających → 1 przechwytywanie, trzyma {l1.Ring.Keep} s");
            l2.Dispose();
            Check(AudioHub.OpenCount == 1 && Math.Abs(l1.Ring.Keep - 36) < 0.01, $"jeden przestał → zostaje, trzyma {l1.Ring.Keep} s");
            l1.Dispose();
            Check(AudioHub.OpenCount == 0, "nikt nie korzysta → zamknięte");

            // --- 4b. pierścień: zawijanie tablicy, zmiana długości, ciągłość tonu (bez trzasków na granicach kawałków) ---
            {
                var ring = new AudioRing(new SyntheticWaveIn(440), AudioHub.Clock, 2);
                ring.Start();
                await Task.Delay(9000); // tablica na 2 + 4 s – zawija się
                long cap = ring.Capacity;
                async Task<(double Dur, double Worst)> Cont(string name, double sec)
                {
                    var wav = Path.Combine(dir, name);
                    double t1 = AudioHub.Clock.Elapsed.TotalSeconds;
                    if (!ring.Export(wav, t1 - sec, t1)) return (0, double.NaN);
                    using var rd = new WaveFileReader(wav);
                    var bytes = new byte[rd.Length];
                    rd.ReadExactly(bytes);
                    int ch = rd.WaveFormat.Channels;
                    int n = bytes.Length / 2 / ch;
                    double c2 = 2 * Math.Cos(2 * Math.PI * 440 / 48000), worst = 0;
                    short S(int i) => BitConverter.ToInt16(bytes, i * 2 * ch);
                    int last = n - 1;
                    while (last > 0 && S(last) == 0 && S(last - 1) == 0) last--; // końcówka: ostatnie ms przed „teraz” jeszcze nie przyszły
                    if ((n - 1 - last) > 48000 * 0.03) return (rd.TotalTime.TotalSeconds, 1e9);
                    int firstNz = 0;
                    while (firstNz < last && S(firstNz) == 0 && S(firstNz + 1) == 0) firstNz++; // początek okna sprzed najstarszego kawałka
                    for (int i = firstNz + 1; i + 1 < last; i++) worst = Math.Max(worst, Math.Abs(S(i + 1) - c2 * S(i) + S(i - 1)));
                    return (rd.TotalTime.TotalSeconds, worst);
                }
                var (d1, w1) = await Cont("pierscien1.wav", 2);
                Check(Math.Abs(d1 - 2) < 0.01 && w1 < 40 && cap == (long)Math.Ceiling(6.0 * 192000 / 4) * 4,
                    $"pierścień po zawinięciu: {d1:0.000} s, największy skok {w1:0} (ciągły ton < 40), tablica {cap / 1e6:0.00} MB");
                ring.SetKeep(8);
                var (d2, w2) = await Cont("pierscien2.wav", 2);
                Check(Math.Abs(d2 - 2) < 0.01 && w2 < 40 && ring.Capacity > cap, $"po wydłużeniu bufora dane zostają: {d2:0.000} s, skok {w2:0}");
                await Task.Delay(6000);
                var (d3, w3) = await Cont("pierscien3.wav", 8);
                Check(Math.Abs(d3 - 8) < 0.01 && w3 < 40, $"8 s po wydłużeniu: {d3:0.000} s, skok {w3:0}");
                ring.SetKeep(1);
                var (d4, w4) = await Cont("pierscien4.wav", 1);
                Check(Math.Abs(d4 - 1) < 0.01 && w4 < 40 && ring.Capacity < cap, $"po skróceniu: {d4:0.000} s, skok {w4:0}, tablica {ring.Capacity / 1e6:0.00} MB");
                ring.Dispose();
                Check(!ring.Export(Path.Combine(dir, "pierscien5.wav"), 0, 1) && ring.Capacity == 0, "po wyłączeniu bufor pusty (pamięć oddana)");
            }

            // --- 4c. czas w buforze = zegar programu (synchronizacja z obrazem powtórki, dwa źródła względem siebie) ---
            {
                var ra = new AudioRing(new SyntheticWaveIn(0, 2) { Ticks = true }, AudioHub.Clock, 20);
                var rb = new AudioRing(new SyntheticWaveIn(0, 1) { Ticks = true }, AudioHub.Clock, 20) { Kind = AudioTracks.Mic };
                ra.Start(); await Task.Delay(300); rb.Start();
                await Task.Delay(8000);
                double t1 = Math.Floor(AudioHub.Clock.Elapsed.TotalSeconds) - 0.5, t0 = t1 - 6;
                var errs = new List<double>();
                foreach (var (r, nm) in new[] { (ra, "tyk_a.wav"), (rb, "tyk_b.wav") })
                {
                    var wav = Path.Combine(dir, nm);
                    r.Export(wav, t0, t1);
                    using var rd = new WaveFileReader(wav);
                    var pcm = new byte[rd.Length]; rd.ReadExactly(pcm);
                    int ch = rd.WaveFormat.Channels;
                    int n = pcm.Length / 2 / ch;
                    for (int i = 1; i < n; i++)
                        if (BitConverter.ToInt16(pcm, i * 2 * ch) > 8000 && BitConverter.ToInt16(pcm, (i - 1) * 2 * ch) < 8000)
                        {
                            double at = t0 + i / 48000.0; // czas zegara wg bufora
                            errs.Add((at - Math.Round(at)) * 1000);
                        }
                    r.Dispose();
                }
                Check(errs.Count == 12 && errs.All(e => Math.Abs(e) < 20), $"tyknięcia na pełnych sekundach zegara: {errs.Count}, błąd {errs.Min():0.0}…{errs.Max():0.0} ms (< 20 ms)");
            }

            // --- 5. okno główne poza ekranem: powtórka dźwięku ---
            var main = _main!;
            var ms = Priv<AppSettings>(main, "_settings");
            ms.ReplayEnabled = false; ms.SoundReplayEnabled = false; ms.RecordSystemAudio = true; ms.RecordMicrophone = false; ms.SystemAudioApp = "";
            ms.AutoSaveCopy = false; ms.Target = TargetPlatform.Discord;
            main.ShowActivated = false; main.WindowStartupLocation = WindowStartupLocation.Manual; main.Left = -30000; main.Top = -30000;
            main.Show();
            await Task.Delay(1500);
            T F<T>(string n) where T : class => (T)main.FindName(n);
            var srBox = F<CheckBox>("SoundReplayBox");
            var status = F<TextBlock>("SoundReplayStatusText");
            Check(srBox.IsChecked == false && status.Text.StartsWith("Wyłączona"), $"stan w oknie: „{status.Text}”");
            L($"     klik „Trzymaj w pamięci…”: {RoutedClick(srBox)}");
            Check(ms.SoundReplayEnabled && main.SoundReplayBuffer?.Running == true && AudioHub.OpenCount == 1 && status.Text.StartsWith("Aktywna (cały komputer): Ctrl+Win+A zapisuje ostatnią minutę"),
                $"włączona: „{status.Text.Split('\n')[0]}”");
            Check(_traySoundReplay == "Ctrl+Win+A (1 min)", $"zasobnik: „Zapisz powtórkę dźwięku – {_traySoundReplay}”");
            // powtórka obrazu korzysta z tego samego bufora dźwięku komputera
            var vr = ReplayBuffer.AudioFor(ms, 36);
            Check(vr.Count == 1 && AudioHub.OpenCount == 1 && ReferenceEquals(vr[0].Ring, main.SoundReplayBuffer!.TestRing), "powtórka obrazu + dźwięku → jedno przechwytywanie dźwięku komputera");
            ms.RecordMicrophone = true;
            var vr2 = ReplayBuffer.AudioFor(ms, 36);
            Check(vr2.Count == 2 && AudioHub.OpenCount == 1 && vr2[1].Kind == AudioTracks.Mic, "z mikrofonem: mikrofon osobno, komputer dalej wspólny (powtórka dźwięku bez mikrofonu)");
            foreach (var h in vr.Concat(vr2)) h.Dispose();
            ms.RecordMicrophone = false;
            Check(AudioHub.OpenCount == 1 && main.SoundReplayBuffer!.Running, "powtórka obrazu wyłączona → powtórka dźwięku działa dalej");

            await Task.Delay(3000);
            int before = RecentFiles.All().Count;
            L($"     klik „Zapisz teraz”: {RoutedClick(F<Button>("SoundReplaySaveButton"))}");
            for (int k = 0; k < 100 && (main.LastSound == null); k++) await Task.Delay(100);
            var r1 = main.LastSound;
            Check(r1 != null && r1.Files.Count == 1 && r1.Seconds is > 3 and < 6 && Path.GetFileName(r1.Files[0]).StartsWith("Dzwiek_" + DateTime.Now.ToString("yyyy-MM-dd")),
                $"bufor krótszy niż minuta → zapisane to, co jest: {r1?.Seconds:0.00} s, {Path.GetFileName(r1?.Files[0] ?? "")}");
            double tone = await ToneDb(r1!.Files[0], 440), mic = await ToneDb(r1.Files[0], 1000);
            Check(tone > -20 && mic < tone - 15, $"w MP3 dźwięk komputera ({tone:0.0} dB), bez mikrofonu ({mic:0.0} dB)");
            Check(TestDryRun.Contains("kopiuj") && RecentFiles.All().Count == Math.Min(RecentFiles.Keep, before + 1) && RecentFiles.Latest!.IsAudio, "skopiowane do schowka (na niby), wpis w „Ostatnich nagraniach” jako dźwięk");
            var row = F<StackPanel>("RecentPanel").Children.OfType<DockPanel>().First();
            var icon = row.Children.OfType<TextBlock>().FirstOrDefault();
            Check(icon?.Text == "\uE8D6" && row.Children.OfType<Button>().Count() == 4, "w oknie: ikona dźwięku i te same 4 przyciski (kopiuj, folder, zapisz jako, link)");

            // 30 s: dokładna długość po zapełnieniu bufora
            var lenBox = F<ComboBox>("SoundReplayLengthBox");
            lenBox.SelectedIndex = 0;
            Check(ms.SoundReplaySeconds == 30 && AudioHub.OpenCount == 1 && Math.Abs(main.SoundReplayBuffer!.TestRing!.Keep - 32) < 0.01,
                "zmiana na 30 s – bez nowego przechwytywania (bufor zostaje)");
            await Task.Delay(33000);
            long bytes = main.SoundReplayBuffer!.TestRing!.BufferedBytes;
            Check(bytes <= 33 * 192000 && bytes >= 31 * 192000, $"w pamięci {bytes / 1e6:0.0} MB (32 s × 192 kB/s)");
            var r0 = main.LastSound;
            await main.SaveSoundReplayAsync();
            var r2 = main.LastSound!;
            double dur2 = await FFmpeg.GetDurationAsync(r2.Files[0]);
            Check(r2 != r0 && Math.Abs(r2.Seconds - 30) < 0.01 && Math.Abs(dur2 - 30) < 0.15, $"pełny bufor → dokładnie 30 s (MP3 {dur2:0.000} s)");
            // druga aplikacja → nowe przechwytywanie
            ms.SystemAudioApp = "test-aplikacja";
            main.ApplySoundReplay();
            Check(AudioHub.OpenCount == 1 && status.Text.Contains("tylko test-aplikacja"), $"wybrana aplikacja: „{status.Text.Split('\n')[0]}”");
            ms.SystemAudioApp = "";
            main.ApplySoundReplay();
            L($"     klik „Trzymaj w pamięci…” (wył.): {RoutedClick(srBox)}");
            Check(!ms.SoundReplayEnabled && AudioHub.OpenCount == 0 && status.Text.StartsWith("Wyłączona") && _traySoundReplay == null
                && !F<Button>("SoundReplaySaveButton").IsEnabled, "wyłączona → bufor zwolniony, zasobnik bez pozycji, „Zapisz teraz” nieaktywne");
            var r3 = main.LastSound;
            await main.SaveSoundReplayAsync();
            Check(main.LastSound == r3, "skrót przy wyłączonej – nic nie zapisuje (komunikat)");

            // --- 6. nagrywanie samego dźwięku ---
            var sndBtn = F<Button>("SoundButton");
            async Task<SoundExport.Result?> RecordOnce(int ms_, bool keep, string label)
            {
                var prev = main.LastSound;
                L($"     klik „Nagraj dźwięk” ({label}): {RoutedClick(sndBtn)}");
                for (int k = 0; k < 50 && main.SoundBarWindow == null; k++) await Task.Delay(50);
                var bar = main.SoundBarWindow;
                Check(bar != null && main.SoundRecording && F<TextBlock>("SoundButtonText").Text == "Zatrzymaj dźwięk", $"{label}: pasek nagrywania, przycisk „Zatrzymaj dźwięk”");
                await Task.Delay(ms_);
                L($"     klik {(keep ? "Stop" : "🗑")} na pasku: {RoutedClick(keep ? bar!.TestStop : bar!.TestCancel)}");
                for (int k = 0; k < 150 && main.SoundRecording; k++) await Task.Delay(100);
                Check(!main.SoundRecording && main.SoundBarWindow == null && F<TextBlock>("SoundButtonText").Text == "Nagraj dźwięk", $"{label}: koniec, pasek zamknięty");
                return main.LastSound == prev ? null : main.LastSound;
            }
            ms.RecordSystemAudio = true; ms.RecordMicrophone = true;
            int sessionsBefore = Directory.Exists(TempFiles.SessionsDir) ? Directory.GetDirectories(TempFiles.SessionsDir).Length : 0;
            var a1 = await RecordOnce(5000, true, "komputer + mikrofon");
            double t440 = await ToneDb(a1!.Files[0], 440), t1000 = await ToneDb(a1.Files[0], 1000), da = await FFmpeg.GetDurationAsync(a1.Files[0]);
            Check(Math.Abs(da - 5) < 0.5 && t440 > -25 && t1000 > -25, $"MP3: {da:0.00} s, komputer {t440:0.0} dB, mikrofon {t1000:0.0} dB (zmiksowane)");
            Check((Directory.Exists(TempFiles.SessionsDir) ? Directory.GetDirectories(TempFiles.SessionsDir).Length : 0) == sessionsBefore, "pliki robocze (WAV) usunięte");
            var a2 = await RecordOnce(2000, false, "odrzucone");
            Check(a2 == null && RecentFiles.Latest!.Files[0] == a1.Files[0], "🗑 – nic nie zapisane");
            ms.RecordSystemAudio = false;
            var a3 = await RecordOnce(3000, true, "sam mikrofon");
            Check(await ToneDb(a3!.Files[0], 440) < -50 && await ToneDb(a3.Files[0], 1000) > -25, "sam mikrofon: tylko 1000 Hz");
            ms.RecordMicrophone = false;
            var a4 = await RecordOnce(2000, true, "nic nie zaznaczone");
            Check(await ToneDb(a4!.Files[0], 440) > -25, "bez zaznaczonych źródeł → dźwięk komputera");
            // zasobnik: ta sama funkcja start / stop
            ms.RecordSystemAudio = true;
            var prev5 = main.LastSound;
            main.ToggleSoundRecording();
            await Task.Delay(2500);
            main.ToggleSoundRecording();
            for (int k = 0; k < 100 && main.SoundRecording; k++) await Task.Delay(100);
            Check(main.LastSound != prev5 && main.LastSound!.Seconds is > 1.8 and < 3.2, $"zasobnik „Nagraj dźwięk” / „Zatrzymaj”: {main.LastSound.Seconds:0.00} s");
            // wyjście z programu w trakcie
            var prev6 = main.LastSound;
            main.ToggleSoundRecording();
            await Task.Delay(1500);
            await main.StopSoundForExitAsync();
            Check(!main.SoundRecording && main.LastSound == prev6, "wyjście w trakcie → zatrzymane bez zapisu");

            // --- 7. skróty: trzy w Nagrywarce, bez powtórzeń ---
            var isApp = typeof(MainWindow).GetMethod("IsAppHotkey", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            string? Owner(uint m, uint vk, string box) => (string?)isApp.Invoke(main, new object[] { m, vk, main.FindName(box) });
            L($"     skróty w ustawieniach testu: {ms.HotkeyLabel}, {ms.ReplayHotkeyLabel}, {ms.SoundReplayHotkeyLabel}; " +
              $"A/Hotkey={Owner(2 | 8, 0x41, "HotkeyBox")}, R/Sound={Owner(2 | 8, 0x52, "SoundReplayHotkeyBox")}, ShiftR/Sound={Owner(2 | 4, 0x52, "SoundReplayHotkeyBox")}, A/Sound={Owner(2 | 8, 0x41, "SoundReplayHotkeyBox")}");
            ms.ReplayHotkeyModifiers = 2 | 8; ms.ReplayHotkeyKey = 0x52; ms.HotkeyModifiers = 2 | 4; ms.HotkeyKey = 0x52; ms.SoundReplayHotkeyModifiers = 2 | 8; ms.SoundReplayHotkeyKey = 0x41;
            Check(Owner(2 | 8, 0x41, "HotkeyBox") == "powtórki dźwięku" && Owner(2 | 8, 0x52, "SoundReplayHotkeyBox") == "powtórki"
                && Owner(2 | 4, 0x52, "SoundReplayHotkeyBox") == "nagrywania" && Owner(2 | 8, 0x41, "SoundReplayHotkeyBox") == null,
                "konflikty skrótów wykrywane między nagrywaniem, powtórką i powtórką dźwięku");
            Check(Native.RegisterHotKey(IntPtr.Zero, 0x7771, 2 | 8 | Native.MOD_NOREPEAT, 0x41) && Native.UnregisterHotKey(IntPtr.Zero, 0x7771), "Ctrl+Win+A wolny w tym Windows (zarejestrowany i zwolniony na próbę)");
        }
        catch (Exception ex) { bad++; L("BŁĄD wyjątek: " + ex); }
        L($"koniec: {ok} OK, {bad} błędów");
        _tray?.Dispose();
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    /// <summary>Pamięć i procesor powtórki dźwięku: prawdziwe przechwytywanie WASAPI procesu testowego (ping), który nic nie gra.</summary>
    private async Task Sound181MeasureAsync(string dir)
    {
        var L = TestLog(dir, "pomiar-dzwiek181.txt");
        var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 900 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            await Task.Delay(1000);
            var me = Process.GetCurrentProcess();
            (double Cpu, long Priv) Snap() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); me.Refresh(); return (me.TotalProcessorTime.TotalSeconds, me.PrivateMemorySize64); }
            async Task<(double CpuPct, long Priv)> Idle(int sec)
            {
                var a = Snap(); var sw = Stopwatch.StartNew();
                await Task.Delay(sec * 1000);
                var b = Snap();
                return ((b.Cpu - a.Cpu) / sw.Elapsed.TotalSeconds * 100, b.Priv);
            }
            var base0 = await Idle(30);
            L($"bez powtórki dźwięku: procesor {base0.CpuPct:0.00} % jednego rdzenia, pamięć prywatna {base0.Priv / 1e6:0.0} MB");
            var s = new AppSettings { SoundReplayEnabled = true, SystemAudioApp = "PING" };
            foreach (int n in new[] { 60, 300 })
            {
                s.SoundReplaySeconds = n;
                using var sr = new SoundReplay(s);
                sr.Apply();
                await Task.Delay((n + 5) * 1000); // bufor pełny
                var m = await Idle(60);
                long buf = sr.TestRing!.BufferedBytes;
                L($"powtórka dźwięku {n} s (pełna): procesor {m.CpuPct:0.00} % jednego rdzenia ({m.CpuPct / Environment.ProcessorCount:0.000} % całego), " +
                  $"pamięć prywatna {m.Priv / 1e6:0.0} MB (+{(m.Priv - base0.Priv) / 1e6:0.0} MB), dane w buforze {buf / 1e6:0.0} MB, format {sr.TestRing.Format}");
                var sw = Stopwatch.StartNew();
                var r = await sr.SaveAsync();
                L($"   zapis {r.Seconds:0.0} s → MP3 {new FileInfo(r.Files[0]).Length / 1e6:0.00} MB w {sw.Elapsed.TotalSeconds:0.00} s");
            }
            await Task.Delay(2000);
            var after = Snap();
            L($"po wyłączeniu: pamięć prywatna {after.Priv / 1e6:0.0} MB, otwarte przechwytywania {AudioHub.OpenCount}");
        }
        catch (Exception ex) { L("BŁĄD " + ex); }
        try { p.Kill(true); } catch { }
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
