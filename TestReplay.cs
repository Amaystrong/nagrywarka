using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Nagrywarka;

/// <summary>
/// --test-powtorka "folder" – automatyczny test powtórki:
/// mały kwadrat w rogu ekranu miga na biało razem z krótkim piknięciem co ~2,3 s, po ~40 s test naciska skrót powtórki
/// (prawdziwe klawisze), czeka na plik i sprawdza: długość = N s (±0,5 s), dźwięk zgrany z obrazem (błysk ↔ pik).
/// Mierzy też użycie procesora przez FFmpeg i zapis na dysk.
/// </summary>
public partial class App
{
    private async Task TestReplayAsync(string dir, bool useKeys = true)
    {
        Directory.CreateDirectory(dir);
        var logFile = Path.Combine(dir, "test-powtorka.txt");
        File.WriteAllText(logFile, "");
        void L(string s) { var line = $"{DateTime.Now:HH:mm:ss.fff} {s}"; File.AppendAllText(logFile, line + Environment.NewLine); }
        Window? flash = null;
        WasapiOut? output = null;
        try
        {
            var main = _main!;
            var settings = main.Settings;
            L($"ustawienia: powtórka={settings.ReplayEnabled}, {settings.ReplaySeconds} s, skrót {settings.ReplayHotkeyLabel}, system={settings.RecordSystemAudio}, mikrofon={settings.RecordMicrophone}");
            for (int i = 0; i < 100 && main.Replay?.Running != true; i++) await Task.Delay(100);
            if (!settings.RecordSystemAudio)
            {
                settings.RecordSystemAudio = true; // tylko w pamięci, na czas testu (sprawdzenie zgrania dźwięku)
                L("dźwięk systemowy włączony na czas testu – restart bufora");
                await main.ApplyReplayAsync();
            }
            if (main.Replay?.Running != true) { L("BŁĄD: powtórka nie wystartowała – " + main.Replay?.Status); return; }
            L("bufor: " + main.Replay.Status);

            // migający kwadrat (nie aktywuje się, zawsze na wierzchu)
            var wa = SystemParameters.WorkArea;
            flash = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
                Topmost = true, Width = 120, Height = 120, Left = wa.Left + 20, Top = wa.Top + 20, Background = Brushes.Black,
            };
            flash.Show();
            var dpi = VisualTreeHelper.GetDpi(flash);
            int cx = (int)((wa.Left + 80) * dpi.DpiScaleX), cy = (int)((wa.Top + 80) * dpi.DpiScaleY);

            // piknięcia: ciągły strumień (stałe opóźnienie), sinus 1 kHz przez 120 ms po wyzwoleniu
            var beep = new BeepProvider(48000);
            output = new WasapiOut(AudioClientShareMode.Shared, true, 40);
            output.Init(beep);
            output.Play();

            // CPU FFmpeg + zapis na dysk w trakcie
            var ff = Process.GetProcessesByName("ffmpeg").Where(p => { try { return p.StartTime > DateTime.Now.AddMinutes(-2); } catch { return false; } }).ToList();
            var cpu0 = ff.Sum(p => { try { return p.TotalProcessorTime.TotalSeconds; } catch { return 0; } });
            var sw0 = Stopwatch.StartNew();

            var ticks = new List<double>();
            for (int i = 0; i < 17; i++)
            {
                await Task.Delay(2300);
                flash.Background = Brushes.White;
                beep.Trigger();
                ticks.Add(sw0.Elapsed.TotalSeconds);
                await Task.Delay(150);
                flash.Background = Brushes.Black;
            }
            await Task.Delay(1500);

            var cpu1 = ff.Sum(p => { try { p.Refresh(); return p.TotalProcessorTime.TotalSeconds; } catch { return 0; } });
            double secs = sw0.Elapsed.TotalSeconds;
            L($"FFmpeg (powtórka): procesor {100 * (cpu1 - cpu0) / secs / Environment.ProcessorCount:0.0}% całego CPU ({100 * (cpu1 - cpu0) / secs:0}% jednego rdzenia), procesów {ff.Count}");
            var segs = new DirectoryInfo(ReplayBuffer.Dir).GetFiles("seg_*.ts");
            long bytes = segs.Sum(f => f.Length);
            L($"dysk: {segs.Length} segmentów, razem {bytes / 1e6:0.0} MB (pierścień – stała wielkość), ok. {bytes / 1e6 / (segs.Length * 2.0):0.00} MB/s zapisu");
            long mem = Process.GetCurrentProcess().WorkingSet64;
            L($"pamięć Nagrywarki: {mem / 1e6:0} MB");

            // skrót powtórki – prawdziwe klawisze
            uint mods = settings.ReplayHotkeyModifiers;
            byte vk = (byte)settings.ReplayHotkeyKey;
            var before = Directory.Exists(TempFiles.SessionsDir) ? Directory.GetDirectories(TempFiles.SessionsDir).ToHashSet() : new HashSet<string>();
            var pressed = Stopwatch.StartNew();
            void Down(byte k) => ScreenGrab.keybd_event(k, 0, k == 0x5B ? 1u : 0u, IntPtr.Zero);
            void Up(byte k) => ScreenGrab.keybd_event(k, 0, (k == 0x5B ? 1u : 0u) | 2, IntPtr.Zero);
            var modKeys = new List<byte>();
            if ((mods & 2) != 0) modKeys.Add(0x11);
            if ((mods & 1) != 0) modKeys.Add(0x12);
            if ((mods & 4) != 0) modKeys.Add(0x10);
            if ((mods & 8) != 0) modKeys.Add(0x5B);
            if (useKeys)
            {
                foreach (var k in modKeys) Down(k);
                Down(vk); await Task.Delay(40); Up(vk);
                foreach (var k in Enumerable.Reverse(modKeys)) Up(k);
                L($"naciśnięto {settings.ReplayHotkeyLabel}");
            }
            else { _ = main.SaveReplayAsync(); L("zapis powtórki (bez klawiszy)"); }

            string? file = null;
            for (int i = 0; i < 300 && file == null; i++)
            {
                await Task.Delay(100);
                if (!Directory.Exists(TempFiles.SessionsDir)) continue;
                foreach (var d in Directory.GetDirectories(TempFiles.SessionsDir).Where(d => !before.Contains(d)))
                {
                    var f = Path.Combine(d, "nagranie.mp4");
                    if (File.Exists(f) && Windows.OfType<EditorWindow>().Any()) file = f;
                }
            }
            if (file == null) { L("BŁĄD: brak pliku powtórki po 30 s (skrót nie zadziałał?)"); return; }
            L($"plik gotowy po {pressed.Elapsed.TotalSeconds:0.0} s, edytor otwarty: {Windows.OfType<EditorWindow>().Any()}");
            await Task.Delay(500);
            File.Copy(file, Path.Combine(dir, "powtorka.mp4"), true);

            // długość
            var probe = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[] { "-v", "error", "-show_entries", "stream=codec_type,duration:format=duration", "-of", "csv=p=0", file });
            L("ffprobe: " + probe.StdOut.Replace(Environment.NewLine, " | ").Trim());
            double dur = await FFmpeg.GetDurationAsync(file);
            bool lenOk = Math.Abs(dur - settings.ReplaySeconds) <= 0.5;
            L($"długość {dur:0.000} s (cel {settings.ReplaySeconds} s) → {(lenOk ? "OK" : "ŹLE")}");

