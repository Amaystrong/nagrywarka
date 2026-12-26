#if DEBUG
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// --test-okno211 "folder" – 2.1.1: nagrywanie jednego okna.
/// 1) wykrywanie „całkiem zasłonięte / częściowo / zminimalizowane” (okna testowe daleko poza ekranem – niewidoczne, bez fokusu);
/// 2) komunikat na pasku nagrywania; 3) klawisze tylko z nagrywanego okna (prywatność);
/// 4) kursor: nagranie bez kursora Windows, dorysowany tylko tam, gdzie był nad widocznym oknem (prawdziwe nagranie okna testowego);
/// 5) dźwięk: domyślnie aplikacja okna, S na pasku: aplikacja → cały komputer → wył.
/// </summary>
public partial class App
{
    private bool RunWin211TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-okno211", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Win211TestAsync(e.Args[i + 1]);
        return true;
    }

    private sealed class PlainWindow : Window
    {
        public PlainWindow(double x, double y, double w, double h, Color c, bool layered = false)
        {
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
            ShowActivated = false; ShowInTaskbar = false; Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = x; Top = y; Width = w; Height = h;
            if (layered) { AllowsTransparency = true; Background = new SolidColorBrush(Color.FromArgb(120, c.R, c.G, c.B)); }
            else Background = new SolidColorBrush(c);
        }
        public IntPtr Handle => new WindowInteropHelper(this).Handle;
    }

    private async Task Win211TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-okno211.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        var opened = new List<Window>();
        T Open<T>(T w) where T : Window { w.Show(); opened.Add(w); return w; }
        try
        {
            // ---------- 1) zasłonięcie (poza ekranem: liczone z prostokątów okien, nic nie widać) ----------
            const double X0 = -30000, Y0 = -30000;
            var target = Open(new PlainWindow(X0, Y0, 400, 300, Colors.Green) { Topmost = false });
            await Task.Delay(300);
            // okna testu, których akurat nie sprawdzamy, nie liczą się
            var active = new HashSet<IntPtr>();
            WindowOcclusion.TestIgnore = h =>
            {
                Native.GetWindowThreadProcessId(h, out var pid);
                return pid == Environment.ProcessId && !active.Contains(h);
            };
            Check(WindowOcclusion.Check(target.Handle) == WindowOcclusion.State.Visible, "odsłonięte → widoczne");
            var dpi = VisualTreeHelper.GetDpi(target);
            var part = Open(new PlainWindow(X0 + 100, Y0 + 50, 200, 150, Colors.Magenta)); await Task.Delay(150);
            active.Add(part.Handle);
            Check(WindowOcclusion.Check(target.Handle) == WindowOcclusion.State.PartlyCovered, "częściowo zasłonięte");
            var full = Open(new PlainWindow(X0 - 20, Y0 - 20, 460, 360, Colors.Magenta)); await Task.Delay(150);
            active.Add(full.Handle);
            Check(WindowOcclusion.Check(target.Handle) == WindowOcclusion.State.FullyCovered, "całkiem zasłonięte jednym oknem");
            active.Remove(full.Handle);
            // pasek 4 px odsłonięty
            var almost = Open(new PlainWindow(X0 - 20, Y0 - 20, 460, 316, Colors.Magenta)); await Task.Delay(150);
            active.Add(almost.Handle);
            Check(WindowOcclusion.Check(target.Handle) == WindowOcclusion.State.PartlyCovered, "zostaje cienki pasek → nie „całkiem” (przeglądarka dalej rysuje)");
            active.Remove(almost.Handle);
            // dwa okna, każde zasłania połowę
            var left = Open(new PlainWindow(X0 - 10, Y0 - 10, 220, 330, Colors.Magenta));
            var right = Open(new PlainWindow(X0 + 200, Y0 - 10, 220, 330, Colors.Magenta)); await Task.Delay(150);
            active.Add(left.Handle); active.Add(right.Handle);
            Check(WindowOcclusion.Check(target.Handle) == WindowOcclusion.State.FullyCovered, "dwa okna, każde połowę → całkiem zasłonięte");
            active.Remove(left.Handle); active.Remove(right.Handle);
            // półprzezroczyste okno (np. nakładka) nie zasłania
            var glass = Open(new PlainWindow(X0 - 20, Y0 - 20, 460, 360, Colors.Blue, layered: true)); await Task.Delay(150);
            active.Add(glass.Handle);
            var gs = WindowOcclusion.Check(target.Handle);
            Check(gs != WindowOcclusion.State.FullyCovered, $"półprzezroczyste okno nie liczy się jako zasłonięcie ({gs})");
            active.Remove(glass.Handle);
            // ukryte okno nie zasłania
            full.Hide(); active.Add(full.Handle);
            Check(WindowOcclusion.Check(target.Handle) != WindowOcclusion.State.FullyCovered, "ukryte okno nie zasłania");
            active.Remove(full.Handle); full.Show(); await Task.Delay(100);
            Check(WindowOcclusion.Check(IntPtr.Zero) == WindowOcclusion.State.Gone, "brak okna → Gone");
            Check(WindowOcclusion.Hint(WindowOcclusion.State.FullyCovered)!.Contains("skrawek") && WindowOcclusion.Hint(WindowOcclusion.State.Minimized)!.Contains("zminimalizowane")
                && WindowOcclusion.Hint(WindowOcclusion.State.PartlyCovered) == null && WindowOcclusion.Hint(WindowOcclusion.State.Visible) == null, "komunikaty: całkiem zasłonięte / zminimalizowane; częściowo – nic");

            // ---------- 2) pasek nagrywania (nie pokazany – sprawdzamy sam stan) ----------
            var wt = WindowTarget.Refresh(target.Handle)!;
            var region = wt.ToRegion();
            var bar = new RecordingToolbar(region);
            var check = typeof(RecordingToolbar).GetMethod("CheckWindow", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            void Tick3() { for (int k = 0; k < 3; k++) check.Invoke(bar, null); }
            active.Add(full.Handle); Tick3();
            Check(bar.HintText?.Contains("całkiem zasłonięte") == true, $"pasek: „{bar.HintText}”");
            active.Remove(full.Handle); Tick3();
            Check(bar.HintText == null, "odsłonięte → komunikat znika");
            bar.Close();

            // ---------- 3) klawisze tylko z nagrywanego okna ----------
            var rec = new AppSettings { EffectKeys = true, ShowCursor = true, RecordSystemAudio = true };
            var log = new InputLog(region, wt.ClientWidth, wt.ClientHeight, rec, cursorAndKeys: true);
            InputLog.TestForeground = () => target.Handle;
            Check(log.TestKeyHookAccepts(), "nagrywane okno aktywne → klawisze zapisywane");
            InputLog.TestForeground = () => part.Handle;
            Check(!log.TestKeyHookAccepts(), "aktywne inne okno → klawisze NIE trafiają do nagrania");
            InputLog.TestForeground = () => IntPtr.Zero;
            Check(!log.TestKeyHookAccepts(), "brak aktywnego okna → nie");
            var areaLog = new InputLog(region with { Window = IntPtr.Zero }, 100, 100, rec, cursorAndKeys: false);
            InputLog.TestForeground = () => part.Handle;
            Check(areaLog.TestKeyHookAccepts(), "nagrywanie obszaru – bez zmian (to, co na ekranie)");
            InputLog.TestForeground = null;

            // ---------- 5) dźwięk ----------
            var me = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
            Check(ScreenRecorder.AudioAppFor(region, rec) == me, $"okno → dźwięk aplikacji okna ({ScreenRecorder.AudioAppFor(region, rec)})");
            rec.WindowAudioWholeComputer = true;
            Check(ScreenRecorder.AudioAppFor(region, rec) == "", "„cały komputer” wybrany na pasku → cały komputer");
            rec.WindowAudioWholeComputer = false; rec.SystemAudioApp = "spotify";
            Check(ScreenRecorder.AudioAppFor(region with { Window = IntPtr.Zero }, rec) == "spotify", "obszar → jak w ustawieniach (bez zmian)");
            rec.SystemAudioApp = "";
            Check(!System.Text.Json.JsonSerializer.Serialize(new AppSettings { WindowAudioWholeComputer = true }).Contains("WindowAudioWholeComputer"), "wybór „cały komputer” tylko dla jednego nagrania (nie w settings.json)");
            var rsType = typeof(RegionSelector);
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var wm = rsType.GetField("_windowMode", flags)!; var st = rsType.GetField("_settings", flags)!;
            var toggle = rsType.GetMethod("ToggleAudio", flags)!;
            var oldWm = wm.GetValue(null); var oldSt = st.GetValue(null);
            try
            {
                var s2 = new AppSettings { RecordSystemAudio = true };
                wm.SetValue(null, true); st.SetValue(null, s2);
                var seq = new List<string>();
                string State() => !s2.RecordSystemAudio ? "wył." : s2.WindowAudioWholeComputer ? "cały komputer" : "aplikacja";
                seq.Add(State());
                for (int k = 0; k < 3; k++) { toggle.Invoke(null, new object[] { false }); seq.Add(State()); }
                Check(string.Join(" → ", seq) == "aplikacja → cały komputer → wył. → aplikacja", $"S w trybie okna: {string.Join(" → ", seq)}");
                wm.SetValue(null, false);
                toggle.Invoke(null, new object[] { false }); string a1 = State(); toggle.Invoke(null, new object[] { false });
                Check(a1 == "wył." && State() == "aplikacja", "S w trybie obszaru: wł. / wył. jak dawniej");
            }
            finally { wm.SetValue(null, oldWm); st.SetValue(null, oldSt); }

            // ---------- 4) kursor: prawdziwe nagranie okna testowego (na ekranie, pod innymi oknami) ----------
            foreach (var w in opened) w.Close();
            opened.Clear();
            WindowOcclusion.TestIgnore = null;
            await CursorBurnTestAsync(dir, L, Check);
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            foreach (var w in opened) try { w.Close(); } catch { }
            WindowOcclusion.TestIgnore = null; InputLog.TestForeground = null;
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }

    private async Task CursorBurnTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- kursor w nagraniu okna ---");
        InputLog.TestNoOcclusionCheck = true;
        InputLog.TestIgnoreRealInput = true;
        var target = new TestTargetWindow(Color.FromRgb(0, 170, 0), "Okno z kursorem", 100, 100, 640, 400);
        target.Show();
        ToBottom(target.Handle);
        await Task.Delay(500);
        try
        {
            var wt = WindowTarget.Refresh(target.Handle)!;
            var region = wt.ToRegion();
            var rec = new AppSettings { RecordSystemAudio = false, RecordMicrophone = false, RecordFps = 30, ShowCursor = true };
            var session = Directory.CreateDirectory(System.IO.Path.Combine(dir, "sesja-kursor")).FullName;
            using var recorder = new ScreenRecorder(region, rec, session);
            var args = (List<string>)typeof(ScreenRecorder).GetMethod("BuildArgs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(recorder, new object?[] { Enum.Parse(typeof(ScreenRecorder).GetNestedType("Strategy", System.Reflection.BindingFlags.NonPublic)!, "GfxNvenc"), null })!;
            Check(string.Join(" ", args).Contains("capture_cursor=0"), "nagranie okna bez kursora Windows (capture_cursor=0)");
            await recorder.StartAsync();
            var log = new InputLog(region, recorder.OutputSize.Width, recorder.OutputSize.Height, rec, cursorAndKeys: true);
            log.Start();
            // kształt: prawdziwy kursor strzałki z Windows (tylko odczyt wyglądu) + kontrolny czerwony kwadrat 24×24, punkt w środku
            int arrow = log.Shapes.IdFor(LoadCursor(IntPtr.Zero, 32512 /* IDC_ARROW */));
            int beam = log.Shapes.IdFor(LoadCursor(IntPtr.Zero, 32513 /* IDC_IBEAM */));
            var shapes = log.Shapes.All;
            Check(arrow >= 0 && shapes[arrow].Width >= 16 && shapes[arrow].Bgra.Any(b => b != 0), $"kształt strzałki odczytany: {shapes.ElementAtOrDefault(arrow)?.Width}×{shapes.ElementAtOrDefault(arrow)?.Height}, punkt {shapes.ElementAtOrDefault(arrow)?.HotX},{shapes.ElementAtOrDefault(arrow)?.HotY}");
            Check(beam >= 0 && shapes[beam].Bgra.Where((b, i) => i % 4 == 3).Count(a => a > 0) > 10, "kształt kreski tekstu (czarno-biały kursor) odczytany");
            var red = new byte[24 * 24 * 4];
            for (int i = 0; i < red.Length; i += 4) { red[i + 2] = 255; red[i + 3] = 255; }
            int sq = log.Shapes.TestAdd(new CursorShapes.Shape(24, 24, 12, 12, red));
            int cx = wt.Client.Left, cy = wt.Client.Top;
            var marks = new Dictionary<string, double>();
            await Task.Delay(800);
            log.TestSysCursor(cx + 200, cy + 150, sq); marks["nad oknem"] = AudioHub.Clock.Elapsed.TotalSeconds;
            await Task.Delay(1200);
            log.TestSysCursor(cx + 400, cy + 250, sq); marks["przesunięty"] = AudioHub.Clock.Elapsed.TotalSeconds;
            await Task.Delay(1200);
            log.TestSysCursor(cx + 5000, cy + 5000, sq); marks["poza oknem"] = AudioHub.Clock.Elapsed.TotalSeconds; // jak nad innym oknem: niewidoczny
            await Task.Delay(1200);
            log.Stop();
            var file = await recorder.StopAsync();
            Check(EffectsBurner.HasWork(log, rec), "sam kursor (bez efektów) → dorysowanie po zatrzymaniu");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = await EffectsBurner.BurnAsync(file, log, rec, recorder.StopClock, recorder.EncoderName);
            L($"     dorysowanie: {res.Info}, {sw.ElapsedMilliseconds} ms (nagranie {await FFmpeg.GetDurationAsync(file):0.0} s, {recorder.OutputSize.Width}×{recorder.OutputSize.Height})");
            Check(res.Done, "kursor dorysowany");
            double dur = await FFmpeg.GetDurationAsync(file);
            double V(string k) => InputLog.VideoTime(marks[k], dur, recorder.StopClock);
            async Task<(int R, int G, int B)> Px(double t, int x, int y)
            {
                var raw = System.IO.Path.GetTempFileName();
                try
                {
                    await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-ss", FFmpeg.Inv(t, "0.000"), "-i", file, "-frames:v", "1",
                        "-vf", $"crop=4:4:{x - 2}:{y - 2}", "-f", "rawvideo", "-pix_fmt", "rgb24", raw });
                    var b = File.ReadAllBytes(raw);
                    return b.Length >= 3 ? (b[0], b[1], b[2]) : (0, 0, 0);
                }
                finally { File.Delete(raw); }
            }
            bool Red((int R, int G, int B) p) => p.R > 180 && p.G < 90 && p.B < 90;
            bool Green((int R, int G, int B) p) => p.G > 120 && p.R < 90;
            var a = await Px(V("nad oknem") + 0.5, 200, 150);
            var b2 = await Px(V("przesunięty") + 0.5, 200, 150);
            var c = await Px(V("przesunięty") + 0.5, 400, 250);
            var d = await Px(V("poza oknem") + 0.5, 400, 250);
            var e0 = await Px(Math.Max(0.1, V("nad oknem") - 0.4), 200, 150);
            Check(!Red(e0), $"przed pierwszą pozycją – bez kursora {e0}");
            Check(Red(a), $"kursor nad oknem w swoim miejscu {a}");
            Check(Green(b2) && Red(c), $"przesunięty: stare miejsce puste {b2}, nowe z kursorem {c}");
            Check(Green(d), $"kursor poza oknem / nad innym oknem – nie rysowany {d}");
        }
        finally
        {
            InputLog.TestNoOcclusionCheck = false;
            InputLog.TestIgnoreRealInput = false;
            target.Close();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr inst, int id);
}
#endif
