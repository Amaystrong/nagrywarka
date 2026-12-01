using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Nagrywarka;

public partial class App : Application
{
    private const string MutexName = "Nagrywarka_JednaKopia_v1";
    private const string ShowEventName = "Nagrywarka_PokazOkno_v1";

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private TrayIcon? _tray;
    private MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, MutexName, out _ownsMutex);
        if (!_ownsMutex)
        {
            // Program już działa (np. w zasobniku) – pokaż jego okno i zakończ tę kopię.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        FFmpeg.Locate();
        TempFiles.Cleanup();
        base.OnStartup(e);

        _main = new MainWindow();
        new WindowInteropHelper(_main).EnsureHandle(); // SourceInitialized -> skrót zarejestrowany także przy ukrytym oknie
        ApplyInstallerChoices(_main);
        Autostart.Apply(_main.Settings.StartWithWindows);

        var settings = _main.Settings;
        _tray = new TrayIcon(onOpen: _main.ShowFromTray, onRecord: _main.StartRecordingFromAnywhere,
            onCheckUpdates: () => _ = Updater.CheckAsync(settings, manual: true), onExit: ExitApp);

        // Aktualizacje: po 20 s od startu, potem co 12 h.
        var updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        updateTimer.Tick += (_, _) =>
        {
            updateTimer.Interval = TimeSpan.FromHours(12);
            if (settings.CheckUpdates) _ = Updater.CheckAsync(settings, manual: false);
        };
        updateTimer.Start();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var waiter = new Thread(() =>
        {
            while (true)
            {
                try { _showEvent.WaitOne(); }
                catch { return; }
                Dispatcher.BeginInvoke(() => _main?.ShowFromTray());
            }
        }) { IsBackground = true, Name = "Nagrywarka-PokazOkno" };
        waiter.Start();

        // --zrzut "folder" "plik.mp4" – renderuje okno główne i edytor do PNG poza ekranem i kończy (podgląd wyglądu)
        var shotIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--zrzut", StringComparison.OrdinalIgnoreCase));
        if (shotIdx >= 0 && shotIdx + 2 < e.Args.Length)
        {
            _ = RenderScreenshotsAsync(e.Args[shotIdx + 1], e.Args[shotIdx + 2]);
            return;
        }

        // --test-zaznaczenie "folder" – sprawdza jasność zaznaczonego obszaru (zrzut ekranu z nakładką i bez)
        var selIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--test-zaznaczenie", StringComparison.OrdinalIgnoreCase));
        if (selIdx >= 0 && selIdx + 1 < e.Args.Length)
        {
            _ = TestSelectionAsync(e.Args[selIdx + 1]);
            return;
        }

        // --test-efekty "folder" – krótkie nagranie testowe z efektami (kursor, kliknięcie, klawisze), klatka do PNG
        var fxIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--test-efekty", StringComparison.OrdinalIgnoreCase));
        if (fxIdx >= 0 && fxIdx + 1 < e.Args.Length)
        {
            _ = TestEffectsAsync(e.Args[fxIdx + 1]);
            return;
        }

        // --test-fokus "folder" – zaznaczanie + nagrywanie skrótem i Ctrl+Shift+F bez zmiany aktywnego okna (np. gry)
        var focusIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--test-fokus", StringComparison.OrdinalIgnoreCase));
        if (focusIdx >= 0 && focusIdx + 1 < e.Args.Length)
        {
            _ = TestFocusAsync(e.Args[focusIdx + 1]);
            return;
        }

        // --test-gra "folder" – zaznaczanie nad oknem udającym grę (ukryty, ograniczony kursor); prawdziwe ruchy myszy
        var gameIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--test-gra", StringComparison.OrdinalIgnoreCase));
        if (gameIdx >= 0 && gameIdx + 1 < e.Args.Length)
        {
            _ = TestGameAsync(e.Args[gameIdx + 1]);
            return;
        }

        // --edytor "plik.mp4" – otwiera edytor na kopii istniejącego pliku (do testów i podglądu wyglądu)
        var edIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--edytor", StringComparison.OrdinalIgnoreCase));
        if (edIdx >= 0 && edIdx + 1 < e.Args.Length && File.Exists(e.Args[edIdx + 1]))
        {
            var session = TempFiles.NewSession();
            var copy = Path.Combine(session, "nagranie.mp4");
            File.Copy(e.Args[edIdx + 1], copy, true);
            new EditorWindow(copy, session, _main.Settings).Show();
        }
        else if (!e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)))
            _main.Show();
    }

    /// <summary>
    /// Instalator zapisuje w HKCU\Software\Nagrywarka wybór „Uruchamiaj z Windows” (AutostartFromInstaller = 0/1).
    /// Przejmujemy go do ustawień i kasujemy, żeby późniejsze zmiany w programie miały pierwszeństwo.
    /// </summary>
    private static void ApplyInstallerChoices(MainWindow main)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Nagrywarka", writable: true);
            if (key?.GetValue("AutostartFromInstaller") is int v)
            {
                main.ApplyAutostartChoice(v != 0);
                key.DeleteValue("AutostartFromInstaller", false);
            }
        }
        catch { }
    }

    private async Task RenderScreenshotsAsync(string dir, string video)
    {
        Directory.CreateDirectory(dir);
        void Save(Window w, string file)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
            var src = (System.Windows.FrameworkElement)w.Content;
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)(src.ActualWidth * dpi.DpiScaleX), (int)(src.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
            // tło okna + zawartość
            var dv = new System.Windows.Media.DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(w.Background, null, new Rect(0, 0, src.ActualWidth, src.ActualHeight));
                dc.DrawRectangle(new System.Windows.Media.VisualBrush(src), null, new Rect(0, 0, src.ActualWidth, src.ActualHeight));
            }
            rtb.Render(dv);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(dir, file));
            enc.Save(fs);
        }
        try
        {
            _main!.WindowStartupLocation = WindowStartupLocation.Manual;
            _main.Left = -6000; _main.Top = 0; _main.ShowActivated = false;
            _main.Show();
            var session = TempFiles.NewSession();
            var copy = Path.Combine(session, "nagranie.mp4");
            File.Copy(video, copy, true);
            var ed = new EditorWindow(copy, session, _main.Settings)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, ShowActivated = false,
            };
            ed.Show();
            _ = DarkDialog.ShowAsync(null, $"Masz najnowszą wersję ({Updater.Current}).", "Nagrywarka – aktualizacje", DialogKind.Success);
            var dlg = Windows.OfType<DarkDialog>().First();
            dlg.Left = -6000;
            await Task.Delay(3500);
            Save(_main, "okno-glowne.png");
            Save(ed, "edytor.png");
            Save(ed, "edytor-opcje.png");
            ed.Width = 1920; ed.Height = 1040; // jak zmaksymalizowane (poza ekranem, żeby nic nie mignęło)
            await Task.Delay(800);
            Save(ed, "edytor-opcje-duze.png");
            ed.Width = 720; ed.Height = 760;   // wąskie okno – opcje się zawijają
            await Task.Delay(800);
            Save(ed, "edytor-opcje-waskie.png");
            Save(dlg, "okienko.png");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "blad.txt"), ex.ToString()); }
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task TestSelectionAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new System.Text.StringBuilder();
        try
        {
            var mon = MonitorInfo.GetAll().First();
            System.Drawing.Bitmap Grab()
            {
                var bmp = new System.Drawing.Bitmap(mon.Width, mon.Height);
                using var g = System.Drawing.Graphics.FromImage(bmp);
                // BitBlt z CAPTUREBLT – razem z oknami warstwowymi (nakładka), których zwykłe CopyFromScreen nie widzi
                var dst = g.GetHdc();
                var src = ScreenGrab.GetDC(IntPtr.Zero);
                ScreenGrab.BitBlt(dst, 0, 0, mon.Width, mon.Height, src, mon.Left, mon.Top, 0x00CC0020 | 0x40000000);
                ScreenGrab.ReleaseDC(IntPtr.Zero, src);
                g.ReleaseHdc(dst);
                return bmp;
            }
            var recCopy = _main!.Settings.CopyForRecording();
            var settingsFileBefore = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nagrywarka", "settings.json"));
            var sel = RegionSelector.SelectAsync(recCopy);
            await Task.Delay(400);
            RegionSelector.TestSetSelection(new Rect(300, 250, 700, 420));
            await Task.Delay(700);
            using var with = Grab();
            using (var a = with.Clone(new System.Drawing.Rectangle(mon.Width / 2 - 300, 0, 600, 90), with.PixelFormat)) a.Save(Path.Combine(dir, "pasek-stan-a.png"));
            report.AppendLine(RegionSelector.TestToggleAll());
            await Task.Delay(400);
            using (var g2 = Grab())
            using (var b = g2.Clone(new System.Drawing.Rectangle(mon.Width / 2 - 300, 0, 600, 90), g2.PixelFormat)) b.Save(Path.Combine(dir, "pasek-stan-b.png"));
            var settingsFileAfter = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nagrywarka", "settings.json"));
            report.AppendLine($"ustawienia domyślne na dysku bez zmian: {settingsFileBefore == settingsFileAfter}");
            RegionSelector.TestCancel();
            await sel;
            await Task.Delay(400);
            using var without = Grab();
            with.Save(Path.Combine(dir, "zaznaczenie-z-nakladka.png"));

            var scale = System.Windows.Media.VisualTreeHelper.GetDpi(_main!).DpiScaleX;
            (int X, int Y) Px(double x, double y) => ((int)(x * scale), (int)(y * scale));
            void Compare(string name, double x, double y)
            {
                var (px, py) = Px(x, y);
                var a = with.GetPixel(px, py); var b = without.GetPixel(px, py);
                report.AppendLine($"{name} ({px},{py}): z nakładką {a.R},{a.G},{a.B}  bez {b.R},{b.G},{b.B}  różnica {Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B)}");
            }
            Compare("środek zaznaczenia", 650, 460);
            Compare("w zaznaczeniu przy rogu", 320, 270);
            Compare("poza zaznaczeniem", 150, 800);
            Compare("poza zaznaczeniem 2", 1200, 150);
            using (var bar = with.Clone(new System.Drawing.Rectangle(mon.Width / 2 - 300, 0, 600, 120), with.PixelFormat))
                bar.Save(Path.Combine(dir, "pasek-nagraj.png"));

            // komunikat po konwersji – czy pokazuje się w rogu i nie zabiera fokusu
            var fgBefore = ScreenGrab.GetForegroundWindow();
            Toast.Show(null, true, "Gotowe – skopiowano do schowka", "20,78 MB · wklej Ctrl+V w Discordzie", Path.Combine(dir, "x.mp4"));
            await Task.Delay(1200);
            var fgAfter = ScreenGrab.GetForegroundWindow();
            report.AppendLine($"fokus przed komunikatem {fgBefore}, po {fgAfter} – {(fgBefore == fgAfter ? "bez zmiany (OK)" : "ZMIENIONY")}");
            using (var shot = Grab())
            using (var corner = shot.Clone(new System.Drawing.Rectangle(mon.Width - 560, mon.Height - 260, 560, 260), shot.PixelFormat))
                corner.Save(Path.Combine(dir, "komunikat-ok.png"));
            Toast.Show(null, false, "Konwersja nie powiodła się", "Film nie mieści się w 20 MB nawet przy minimalnym bitrate.");
            await Task.Delay(1200);
            using (var shot = Grab())
            using (var corner = shot.Clone(new System.Drawing.Rectangle(mon.Width - 560, mon.Height - 260, 560, 260), shot.PixelFormat))
                corner.Save(Path.Combine(dir, "komunikat-blad.png"));
        }
        catch (Exception ex) { report.AppendLine(ex.ToString()); }
        File.WriteAllText(Path.Combine(dir, "zaznaczenie-test.txt"), report.ToString());
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task TestEffectsAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new System.Text.StringBuilder();
        string? session = null;
        try
        {
            var mon = MonitorInfo.GetAll().First();
            // obszar 640×360 na środku monitora
            var region = new CaptureRegion(mon, mon.Left + mon.Width / 2 - 480, mon.Top + mon.Height / 2 - 270, 960, 540);
            var s = new AppSettings { RecordSystemAudio = false, RecordMicrophone = false, ShowCursor = false, RecordFps = 30,
                EffectCursor = true, EffectClicks = true, EffectKeys = true, HighlightColor = "#FFD400", HighlightSize = 48 };
            session = TempFiles.NewSession();
            using var rec = new ScreenRecorder(region, s, session);
            await rec.StartAsync();
            var fx = new RecordingEffects(region, s);
            fx.Start();
            report.AppendLine($"haki założone: {fx.HooksInstalled}");
            int cx = region.X + 200, cy = region.Y + 270;
            fx.TestMoveHighlight(cx, cy);
            await Task.Delay(500);
            fx.TestKeys("Ctrl + Shift + S");
            fx.TestKeys("Ctrl + C");
            fx.TestKeys("Ctrl + V");
            fx.TestKeys("Ctrl + V");
            fx.TestKeys("Ctrl + V");
            for (int i = 0; i < 12; i++) { fx.TestClick(region.X + 700, region.Y + 150); await Task.Delay(100); } // pierścienie
            await Task.Delay(200);
            fx.Dispose();
            report.AppendLine($"po zakończeniu haki zdjęte: {!fx.HooksInstalled}");
            var file = await rec.StopAsync();
            // klatka ~0,65 s po starcie efektów: podświetlenie + pierścień + klawisze
            var frame = Path.Combine(dir, "efekty-klatka.png");
            var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-hide_banner", "-loglevel", "error", "-sseof", "-0.6", "-i", file, "-frames:v", "1", frame });
            report.AppendLine($"klatka z nagrania: {(File.Exists(frame) ? "zapisana" : "BRAK " + r.StdErr)}");
        }
        catch (Exception ex) { report.AppendLine(ex.ToString()); }
        finally { if (session != null) TempFiles.DeleteSession(session); }
        File.WriteAllText(Path.Combine(dir, "efekty-test.txt"), report.ToString());
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task TestFocusAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new System.Text.StringBuilder();
        var start = FocusGuard.GetForegroundWindow();
        log.AppendLine($"aktywne okno na starcie: {start} ({DateTime.Now:HH:mm:ss.fff})");
        var changes = 0;
        var watch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        watch.Tick += (_, _) =>
        {
            var fg = FocusGuard.GetForegroundWindow();
            if (fg != start)
            {
                changes++;
                var sbt = new System.Text.StringBuilder(256);
                ScreenGrab.GetWindowText(fg, sbt, 256);
                ScreenGrab.GetWindowThreadProcessId(fg, out var pid);
                string proc = ""; try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
                log.AppendLine($"  ZMIANA fokusu na {fg} „{sbt}” ({proc}) ({DateTime.Now:HH:mm:ss.fff})");
                start = fg;
            }
        };
        watch.Start();
        try
        {
            async Task WaitRecording(int timeoutMs)
            {
                for (int t = 0; t < timeoutMs && !_main!.TestIsRecording; t += 50) await Task.Delay(50);
            }

            // 1) Ctrl+Shift+R: nakładka zaznaczania → „Nagraj” (Enter) → odliczanie → nagrywanie → stop (odrzucone)
            _main!.TestHotkey(Nagrywarka.MainWindow.RecordMode.Select);
            await Task.Delay(700);
            RegionSelector.TestSetSelection(new Rect(400, 300, 640, 360));
            await Task.Delay(300);
            RegionSelector.TestConfirmActive();
            await WaitRecording(8000);
            log.AppendLine($"[Ctrl+Shift+R] nagrywa: {_main.TestIsRecording} ({DateTime.Now:HH:mm:ss.fff})");
            await Task.Delay(1500);
            _main.TestStop(false);
            await Task.Delay(2500);

            // 2) Ctrl+Shift+F: od razu cały ekran
            _main.TestHotkey(Nagrywarka.MainWindow.RecordMode.FullScreen);
            await WaitRecording(8000);
            log.AppendLine($"[Ctrl+Shift+F] nagrywa: {_main.TestIsRecording} ({DateTime.Now:HH:mm:ss.fff})");
            await Task.Delay(1500);
            _main.TestStop(false);
            await Task.Delay(2500);

            // 3) Ctrl+Shift+L: ostatni obszar (cały ekran z punktu 2)
            _main.TestHotkey(Nagrywarka.MainWindow.RecordMode.LastRegion);
            await WaitRecording(8000);
            log.AppendLine($"[Ctrl+Shift+L] nagrywa: {_main.TestIsRecording} ({DateTime.Now:HH:mm:ss.fff})");
            await Task.Delay(1000);
            _main.TestStop(false);
            await Task.Delay(2500);
        }
        catch (Exception ex) { log.AppendLine(ex.ToString()); }
        watch.Stop();
        log.AppendLine($"zmian aktywnego okna: {changes}  (koniec {DateTime.Now:HH:mm:ss.fff})");
        File.WriteAllText(Path.Combine(dir, "fokus-test.txt"), log.ToString());
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task TestGameAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new System.Text.StringBuilder();
        void L(string s) => log.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {s}");
        try
        {
            var game = ScreenGrab.FindWindow(null, "Udawana gra (test Nagrywarki)");
            L($"okno gry: {game}");
            if (game == IntPtr.Zero) throw new InvalidOperationException("brak okna udawanej gry");
            FocusGuard.ForceForeground(game);
            await Task.Delay(1200);
            L($"gra aktywna: {FocusGuard.GetForegroundWindow() == game}; gra trzyma mysz: {FocusGuard.GameHoldsMouse(out var why)} ({why})");

            // 1) Ctrl+Shift+R
            _main!.TestHotkey(Nagrywarka.MainWindow.RecordMode.Select);
            await Task.Delay(1200);
            L($"nakładka przejęła mysz: {RegionSelector.LastGrabReason != null}; mysz nadal trzymana: {FocusGuard.GameHoldsMouse(out var why2)} ({why2})");

            // 2) prawdziwe przeciągnięcie 500,400 → 1100,800
            ScreenGrab.SetCursorPos(500, 400); await Task.Delay(80);
            ScreenGrab.mouse_event(0x0002, 0, 0, 0, IntPtr.Zero); await Task.Delay(60);
            for (int i = 1; i <= 12; i++) { ScreenGrab.SetCursorPos(500 + 50 * i, 400 + 33 * i); await Task.Delay(25); }
            ScreenGrab.SetCursorPos(1100, 800); await Task.Delay(60);
            ScreenGrab.mouse_event(0x0004, 0, 0, 0, IntPtr.Zero); await Task.Delay(400);
            L($"po przeciągnięciu: {RegionSelector.TestState()}; nagrywa: {_main.TestIsRecording}");

            // 3) kliknięcie bez przeciągania poza zaznaczeniem → cały monitor do edycji, bez startu nagrywania
            ScreenGrab.SetCursorPos(1800, 1100); await Task.Delay(80);
            ScreenGrab.mouse_event(0x0002, 0, 0, 0, IntPtr.Zero); await Task.Delay(60);
            ScreenGrab.mouse_event(0x0004, 0, 0, 0, IntPtr.Zero); await Task.Delay(600);
            L($"po kliknięciu: {RegionSelector.TestState()}; nagrywa: {_main.TestIsRecording}");

            // 4) Esc (gra NIE powinna go dostać) → anulowanie, fokus wraca do gry
            ScreenGrab.keybd_event(0x1B, 0, 0, IntPtr.Zero); await Task.Delay(40);
            ScreenGrab.keybd_event(0x1B, 0, 2, IntPtr.Zero); await Task.Delay(1200);
            L($"po Esc: nakładki zamknięte: {RegionSelector.TestState().Length == 0}; nagrywa: {_main.TestIsRecording}; fokus wrócił do gry: {FocusGuard.GetForegroundWindow() == game}");
            ScreenGrab.PostMessage(game, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) { L(ex.ToString()); }
        File.WriteAllText(Path.Combine(dir, "gra-test.txt"), log.ToString());
        _tray?.Dispose();
        Environment.Exit(0);
    }

    public void ExitApp()
    {
        _tray?.Dispose();
        _tray = null;
        _main?.CloseForReal();
        Shutdown();
    }

    public void ShowTrayHint(string text) => _tray?.ShowBalloon(text);

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _tray = null;
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        try
        {
            DarkDialog.ShowModal(DarkDialog.ActiveOwner(), e.Exception.Message + "\n\nSzczegóły:\n" + e.Exception.GetType().Name +
                " w " + (e.Exception.TargetSite?.Name ?? "?"), "Nagrywarka – nieoczekiwany błąd", DialogKind.Error);
        }
        catch
        {
            MessageBox.Show(e.Exception.ToString(), "Nagrywarka – nieoczekiwany błąd", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

internal static class ScreenGrab
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? cls, string title);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder sb, int n);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
}