#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Nagrywarka;

/// <summary>
/// --test-okno190 "folder" – 1.9.0: nagrywanie jednego okna (gfxcapture) na sztucznym oknie testowym poza ekranem:
/// przesuwanie, zmiana rozmiaru, minimalizacja, okno zasłaniające (nie może trafić do nagrania), zamknięcie (koniec nagrania).
/// Bez dźwięku, bez myszy i fokusu.
/// </summary>
public partial class App
{
    private bool RunWindow190TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-okno190", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Window190TestAsync(e.Args[i + 1]);
        return true;
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    internal static void ToBottom(IntPtr h) => Native.SetWindowPos(h, new IntPtr(1) /* HWND_BOTTOM */, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

    /// <summary>Okno testowe: jednolite tło + przesuwający się kwadrat (widać, że obraz „żyje”). Nie bierze fokusu.</summary>
    internal sealed class TestTargetWindow : Window
    {
        private readonly Rectangle _box;
        public TestTargetWindow(Color bg, string title, double x, double y, double w, double h)
        {
            Title = title;
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = x; Top = y; Width = w; Height = h;
            Background = new SolidColorBrush(bg);
            var c = new Canvas();
            _box = new Rectangle { Width = 40, Height = 40, Fill = Brushes.Yellow };
            c.Children.Add(_box);
            Content = c;
            var sw = Stopwatch.StartNew();
            CompositionTarget.Rendering += (_, _) => { Canvas.SetLeft(_box, sw.Elapsed.TotalSeconds * 120 % Math.Max(50, ActualWidth - 40)); Canvas.SetTop(_box, 20); };
        }
        public IntPtr Handle => new WindowInteropHelper(this).Handle;
    }

    /// <summary>Udziały kolorów w klatce (zmniejszonej do 64×36): (zielony = okno, magenta = okno zasłaniające, czarny = pasy).</summary>
    internal static async Task<(double Green, double Magenta, double Black, double Yellow)> FrameColorsAsync(string video, double t)
    {
        var raw = System.IO.Path.GetTempFileName();
        try
        {
            await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-ss", FFmpeg.Inv(t, "0.000"), "-i", video, "-frames:v", "1",
                "-vf", "scale=64:36:flags=area", "-f", "rawvideo", "-pix_fmt", "rgb24", raw });
            var b = File.ReadAllBytes(raw);
            int n = b.Length / 3; if (n == 0) return (0, 0, 0, 0);
            int g = 0, m = 0, k = 0, y = 0;
            for (int i = 0; i < n; i++)
            {
                int r = b[i * 3], gg = b[i * 3 + 1], bb = b[i * 3 + 2];
                if (gg > 120 && r < 80 && bb < 80) g++;
                else if (r > 160 && bb > 160 && gg < 90) m++;
                else if (r < 30 && gg < 30 && bb < 30) k++;
                else if (r > 180 && gg > 180 && bb < 90) y++;
            }
            return (g / (double)n, m / (double)n, k / (double)n, y / (double)n);
        }
        finally { try { File.Delete(raw); } catch { } }
    }

    private async Task Window190TestAsync(string dir)
    {
        var L = TestLog(dir, "test-okno190.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        try
        {
            FFmpeg.Locate();
            // Okno poza ekranem nie jest rysowane przez system (WGC daje pustą klatkę), więc okno testowe stoi na ekranie,
            // ale NA SPODZIE (pod wszystkimi oknami) i bez fokusu – nie zasłania niczego.
            var target = new TestTargetWindow(Color.FromRgb(0, 170, 0), "Nagrywarka – okno testowe", 80, 80, 640, 400);
            target.Show();
            ToBottom(target.Handle);
            await Task.Delay(600);
            var wt = WindowTarget.Refresh(target.Handle)!;
            L($"okno testowe: klient {wt.ClientWidth}×{wt.ClientHeight}, ramka {wt.Frame.Left},{wt.Frame.Top}");
            var region = wt.ToRegion();
            var rec = new AppSettings { RecordSystemAudio = false, RecordMicrophone = false, RecordFps = 30, ShowCursor = false };
            var session = Directory.CreateDirectory(System.IO.Path.Combine(dir, "sesja-okno")).FullName;
            using var recorder = new ScreenRecorder(region, rec, session);
            var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            recorder.CaptureEnded += () => ended.TrySetResult(true);
            var sw = Stopwatch.StartNew();
            await recorder.StartAsync();
            L($"start po {sw.ElapsedMilliseconds} ms, rozmiar wyjścia {recorder.OutputSize}, koder {recorder.EncoderName}");
            double t0 = AudioHub.Clock.Elapsed.TotalSeconds;
            var marks = new List<(string What, double At)>();
            void Mark(string what) => marks.Add((what, AudioHub.Clock.Elapsed.TotalSeconds));

            await Task.Delay(1500);
            Mark("przesunięcie");
            target.Left += 300; target.Top += 120; ToBottom(target.Handle);
            await Task.Delay(1200);
            Mark("powiększenie 960×500");
            target.Width = 960; target.Height = 500; ToBottom(target.Handle);
            await Task.Delay(1500);
            Mark("zasłonięcie");
            var cover = new TestTargetWindow(Color.FromRgb(230, 0, 230), "Nagrywarka – okno zasłaniające", target.Left + 100, target.Top + 60, 500, 300);
            cover.Show();
            ToBottom(cover.Handle); ToBottom(target.Handle); // zasłaniające tuż nad testowym, oba pod wszystkimi oknami
            await Task.Delay(1500);
            cover.Close();
            Mark("minimalizacja");
            ShowWindow(target.Handle, 7); // SW_SHOWMINNOACTIVE
            await Task.Delay(1500);
            Mark("przywrócenie");
            ShowWindow(target.Handle, 4); // SW_SHOWNOACTIVATE
            ToBottom(target.Handle);
            await Task.Delay(1500);
            Mark("zamknięcie okna");
            target.Close();
            var endedInTime = await Task.WhenAny(ended.Task, Task.Delay(5000)) == ended.Task;
            Check(endedInTime, $"po zamknięciu okna nagranie skończyło się samo (CaptureEnded): {endedInTime}");
            var file = await recorder.StopAsync();
            double tStop = recorder.StopClock;
            var dur = await FFmpeg.GetDurationAsync(file);
            var info = await MediaInfo.ProbeAsync(file);
            Check(File.Exists(file) && dur > 7, $"plik zapisany: {System.IO.Path.GetFileName(file)}, {dur:0.00} s, {info?.Width}×{info?.Height}");
            Check(info?.Width == recorder.OutputSize.Width && info?.Height == recorder.OutputSize.Height, "stały rozmiar klatki mimo zmiany rozmiaru okna");
            foreach (var r in recorder.Log) L("     log: " + r);

            // klatki: czas wideo = koniec − (koniec zegara − znacznik)
            double V(double clock) => dur - (tStop - clock);
            var probes = new List<(string, double)> { ("start", V(t0) + 0.7) };
            foreach (var (w, at) in marks) probes.Add(("po: " + w, V(at) + 0.7));
            foreach (var (name, at) in probes)
            {
                var c = await FrameColorsAsync(file, Math.Clamp(at, 0, dur - 0.1));
                L($"     klatka {at:0.00} s ({name}): zielony {c.Green:P0}, magenta {c.Magenta:P0}, czarny {c.Black:P0}, żółty {c.Yellow:P0}");
                if (name.Contains("zasłonięcie")) Check(c.Magenta < 0.01 && c.Green > 0.5, "okno zasłaniające NIE trafiło do nagrania");
                if (name == "start" || name.Contains("przesunięcie")) Check(c.Green > 0.8, $"{name}: obraz okna");
                if (name.Contains("powiększenie")) Check(c.Green > 0.6 && c.Black > 0.02, "po powiększeniu: całe okno zmniejszone w kadrze (czarne pasy)");
            }

            await SelectorWindowModeTestAsync(dir, L, Check);
            await WindowEffectsTestAsync(dir, L, Check);
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        L($"WYNIK: {ok} OK, {bad} błędów");
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    /// <summary>Zaznaczanie: przycisk „Okno”, podświetlenie okna, wybór, pasek „Nagraj”, zapamiętanie trybu – na nakładce poza ekranem.</summary>
    private async Task SelectorWindowModeTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- zaznaczanie: tryb okna ---");
        var fakeMon = new MonitorInfo(IntPtr.Zero, "test", -30000, -30000, 1920, 1080, -30000, -30000, -30000 + 1920, -30000 + 1040);
        RegionSelector.TestMonitors = new() { fakeMon };
        var target = new TestTargetWindow(Color.FromRgb(0, 170, 0), "Okno do wyboru", 120, 120, 700, 450);
        target.Show();
        ToBottom(target.Handle);
        await Task.Delay(500);
        try
        {
            var rec = new AppSettings { SelectWindowMode = false, RecordSystemAudio = false, RecordMicrophone = false };
            var saved = new List<bool>();
            var sel = RegionSelector.SelectAsync(rec, windowModeChanged: on => saved.Add(on));
            await Task.Delay(500);
            var (areaBtn, winBtn, listBtn) = RegionSelector.TestModeButtons()!.Value;
            Check(!RegionSelector.TestWindowMode && listBtn.Visibility != Visibility.Visible, "na starcie tryb „Obszar” (jak dotąd), „Lista okien” ukryta");
            L($"     klik „Okno”: {RoutedClick(winBtn)}");
            await Task.Delay(150);
            Check(RegionSelector.TestWindowMode && listBtn.Visibility == Visibility.Visible, "po kliknięciu „Okno”: tryb okna, widać „Lista okien”");
            Check(saved.SequenceEqual(new[] { true }), $"tryb zapamiętany w ustawieniach (wywołań: {string.Join(",", saved)})");
            // „Lista okien”: okno testowe na liście, zminimalizowane z dopiskiem; wybór z listy przywraca je (bez fokusu) i zaznacza
            var minimized = new TestTargetWindow(Color.FromRgb(0, 0, 170), "Okno zminimalizowane do listy", 200, 200, 400, 300);
            minimized.Show(); ToBottom(minimized.Handle);
            ShowWindow(minimized.Handle, 7); // SW_SHOWMINNOACTIVE
            await Task.Delay(400);
            WindowTarget.TestIncludeOwn = true;
            var menu = RegionSelector.TestWindowList()!;
            WindowTarget.TestIncludeOwn = false;
            var items = menu.Items.OfType<MenuItem>().ToList();
            var headers = items.Select(m => m.Header?.ToString() ?? "").ToList();
            L($"     „Lista okien”: {items.Count} pozycji (tytuły innych okien nie trafiają do logu)");
            var targetItem = items.FirstOrDefault(m => m.Header?.ToString()?.StartsWith("Okno do wyboru") == true);
            var minItem = items.FirstOrDefault(m => m.Header?.ToString()?.StartsWith("Okno zminimalizowane do listy") == true);
            Check(targetItem != null && minItem != null && minItem.Header.ToString()!.Contains("zminimalizowane") && items.Count <= 61,
                "na liście: okno testowe i okno zminimalizowane (z dopiskiem); najwyżej 60 pozycji (+ licznik reszty)");
            Check(!headers.Any(x => x.StartsWith("Program Manager")), "bez pulpitu");
            if (minItem != null)
            {
                minItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, minItem));
                await Task.Delay(800);
                var picked = RegionSelector.TestPicked;
                // (pasek „Nagraj” pojawia się na monitorze z oknem – tu okno jest na prawdziwym monitorze, a nakładka na zmyślonym)
                Check(picked?.Handle == minimized.Handle && !picked.Minimized, $"wybór z listy: okno przywrócone (bez fokusu) i zaznaczone ({picked?.Label})");
                RegionSelector.TestClearPick();
            }
            minimized.Close();
            // zmyślone położenie okna na zmyślonym monitorze (z prawdziwym uchwytem – wybór bierze potem aktualny rozmiar okna)
            var real = WindowTarget.Refresh(target.Handle)!;
            Native.RECT R(int l, int t, int w, int h) => new() { Left = l, Top = t, Right = l + w, Bottom = t + h };
            var fake = real with { Frame = R(-30000 + 300, -30000 + 200, 700, 450), Client = R(-30000 + 308, -30000 + 231, 684, 411) };
            var other = real with { Handle = new IntPtr(1), Title = "Inne okno", Frame = R(-30000 + 900, -30000 + 500, 600, 400), Client = R(-30000 + 900, -30000 + 530, 600, 370) };
            var hovered = RegionSelector.TestHover(-30000 + 500, -30000 + 400, new[] { fake, other });
            var v = RegionSelector.TestWindowView();
            Check(hovered == "Okno do wyboru" && v != null && Math.Abs(v.Value.Sel.X - (-30000 + 308)) < 2 && Math.Abs(v.Value.Sel.Width - 684) < 2,
                $"najechanie podświetla obszar okna: {hovered}, {v?.Sel}, napis „{v?.Label}”");
            Check(v?.BarVisible == false, "przed kliknięciem brak paska „Nagraj”");
            RegionSelector.TestHover(-30000 + 1000, -30000 + 700);
            v = RegionSelector.TestWindowView();
            Check(v?.Label.StartsWith("Inne okno") == true, $"najechanie na inne okno: „{v?.Label}”");
            RegionSelector.TestHover(-30000 + 50, -30000 + 1000);
            Check(RegionSelector.TestWindowView() == null, "poza oknami: nic nie podświetlone");
            RegionSelector.TestHover(-30000 + 500, -30000 + 400);
            RegionSelector.TestPick(fake);
            await Task.Delay(200);
            v = RegionSelector.TestWindowView();
            Check(v?.BarVisible == true, "po wyborze okna: pasek „Nagraj” z przełącznikami dźwięku i efektów");
            RegionSelector.TestSnapshot(System.IO.Path.Combine(dir, "zaznaczanie-okno.png"));
            RegionSelector.TestConfirm();
            var region = await sel;
            Check(region != null && region.IsWindow && region.Window == target.Handle && region.Width == (real.ClientWidth & ~1),
                $"„Nagraj” → nagrywanie okna: {region?.WindowTitle}, {region?.Width}×{region?.Height}");

            // tryb obszaru dalej działa jak dawniej (kliknięcie = ekran, przeciągnięcie = obszar)
            rec.SelectWindowMode = true;
            sel = RegionSelector.SelectAsync(rec, windowModeChanged: on => saved.Add(on));
            await Task.Delay(400);
            Check(RegionSelector.TestWindowMode, "zapamiętany tryb okna przy następnym zaznaczaniu");
            (areaBtn, winBtn, listBtn) = RegionSelector.TestModeButtons()!.Value;
            L($"     klik „Obszar”: {RoutedClick(areaBtn)}");
            await Task.Delay(150);
            Check(!RegionSelector.TestWindowMode && saved.Last() == false, "powrót do „Obszar”");
            RegionSelector.TestSetSelection(new Rect(100, 100, 400, 300));
            await Task.Delay(150);
            Check(RegionSelector.TestBar() != null, "zaznaczenie obszaru i pasek „Nagraj” jak w 1.8");
            RegionSelector.TestSnapshot(System.IO.Path.Combine(dir, "zaznaczanie-obszar.png"));
            RegionSelector.TestCancel();
            Check(await sel == null, "Esc / anuluj → brak nagrania");
        }
        finally
        {
            RegionSelector.TestMonitors = null;
            target.Close();
        }
    }

    /// <summary>Efekty w nagraniu okna (wtapiane po zatrzymaniu) i zapis kliknięć do płynnego przybliżenia.</summary>
    private async Task WindowEffectsTestAsync(string dir, Action<string> L, Action<bool, string> Check)
    {
        L("--- efekty i kliknięcia w nagraniu okna ---");
        InputLog.TestNoOcclusionCheck = true;
        InputLog.TestIgnoreRealInput = true; // ruchy i kliknięcia osoby przy komputerze nie mieszają się z testem
        EffectsBurner.TestKeepFiles = true;
        var target = new TestTargetWindow(Color.FromRgb(0, 170, 0), "Okno z efektami", 100, 100, 816, 539);
        target.Show();
        ToBottom(target.Handle);
        await Task.Delay(500);
        try
        {
            var wt = WindowTarget.Refresh(target.Handle)!;
            var region = wt.ToRegion();
            var rec = new AppSettings { RecordSystemAudio = false, RecordMicrophone = false, RecordFps = 30, ShowCursor = false,
                EffectCursor = true, EffectClicks = true, EffectKeys = true, HighlightColor = "#FF0000", HighlightOpacity = 60, HighlightSize = 60 };
            var session = Directory.CreateDirectory(System.IO.Path.Combine(dir, "sesja-efekty")).FullName;
            using var recorder = new ScreenRecorder(region, rec, session);
            await recorder.StartAsync();
            var log = new InputLog(region, recorder.OutputSize.Width, recorder.OutputSize.Height, rec, cursorAndKeys: true);
            log.Start();
            var marks = new Dictionary<string, double>();
            int cx = wt.Client.Left, cy = wt.Client.Top;
            await Task.Delay(1000);
            log.TestCursor(cx + 200, cy + 150); marks["kursor"] = AudioHub.Clock.Elapsed.TotalSeconds;
            await Task.Delay(1500);   // > 0,6 s bez ruchu → podświetlenie znika
            marks["bezruch"] = AudioHub.Clock.Elapsed.TotalSeconds;
            log.TestClick(cx + 500, cy + 300, 0); marks["klik"] = AudioHub.Clock.Elapsed.TotalSeconds;
            await Task.Delay(800);
            log.TestClick(cx + 100, cy + 400, 1); marks["klik2"] = AudioHub.Clock.Elapsed.TotalSeconds;
            log.TestKey("Ctrl + C"); marks["klawisz"] = AudioHub.Clock.Elapsed.TotalSeconds;
            await Task.Delay(300);
            log.TestKey("Ctrl + C");
            await Task.Delay(2500);   // napis znika po 1,5 s (+0,3 s)
            marks["po napisie"] = AudioHub.Clock.Elapsed.TotalSeconds;
            log.TestClick(cx + 5000, cy + 5000, 0); // poza oknem – pominięte
            await Task.Delay(500);
            log.Stop();
            var file = await recorder.StopAsync();
            double dur = await FFmpeg.GetDurationAsync(file);
            log.SaveClicks(session, dur, recorder.StopClock);
            var clicks = InputLog.LoadClicks(session);
            double V(string k) => InputLog.VideoTime(marks[k], dur, recorder.StopClock);
            Check(clicks != null && clicks.Clicks.Count == 2 && Math.Abs(clicks.Clicks[0].X - 500) < 1 && Math.Abs(clicks.Clicks[0].T - V("klik")) < 0.01,
                $"zapis kliknięć: {clicks?.Clicks.Count} (kliknięcie poza oknem pominięte), pierwsze ({clicks?.Clicks.FirstOrDefault()?.X}, {clicks?.Clicks.FirstOrDefault()?.Y}) w {clicks?.Clicks.FirstOrDefault()?.T:0.00} s, rozmiar {clicks?.Width}×{clicks?.Height}");
            var before = File.GetLastWriteTimeUtc(file);
            var sw = Stopwatch.StartNew();
            var res = await EffectsBurner.BurnAsync(file, log, rec, recorder.StopClock, recorder.EncoderName);
            Check(res.Done, $"efekty wtopione w {sw.ElapsedMilliseconds} ms dla {dur:0.0} s nagrania: {res.Info}");
            var info = await MediaInfo.ProbeAsync(file);
            Check(Math.Abs(info.Duration - dur) < 0.1 && info.Width == recorder.OutputSize.Width, $"długość i rozmiar bez zmian: {info.Duration:0.00} s, {info.Width}×{info.Height}");

            async Task<int> CountColor(double t, int x, int y, int w, int h, Func<int, int, int, bool> match)
            {
                var raw = System.IO.Path.Combine(dir, "klatka.raw");
                await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-ss", FFmpeg.Inv(t, "0.000"), "-i", file, "-frames:v", "1",
                    "-vf", $"crop={w}:{h}:{x}:{y}", "-f", "rawvideo", "-pix_fmt", "rgb24", raw });
                var b = File.ReadAllBytes(raw);
                int n = 0;
                for (int i = 0; i + 2 < b.Length; i += 3) if (match(b[i], b[i + 1], b[i + 2])) n++;
                return n;
            }
            bool Red(int r, int g, int b) => r > 120 && g < 140 && b < 80 && r > g + 40;
            bool Blue(int r, int g, int b) => b > 60 && b > r + 20; // niebieski na zielonym tle (półprzezroczysty)
            bool Orange(int r, int g, int b) => r > 90 && r > b + 40;
            bool Dark(int r, int g, int b) => r < 60 && g < 60 && b < 70;
            int hl = await CountColor(V("kursor") + 0.2, 170, 120, 60, 60, Red);
            int hlGone = await CountColor(V("bezruch") - 0.05, 170, 120, 60, 60, Red);
            Check(hl > 400 && hlGone < 20, $"podświetlenie kursora: widoczne po ruchu ({hl} px), znika po bezruchu ({hlGone} px)");
            int rip = await CountColor(V("klik") + 0.04, 460, 260, 80, 80, Blue);
            int ripGone = await CountColor(V("klik") + 0.6, 460, 260, 80, 80, Blue);
            Check(rip > 60 && ripGone < 10, $"kliknięcie lewym: niebieski pierścień ({rip} px), potem znika ({ripGone} px)");
            int rip2 = await CountColor(V("klik2") + 0.04, 60, 360, 80, 80, Orange);
            Check(rip2 > 60, $"kliknięcie prawym: pomarańczowy pierścień ({rip2} px)");
            int W = recorder.OutputSize.Width, H = recorder.OutputSize.Height;
            int pill = await CountColor(V("klawisz") + 0.5, W / 2 - 150, H / 2, 300, H / 2 - 4, Dark);
            int pillGone = await CountColor(V("po napisie"), W / 2 - 150, H / 2, 300, H / 2 - 4, Dark);
            Check(pill > 1500 && pillGone < 50, $"napis z klawiszami na dole ({pill} px tła), potem znika ({pillGone} px)");
            foreach (var (k, t) in new[] { ("kursor", V("kursor") + 0.2), ("klik", V("klik") + 0.04), ("klawisz", V("klawisz") + 0.5) })
                await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-ss", FFmpeg.Inv(t, "0.000"), "-i", file, "-frames:v", "1", System.IO.Path.Combine(dir, $"efekt-{k}.png") });
        }
        finally
        {
            InputLog.TestNoOcclusionCheck = false;
            InputLog.TestIgnoreRealInput = false;
            target.Close();
        }
    }
}
#endif