            // błyski (jasność kwadratu) i piknięcia (głośność co 10 ms)
            var yFile = Path.Combine(dir, "jasnosc.txt").Replace('\\', '/');
            var aFile = Path.Combine(dir, "glosnosc.txt").Replace('\\', '/');
            await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-i", file,
                "-vf", $"crop=40:40:{cx - 20}:{cy - 20},signalstats,metadata=print:key=lavfi.signalstats.YAVG:file='{yFile.Replace(":", "\\:")}'", "-an", "-c:v", "rawvideo", "-f", "null", "-" });
            await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-i", file, "-vn",
                "-af", $"aresample=48000,bandpass=f=1000:width_type=h:w=60,bandpass=f=1000:width_type=h:w=60,asetnsamples=n=240:p=0,astats=metadata=1:reset=1,ametadata=print:key=lavfi.astats.Overall.RMS_level:file='{aFile.Replace(":", "\\:")}'", "-f", "null", "-" });
            var flashes = Onsets(yFile, "lavfi.signalstats.YAVG", v => v > 128);
            var beeps = Onsets(aFile, "lavfi.astats.Overall.RMS_level", v => v > -35);
            L($"błyski w nagraniu: {flashes.Count} → {string.Join(" ", flashes.Select(t => t.ToString("0.000", CultureInfo.InvariantCulture)))}");
            L($"piknięcia w nagraniu: {beeps.Count} → {string.Join(" ", beeps.Select(t => t.ToString("0.000", CultureInfo.InvariantCulture)))}");
            var diffs = new List<double>();
            foreach (var f in flashes)
            {
                var nearest = beeps.OrderBy(b => Math.Abs(b - f)).FirstOrDefault(double.NaN);
                if (!double.IsNaN(nearest) && Math.Abs(nearest - f) < 0.6) diffs.Add(nearest - f);
            }
            if (diffs.Count > 0)
            {
                double avg = diffs.Average(), max = diffs.Max(d => Math.Abs(d));
                bool syncOk = max < 0.12;
                L($"synchronizacja (dźwięk − obraz): średnio {avg * 1000:0} ms, najwięcej {max * 1000:0} ms, par {diffs.Count} → {(syncOk ? "OK" : "ŹLE")}");
            }
            else L("synchronizacja: brak par błysk/pik → ŹLE");
            L($"WYNIK: długość {(lenOk ? "OK" : "ŹLE")}");
        }
        catch (Exception ex) { L(ex.ToString()); }
        finally
        {
            try { output?.Stop(); output?.Dispose(); } catch { }
            flash?.Close();
            try { if (_main?.Replay != null) await Task.WhenAny(_main.Replay.StopAsync(), Task.Delay(5000)); } catch { }
            L("koniec testu");
            _tray?.Dispose();
            Environment.Exit(0);
        }
    }

    /// <summary>Czasy (s) początków odcinków spełniających warunek, z pliku metadata=print (pts_time:…, klucz=wartość).</summary>
    private static List<double> Onsets(string file, string key, Func<double, bool> on)
    {
        var result = new List<double>();
        if (!File.Exists(file)) return result;
        double t = 0;
        bool was = false;
        foreach (var line in File.ReadLines(file))
        {
            int i = line.IndexOf("pts_time:", StringComparison.Ordinal);
            if (i >= 0) { double.TryParse(line[(i + 9)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out t); continue; }
            if (!line.StartsWith(key + "=")) continue;
            var v = line[(key.Length + 1)..].Trim();
            double val = v.Contains("inf") ? -200 : double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture);
            bool now = on(val);
            if (now && !was && (result.Count == 0 || t - result[^1] > 0.5)) result.Add(t);
            was = now;
        }
        return result;
    }

    /// <summary>Ciągły strumień ciszy, na wyzwolenie 120 ms sinusa 1 kHz.</summary>
    private sealed class BeepProvider : ISampleProvider
    {
        private int _remaining;
        private long _n;
        public WaveFormat WaveFormat { get; }
        public BeepProvider(int rate) => WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        public void Trigger() => Interlocked.Exchange(ref _remaining, WaveFormat.SampleRate * 120 / 1000);
        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i += 2)
            {
                float v = 0;
                if (Volatile.Read(ref _remaining) > 0)
                {
                    v = 0.25f * (float)Math.Sin(2 * Math.PI * 1000 * _n++ / WaveFormat.SampleRate);
                    Interlocked.Decrement(ref _remaining);
                }
                buffer[offset + i] = v;
                if (i + 1 < count) buffer[offset + i + 1] = v;
            }
            return count;
        }
    }
}
