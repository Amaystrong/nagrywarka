#if DEBUG
using System.Windows;
using System.Windows.Input;
using NAudio.Wave;

namespace Nagrywarka;

/// <summary>
/// --test-przewijanie213 "folder" – 2.1.3: przewijanie podglądu przy pauzie bez „strzałów” z głośników.
/// Dźwięk mierzony na próbkach, które wysyła sam proces testu (process loopback własnego procesu – nie prawdziwej Nagrywarki).
/// Źródło: ton 1 kHz na −60 dBFS (gdyby coś jednak zagrało, to ledwie słyszalnie), cyfrowo łatwy do wykrycia (cisza = same zera).
/// Odtwarzanie sprawdzane tylko stanem (wyciszenie / głośność) przy głośności 0 – nic nie gra z głośników.
/// </summary>
public partial class App
{
    private bool RunSeek213TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-przewijanie213", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Seek213TestAsync(e.Args[i + 1]);
        return true;
    }

    private async Task Seek213TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-przewijanie213.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        ProcessLoopbackCapture? cap = null;
        try
        {
            var src = Path.Combine(dir, "ton-60dB.mp4");
            if (!File.Exists(src))
                await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=12", "-f", "lavfi", "-i", "sine=f=1000:d=12,volume=-60dB",
                    "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "128k", "-shortest", src);

            // próbki własnego procesu
            double peak = 0; long samples = 0; object lk = new();
            cap = new ProcessLoopbackCapture("test") { TestPid = Environment.ProcessId };
            cap.DataAvailable += (_, a) =>
            {
                double m = 0;
                for (int k = 0; k + 4 <= a.BytesRecorded; k += 4) m = Math.Max(m, Math.Abs(BitConverter.ToSingle(a.Buffer, k)));
                lock (lk) { peak = Math.Max(peak, m); samples += a.BytesRecorded / 8; }
            };
            cap.StartRecording();
            double Take() { lock (lk) { var p = peak; peak = 0; return p; } }
            long Count() { lock (lk) return samples; }
            await Task.Delay(500);
            Check(Count() > 0, $"przechwytywanie dźwięku własnego procesu działa ({Count()} próbek)");

            async Task<EditorWindow> Open()
            {
                var settings = AppSettings.Load();
                settings.ConvertImmediately = false;
                var session = TempFiles.NewSession();
                var copy = Path.Combine(session, "nagranie.mp4");
                File.Copy(src, copy, true);
                var ed = new EditorWindow(copy, session, settings)
                {
                    ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1100, Height = 800,
                };
                ed.Show();
                ToBottom(new System.Windows.Interop.WindowInteropHelper(ed).Handle);
                await ed.TestWaitMediaReadyAsync(System.Diagnostics.Stopwatch.StartNew(), 8000);
                await Task.Delay(700);
                return ed;
            }

            // --- 1) zachowanie 2.1.2 (głośność 0 – nic nie słychać): przy przewijaniu podgląd nie był wyciszony ---
            EditorWindow.TestOldSeekSound = true;
            var old = await Open();
            old.TestSetVolume(0);
            old.TestSetMuted(false);
            bool oldUnmuted = true;
            for (int k = 0; k < 3; k++) { old.TestKey(Key.Right); await Task.Delay(150); oldUnmuted &= !old.TestMuted; }
            Check(oldUnmuted, "2.1.2: strzałki przy pauzie przewijały z włączonym dźwiękiem (stąd „strzał”) – test to wykrywa");
            old.TestCloseQuietly();
            EditorWindow.TestOldSeekSound = false;
            await Task.Delay(500);

            // --- 2) 2.1.3: każde przewinięcie przy pauzie – cisza na wyjściu ---
            Take();
            var ed = await Open();
            double open = Take();
            Check(open == 0, $"otwarcie edytora: cisza (szczyt {open:0.0000000})");
            Check(ed.TestVolume > 0.4, $"głośność podglądu zwykła ({ed.TestVolume:0.00}) – cisza nie bierze się z ściszenia");

            async Task Phase(string name, Func<Task> act)
            {
                Take();
                bool muted = true;
                await act();
                muted &= ed.TestMuted;
                await Task.Delay(400);
                double p = Take();
                Check(p == 0 && muted, $"{name}: cisza (szczyt {p:0.0000000}, wyciszony {muted})");
            }
            await Phase("strzałka w prawo ×5", async () => { for (int k = 0; k < 5; k++) { ed.TestKey(Key.Right); await Task.Delay(250); } });
            await Phase("strzałka w lewo ×4", async () => { for (int k = 0; k < 4; k++) { ed.TestKey(Key.Left); await Task.Delay(250); } });
            await Phase("przytrzymana strzałka (30 powtórzeń co 33 ms)", async () =>
            {
                ed.TestSeek(0.5);
                for (int k = 0; k < 30; k++) { ed.TestKey(k < 15 ? Key.Right : Key.Left); await Task.Delay(33); }
            });
            await Phase("kliknięcia w oś czasu ×6", async () => { foreach (var t in new[] { 2.0, 7.5, 0.3, 11.0, 5.2, 9.9 }) { ed.TestTimelineClick(t); await Task.Delay(200); } });
            await Phase("przeciąganie znacznika", async () => { ed.TestDragPlayhead(8.0); await Task.Delay(200); ed.TestDragPlayhead(1.0); });
            await Phase("przeciąganie uchwytów przycinania", async () => { ed.TestDragTrimStart(1.5); await Task.Delay(200); ed.TestDragTrimEnd(10.5); });
            await Phase("skok na koniec / do początku", async () => { ed.TestSeekEnd(); await Task.Delay(200); ed.TestSeek(1.5); });

            // --- 3) odtwarzanie: dźwięk włączony od razu (głośność 0 – nic nie słychać), po pauzie przewijanie znowu ciche ---
            ed.TestSetVolume(0);
            await Task.Delay(300);
            ed.TestSeek(2.0);
            ed.TestTogglePlay();
            bool unmutedAtPlay = !ed.TestMuted;
            await Task.Delay(400);
            ed.TestTimelineClick(6.0); // przewinięcie w trakcie odtwarzania – dźwięk zostaje
            await Task.Delay(100);
            bool unmutedSeekPlaying = !ed.TestMuted;
            ed.TestTogglePlay();
            Check(unmutedAtPlay && unmutedSeekPlaying, $"odtwarzanie: dźwięk włączony od startu ({unmutedAtPlay}) i przy przewinięciu w trakcie ({unmutedSeekPlaying})");
            ed.TestKey(Key.Right);
            Check(ed.TestMuted, "po pauzie strzałka znowu przewija bez dźwięku");
            ed.TestTogglePlay();
            Check(!ed.TestMuted, "kolejne odtwarzanie znowu z dźwiękiem");
            ed.TestTogglePlay();
            ed.TestCloseQuietly();
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            EditorWindow.TestOldSeekSound = false;
            cap?.StopRecording(); cap?.Dispose();
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }
}
#endif
