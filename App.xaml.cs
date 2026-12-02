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

    /// <summary>Tryb testowy (--test-…, --zrzut, --edytor): bez powtórki w tle i bez zmian skrótów.</summary>
    public static bool TestMode { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        TestMode = e.Args.Any(a => (a.StartsWith("--test", StringComparison.OrdinalIgnoreCase) && !a.Equals("--test-powtorka", StringComparison.OrdinalIgnoreCase))
            || a.Equals("--zrzut", StringComparison.OrdinalIgnoreCase) || a.Equals("--edytor", StringComparison.OrdinalIgnoreCase));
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
            onCheckUpdates: () => _ = Updater.CheckAsync(settings, manual: true), onExit: ExitApp,
            onReplay: () => _ = _main.SaveReplayAsync());
        _tray.SetHotkey(settings.HotkeyLabel);
        _tray.SetReplay(_trayReplay);

        // Aktualizacje: po 20 s od startu, potem co 12 h.
        var updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        updateTimer.Tick += (_, _) =>
        {
            updateTimer.Interval = TimeSpan.FromHours(12);
            if (settings.CheckUpdates) _ = Updater.CheckAsync(settings, manual: false);
        };
        updateTimer.Start();

        // w tle (bez otwartych okien) co kilka minut oddajemy systemowi niepotrzebną pamięć
        MemoryTrim.Later(15000);
        var trimTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        trimTimer.Tick += (_, _) => MemoryTrim.Later(0);
        trimTimer.Start();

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
            _ = TestEffectsAsync(e.Args[fxIdx + 1], fxIdx + 2 < e.Args.Length ? e.Args[fxIdx + 2] : "Dol");
            return;
        }

        // --test-rysunki "folder" "plik.mp4" – konwersja z rysunkami (przycięcie + 1,5x) i sprawdzenie klatek
        var drIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--test-rysunki", StringComparison.OrdinalIgnoreCase));
        if (drIdx >= 0 && drIdx + 2 < e.Args.Length)
        {
            _ = TestDrawingsAsync(e.Args[drIdx + 1], e.Args[drIdx + 2]);
            return;
        }

        // --test-mysz "folder" "plik.mp4" – edytor + prawdziwe ruchy myszy i klawisze: rysowanie, przesuwanie, rozmiar, tekst
        var msIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--test-mysz", StringComparison.OrdinalIgnoreCase));
        if (msIdx >= 0 && msIdx + 2 < e.Args.Length)
        {
            _ = TestMouseDrawingAsync(e.Args[msIdx + 1], e.Args[msIdx + 2]);
            return;
        }

        // --test-powtorka "folder" – powtórka: skrót, długość N s, zgranie dźwięku z obrazem, użycie CPU / dysku
        var rpIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--test-powtorka", StringComparison.OrdinalIgnoreCase));
        if (rpIdx >= 0 && rpIdx + 1 < e.Args.Length)
        {
            _ = TestReplayAsync(e.Args[rpIdx + 1], useKeys: !e.Args.Contains("bez-klawiszy"));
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
            await Task.Delay(2000);
            ed.TestAddAnnotations();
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
            var monInfo = MonitorInfo.GetAll().First();
            var cw = new CountdownWindow(new CaptureRegion(monInfo, monInfo.Left + 200, monInfo.Top + 200, 800, 450));
            cw.Show(); cw.ShowNumber(2);
            await Task.Delay(500);
            Save(cw, "odliczanie.png");
            cw.Close();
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

    private async Task TestEffectsAsync(string dir, string keyPos = "Dol")
    {
        Directory.CreateDirectory(dir);
        var report = new System.Text.StringBuilder();
        string? session = null;
        try
        {
            var mon = MonitorInfo.GetAll().First();
            // obszar 640×360 na środku monitora
            // obszar 1920×1080 od lewego górnego rogu monitora (jak nagranie w 1080p)
            var region = new CaptureRegion(mon, mon.Left, mon.Top, Math.Min(1920, mon.Width & ~1), Math.Min(1080, mon.Height & ~1));
            var s = new AppSettings { RecordSystemAudio = false, RecordMicrophone = false, ShowCursor = false, RecordFps = 30,
                EffectCursor = true, EffectClicks = true, EffectKeys = true, HighlightColor = "#FFD400", HighlightSize = 48, KeyPosition = keyPos };
            session = TempFiles.NewSession();
            using var rec = new ScreenRecorder(region, s, session);
            await rec.StartAsync();
            var fx = new RecordingEffects(region, s);
            fx.Start();
            report.AppendLine($"haki założone: {fx.HooksInstalled}");
            int cx = region.X + 200, cy = region.Y + 180;
            fx.TestMoveHighlight(cx, cy);
            await Task.Delay(500);
            fx.TestKeys("Ctrl + Shift + S");
            fx.TestKeys("Ctrl + V");
            fx.TestKeys("Ctrl + V");
            for (int i = 0; i < 12; i++) { fx.TestClick(region.X + 440, region.Y + 180); await Task.Delay(100); } // pierścienie
            await Task.Delay(200);
            fx.Dispose();
            report.AppendLine($"po zakończeniu haki zdjęte: {!fx.HooksInstalled}");
            var file = await rec.StopAsync();
            // klatka ~0,65 s po starcie efektów: podświetlenie + pierścień + klawisze
            var frame = Path.Combine(dir, $"efekty-klatka-{keyPos}.png");
            var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-hide_banner", "-loglevel", "error", "-sseof", "-0.6", "-i", file, "-frames:v", "1", frame });
            report.AppendLine($"klatka z nagrania: {(File.Exists(frame) ? "zapisana" : "BRAK " + r.StdErr)}");
        }
        catch (Exception ex) { report.AppendLine(ex.ToString()); }
        finally { if (session != null) TempFiles.DeleteSession(session); }
        File.WriteAllText(Path.Combine(dir, "efekty-test.txt"), report.ToString());
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task TestDrawingsAsync(string dir, string video)
    {
        Directory.CreateDirectory(dir);
        var log = new System.Text.StringBuilder();
        try
        {
            var size = await FFmpeg.GetVideoSizeAsync(video) ?? (1920, 1080);
            var red = System.Windows.Media.Color.FromRgb(0xFF, 0x3B, 0x3B);
            var yellow = System.Windows.Media.Color.FromRgb(0xFF, 0xD4, 0x00);
            var arrow = new Annotation { Kind = AnnotationKind.Arrow, P1 = new Point(300, 300), P2 = new Point(900, 600), Color = red, Thickness = 11, Start = 5, End = 9 };
            var box = new Annotation { Kind = AnnotationKind.Box, P1 = new Point(1100, 200), P2 = new Point(1600, 700), Color = yellow, Thickness = 11, Start = 12, End = 16 };
            var a1 = Path.Combine(dir, "strzalka.png"); arrow.SavePng(a1, size.Item1, size.Item2);
            var b1 = Path.Combine(dir, "ramka.png"); box.SavePng(b1, size.Item1, size.Item2);
            var t1 = new Annotation { Kind = AnnotationKind.Text, P1 = new Point(150, 760), Text = "Montserrat ExtraBold", Color = System.Windows.Media.Colors.White, Start = 5, End = 9 };
            var t2 = new Annotation { Kind = AnnotationKind.Text, P1 = new Point(1000, 820), TextWidth = 420, Text = "Segoe UI z tłem i zawijaniem tekstu", Font = "Segoe", TextBackground = true, Color = yellow, Start = 12, End = 16 };
            var c1 = Path.Combine(dir, "tekst1.png"); t1.SavePng(c1, size.Item1, size.Item2);
            var c2 = Path.Combine(dir, "tekst2.png"); t2.SavePng(c2, size.Item1, size.Item2);
            var pen = new Annotation { Kind = AnnotationKind.Pen, Color = System.Windows.Media.Color.FromRgb(0x3B, 0xD1, 0x6F), Thickness = 11, Start = 5, End = 9 };
            for (int k = 0; k <= 40; k++) pen.Points.Add(new Point(1100 + 12 * k, 300 + 120 * Math.Sin(k / 40.0 * Math.PI * 2)));
            pen.UpdatePenBounds();
            var d1 = Path.Combine(dir, "pedzel.png"); pen.SavePng(d1, size.Item1, size.Item2);
            var overlays = new List<OverlayImage> { new(a1, arrow.Start, arrow.End), new(b1, box.Start, box.End), new(c1, t1.Start, t1.End), new(c2, t2.Start, t2.End), new(d1, pen.Start, pen.End) };

            foreach (var (maxH, label) in new[] { (0, "oryg"), (720, "720p") })
            {
                var outFile = Path.Combine(dir, $"wynik-{label}.mp4");
                var req = new ConvertRequest(video, outFile, 4, 20, TargetPlatform.NoLimit, VideoCodec.H264, false, "30", maxH, 1.5, null, overlays);
                await VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(_ => { }), CancellationToken.None);
                double sc = maxH == 0 ? 1 : 720.0 / size.Item2;
                // czasy wyjściowe: (źródło − 4) / 1,5 → strzałka 0,67–3,33 s, ramka 5,33–8,0 s
                foreach (var (t, expectArrow, expectBox) in new[] { (2.0, true, false), (4.3, false, false), (6.5, false, true) })
                {
                    var png = Path.Combine(dir, $"klatka-{label}-{t:0.0}.png");
                    await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-loglevel", "error", "-ss", FFmpeg.Inv(t), "-i", outFile, "-frames:v", "1", png });
                    using var bmp = new System.Drawing.Bitmap(png);
                    var pa = bmp.GetPixel((int)(600 * sc), (int)(450 * sc));
                    var pb = bmp.GetPixel((int)(1100 * sc), (int)(450 * sc));
                    bool isRed = pa.R > 200 && pa.G < 110 && pa.B < 110;
                    bool isYellow = pb.R > 200 && pb.G > 170 && pb.B < 90;
                    log.AppendLine($"[{label}] t={t:0.0}s  strzałka: {(isRed ? "jest" : "brak")} (oczekiwano {(expectArrow ? "jest" : "brak")})  ramka: {(isYellow ? "jest" : "brak")} (oczekiwano {(expectBox ? "jest" : "brak")})  {(isRed == expectArrow && isYellow == expectBox ? "OK" : "BŁĄD")}");
                }
            }
        }
        catch (Exception ex) { log.AppendLine(ex.ToString()); }
        File.WriteAllText(Path.Combine(dir, "rysunki-test.txt"), log.ToString());
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task TestMouseDrawingAsync(string dir, string video)
    {
        Directory.CreateDirectory(dir);
        var log = new System.Text.StringBuilder();
        var logFile = Path.Combine(dir, "mysz-test.txt");
        File.WriteAllText(logFile, "");
        void L(string s) { var line = $"{DateTime.Now:HH:mm:ss.fff} {s}"; log.AppendLine(line); File.AppendAllText(logFile, line + Environment.NewLine); }
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => File.AppendAllText(logFile, "CRASH: " + ev.ExceptionObject + Environment.NewLine);
        DispatcherUnhandledException += (_, ev) => { File.AppendAllText(logFile, "UI-BŁĄD: " + ev.Exception + Environment.NewLine); ev.Handled = true; };
        EditorWindow? ed = null;
        try
        {
            async Task Click(Point p) { Mouse(p); await Task.Delay(80); ScreenGrab.mouse_event(2, 0, 0, 0, IntPtr.Zero); await Task.Delay(60); ScreenGrab.mouse_event(4, 0, 0, 0, IntPtr.Zero); await Task.Delay(250); }
            async Task DragTo(Point a, Point b)
            {
                Mouse(a); await Task.Delay(100);
                ScreenGrab.mouse_event(2, 0, 0, 0, IntPtr.Zero); await Task.Delay(60);
                for (int i = 1; i <= 15; i++) { Mouse(new Point(a.X + (b.X - a.X) * i / 15, a.Y + (b.Y - a.Y) * i / 15)); await Task.Delay(20); }
                await Task.Delay(60);
                ScreenGrab.mouse_event(4, 0, 0, 0, IntPtr.Zero); await Task.Delay(300);
            }
            static void Mouse(Point p) => ScreenGrab.SetCursorPos((int)Math.Round(p.X), (int)Math.Round(p.Y));
            async Task Key(byte vk, bool shift = false)
            {
                if (shift) ScreenGrab.keybd_event(0x10, 0, 0, IntPtr.Zero);
                ScreenGrab.keybd_event(vk, 0, 0, IntPtr.Zero); await Task.Delay(30);
                ScreenGrab.keybd_event(vk, 0, 2, IntPtr.Zero);
                if (shift) ScreenGrab.keybd_event(0x10, 0, 2, IntPtr.Zero);
                await Task.Delay(60);
            }

            if (video == "nagraj")
            {
                // PRAWDZIWE nagranie jak u Marcina: skrót → zaznaczenie obszaru 2384×1224 myszą → Enter → 2-1 → ~3 s → skrót (stop) → edytor
                L("nagranie: skrót");
                _main!.TestHotkey();
                await Task.Delay(1200);
                await DragTo(new Point(88, 84), new Point(88 + 2384, 84 + 1224));
                await Task.Delay(400);
                void BarLog(string what)
                {
                    if (RegionSelector.TestBar() is not { } t) { L($"pasek „Nagraj” ({what}): brak"); return; }
                    double dc = (t.Bar.X + t.Bar.Width / 2) - (t.Sel.X + t.Sel.Width / 2);
                    string where = t.Bar.Bottom <= t.Sel.Top ? "nad" : t.Bar.Top >= t.Sel.Bottom ? "pod" : "w środku";
                    L($"pasek „Nagraj” ({what}): zaznaczenie {t.Sel.X:0},{t.Sel.Y:0} {t.Sel.Width:0}×{t.Sel.Height:0}, pasek {t.Bar.X:0},{t.Bar.Y:0} {t.Bar.Width:0}×{t.Bar.Height:0} – {where} zaznaczeniem, przesunięcie od środka {dc:0} px");
                }
                BarLog("duże zaznaczenie");
                // mniejsze zaznaczenie w środku ekranu, potem przeciągnięcie go myszą do góry – pasek ma jechać razem z nim
                RegionSelector.TestSetSelection(new Rect(500, 350, 400, 260));
                await Task.Delay(300);
                BarLog("małe zaznaczenie w środku");
                if (RegionSelector.TestBar() is { } t0)
                {
                    var c = new Point(t0.Sel.X + t0.Sel.Width / 2, t0.Sel.Y + t0.Sel.Height / 2);
                    await DragTo(c, new Point(c.X + 200, c.Y - (t0.Sel.Y + 10)));
                    BarLog("po przesunięciu pod górną krawędź");
                }
                await DragTo(new Point(88, 84), new Point(88 + 2384, 84 + 1224)); // nowe zaznaczenie zastępuje (poza obecnym)
                await Task.Delay(300);
                await Key(0x0D); // Nagraj
                L("nagranie: Enter – odliczanie");
                await Task.Delay(2600 + 1500);
                var tb = Windows.OfType<RecordingToolbar>().FirstOrDefault();
                if (tb != null)
                {
                    var tl = tb.PointToScreen(new Point(0, 0));
                    L($"pasek nagrywania: {tl.X:0},{tl.Y:0} {tb.ActualWidth * (tb.PointToScreen(new Point(1, 0)).X - tl.X):0} px szer.; środek obszaru x={88 + 2384 / 2}");
                }
                await Task.Delay(1500);
                _main.TestHotkey(); // stop
                L("nagranie: stop");
                for (int i = 0; i < 100 && ed == null; i++) { await Task.Delay(200); ed = Windows.OfType<EditorWindow>().FirstOrDefault(); }
                if (ed == null) throw new InvalidOperationException("edytor nie otworzył się po nagraniu");
                await Task.Delay(3000);
            }
            else
            {
                var session = TempFiles.NewSession();
                var copy = Path.Combine(session, "nagranie.mp4");
                File.Copy(video, copy, true);
                ed = new EditorWindow(copy, session, _main!.Settings);
                ed.Show();
                ed.Activate();
                await Task.Delay(3000);
            }
            var probe = ed.TestProbe();
            L($"edytor gotowy; rozmiar wideo {probe.VideoW}×{probe.VideoH}; stan okna {ed.WindowState}");

            // 1) narzędzie Strzałka – kliknięcie przycisku na pasku, potem przeciągnięcie na podglądzie
            await Click(ed.TestToolButton(1));
            L($"po kliknięciu „Strzałka”: narzędzie = {ed.TestTool}");
            await DragTo(ed.TestPreviewPoint(0.2, 0.3), ed.TestPreviewPoint(0.5, 0.6));
            L($"po przeciągnięciu: rysunków {ed.TestCount}, ostatni: {ed.TestDescribe(^1)}");

            // 2) Ramka – klawisz R, przeciągnięcie
            await Key(0x52);
            L($"po klawiszu R: narzędzie = {ed.TestTool}");
            await DragTo(ed.TestPreviewPoint(0.6, 0.2), ed.TestPreviewPoint(0.85, 0.55));
            L($"po przeciągnięciu: rysunków {ed.TestCount}, ostatni: {ed.TestDescribe(^1)}");

            // 3) przesuwanie strzałki za linię – przy aktywnym narzędziu Ramka
            var before = ed.TestDescribe(0);
            await DragTo(ed.TestVideoToScreen(ed.TestMidpoint(0)), new Point(ed.TestVideoToScreen(ed.TestMidpoint(0)).X + 60, ed.TestVideoToScreen(ed.TestMidpoint(0)).Y + 40));
            L($"przesunięcie strzałki: przed {before} → po {ed.TestDescribe(0)}; rysunków {ed.TestCount}");

            // 4) zmiana rozmiaru ramki – prawy dolny róg
            var boxBefore = ed.TestDescribe(1);
            await Click(ed.TestVideoToScreen(ed.TestMidpointOfEdge(1))); // zaznacz ramkę (klik w krawędź)
            var corner = ed.TestVideoToScreen(ed.TestCorner(1));
            await DragTo(corner, new Point(corner.X + 50, corner.Y + 30));
            L($"rozmiar ramki: przed {boxBefore} → po {ed.TestDescribe(1)}");

            // 5) tekst – T, kliknięcie, wpisanie „Test”, Enter
            await Key(0x54);
            L($"po klawiszu T: narzędzie = {ed.TestTool}");
            await Click(ed.TestPreviewPoint(0.1, 0.8));
            L($"pole tekstu widoczne: {ed.TestTextEditorVisible}");
            foreach (var ch in new byte[] { 0x54, 0x45, 0x53, 0x54 }) await Key(ch);
            await Key(0x0D);
            L($"po Enter: rysunków {ed.TestCount}, ostatni: {ed.TestDescribe(^1)}");

            // 6) podwójne kliknięcie w tekst – edycja, Esc
            var tp = ed.TestVideoToScreen(ed.TestMidpoint(ed.TestCount - 1));
            Mouse(tp); await Task.Delay(100);
            for (int k = 0; k < 2; k++) { ScreenGrab.mouse_event(2, 0, 0, 0, IntPtr.Zero); await Task.Delay(40); ScreenGrab.mouse_event(4, 0, 0, 0, IntPtr.Zero); await Task.Delay(60); }
            await Task.Delay(300);
            L($"podwójne kliknięcie w tekst → pole edycji: {ed.TestTextEditorVisible}");
            await Key(0x1B);
            L($"po Esc: tekst bez zmian: {ed.TestDescribe(^1)}");

            // 6b) poszerzanie pola tekstu – prawy uchwyt w lewo (zawijanie)
            await Click(ed.TestVideoToScreen(ed.TestMidpoint(ed.TestCount - 1))); // zaznacz tekst
            var rh = ed.TestVideoToScreen(ed.TestTextRightHandle(ed.TestCount - 1));
            await DragTo(rh, new Point(rh.X + 80, rh.Y));
            L($"szerokość pola tekstu po przeciągnięciu uchwytu: {ed.TestTextWidth(ed.TestCount - 1):0} px wideo");

            // 6c) puste pole tekstu: T, klik, Esc → nie zostaje; T, klik, klik obok → nie zostaje; cofnij bez zmian
            int cnt = ed.TestCount, und = ed.TestUndoCount;
            await Key(0x54);
            await Click(ed.TestPreviewPoint(0.7, 0.85));
            await Key(0x1B);
            await Click(ed.TestPreviewPoint(0.4, 0.9));
            await Click(ed.TestPreviewPoint(0.9, 0.1));
            await Key(0x0D);
            L($"puste pola tekstu: rysunków {cnt} → {ed.TestCount}, wpisów Cofnij {und} → {ed.TestUndoCount}");

            // 6d) samo kliknięcie Strzałką i Ramką → kształt domyślnej wielkości
            int c2 = ed.TestCount;
            await Key(0x41);
            await Click(ed.TestPreviewPoint(0.45, 0.4));
            L($"kliknięcie Strzałką: rysunków {c2} → {ed.TestCount}, ostatni: {ed.TestDescribe(^1)}");
            await Key(0x52);
            await Click(ed.TestPreviewPoint(0.25, 0.75));
            L($"kliknięcie Ramką: rysunków → {ed.TestCount}, ostatni: {ed.TestDescribe(^1)}");

            // 6e) pozycja na samym końcu filmu – nowy rysunek musi być widoczny i mieścić się w filmie
            ed.TestSeekEnd();
            await Task.Delay(300);
            await Key(0x41);
            await DragTo(ed.TestPreviewPoint(0.1, 0.1), ed.TestPreviewPoint(0.3, 0.3));
            L($"na końcu filmu (pozycja {ed.TestPosition:0.00}s): ostatni {ed.TestDescribe(^1)}, widoczny teraz: {ed.TestVisibleNow(^1)}");

            // 6f) pędzel: P, łuk prowadzony myszą (przytrzymany przycisk), potem przesunięcie za linię
            await Key(0x50);
            int c3 = ed.TestCount;
            var startP = ed.TestPreviewPoint(0.15, 0.55);
            Mouse(startP); await Task.Delay(100);
            ScreenGrab.mouse_event(2, 0, 0, 0, IntPtr.Zero); await Task.Delay(50);
            for (int k = 1; k <= 30; k++)
            {
                double t = k / 30.0;
                Mouse(ed.TestPreviewPoint(0.15 + 0.3 * t, 0.55 - 0.25 * Math.Sin(t * Math.PI))); await Task.Delay(15);
            }
            ScreenGrab.mouse_event(4, 0, 0, 0, IntPtr.Zero); await Task.Delay(300);
            L($"pędzel: rysunków {c3} → {ed.TestCount}, ostatni {ed.TestDescribe(^1)}, punktów {ed.TestPenPoints(^1)}");
            var pp = ed.TestVideoToScreen(ed.TestPenPoint(^1, ed.TestPenPoints(^1) / 2));
            var before2 = ed.TestDescribe(^1);
            await DragTo(pp, new Point(pp.X + 40, pp.Y + 60));
            L($"pędzel przesunięty: {before2} → {ed.TestDescribe(^1)}; rysunków {ed.TestCount}");

            // 6g) pędzel: pociągnięcia zaczęte wolno i szybko w różnych kierunkach – bez haczyka na starcie
            await Key(0x50);
            foreach (var (sx, sy, dx, dy, slow) in new[] { (0.2, 0.2, 1.0, 0.0, true), (0.6, 0.3, -1.0, 0.6, false), (0.4, 0.7, 0.3, -1.0, true), (0.8, 0.8, -1.0, -0.4, false) })
            {
                var s0 = ed.TestPreviewPoint(sx, sy);
                Mouse(s0); await Task.Delay(80);
                ScreenGrab.mouse_event(2, 0, 0, 0, IntPtr.Zero); await Task.Delay(30);
                for (int k = 1; k <= 25; k++)
                {
                    double step = slow ? (k < 6 ? 1.5 : 6) : 14;
                    s0 = new Point(s0.X + dx * step, s0.Y + dy * step);
                    Mouse(s0); await Task.Delay(slow ? 25 : 8);
                }
                ScreenGrab.mouse_event(4, 0, 0, 0, IntPtr.Zero); await Task.Delay(250);
                L($"pędzel ({(slow ? "wolno" : "szybko")}, kierunek {dx},{dy}): rysunków {ed.TestCount}, ostatni {ed.TestDescribe(^1).Split('“')[0]}, punktów {ed.TestPenPoints(^1)}, haczyk na starcie: {(ed.TestPenHook(^1) ? "TAK" : "nie")}");
            }
            // kropka – samo kliknięcie pędzlem
            int cd = ed.TestCount;
            await Click(ed.TestPreviewPoint(0.5, 0.5));
            L($"klik pędzlem: rysunków {cd} → {ed.TestCount} (kropka)");

            // 6h) zmiana rozmiaru czcionki W TRAKCIE edycji tekstu – jedna warstwa
            await Key(0x54);
            await Click(ed.TestPreviewPoint(0.55, 0.15));
            foreach (var ch in new byte[] { 0x41, 0x42, 0x43 }) await Key(ch);
            double f0 = ed.TestEditorFontSize;
            await Click(ed.TestFontUpButton()); await Click(ed.TestFontUpButton()); await Click(ed.TestFontUpButton());
            L($"rozmiar w trakcie edycji: pole edycji {f0:0.0} → {ed.TestEditorFontSize:0.0} px, edycja trwa: {ed.TestTextEditorVisible}, rysunek pod spodem ukryty: {ed.TestEditingHidden}");

            // 6i) suwak rozmiaru: klik w liczbę → okienko z suwakiem, przeciąganie zmienia tekst na żywo, Esc zamyka
            await Click(ed.TestFontSizeBoxPoint());
            L($"suwak: okienko otwarte po kliknięciu: {ed.TestFontPopupOpen}, rozmiar {ed.TestFontSizeText}");
            if (ed.TestFontPopupOpen)
            {
                var from = ed.TestFontSliderPoint((int.Parse(ed.TestFontSizeText) - 8) / 192.0);
                var to = ed.TestFontSliderPoint(0.6);
                Mouse(from); await Task.Delay(100);
                ScreenGrab.mouse_event(2, 0, 0, 0, IntPtr.Zero); await Task.Delay(60);
                var seen = new List<string>();
                for (int k = 1; k <= 20; k++)
                {
                    Mouse(new Point(from.X + (to.X - from.X) * k / 20, from.Y)); await Task.Delay(30);
                    if (k % 5 == 0) seen.Add($"{ed.TestFontSizeText}/{ed.TestEditorFontSize:0}px");
                }
                ScreenGrab.mouse_event(4, 0, 0, 0, IntPtr.Zero); await Task.Delay(300);
                L($"suwak w trakcie przeciągania (pkt/pole edycji): {string.Join(", ", seen)}; edycja trwa: {ed.TestTextEditorVisible}");
                await Key(0x1B);
                L($"po Esc: okienko otwarte: {ed.TestFontPopupOpen}, edycja tekstu trwa: {ed.TestTextEditorVisible}, rozmiar {ed.TestFontSizeText}");
                await Click(ed.TestFontSizeBoxPoint());
                await Click(ed.TestPreviewPoint(0.98, 0.02)); // klik obok zamyka okienko
                L($"klik obok: okienko otwarte: {ed.TestFontPopupOpen}");
            }
            await Key(0x0D);
            L($"po Enter: ostatni {ed.TestDescribe(^1)}");

            // 7) okno zmaksymalizowane, odtwarzanie w trakcie – rysowanie strzałki
            ed.WindowState = WindowState.Maximized;
            await Task.Delay(1200);
            await Key(0x41); // A
            await Key(0x20); // Spacja – odtwarzanie
            await Task.Delay(500);
            int n0 = ed.TestCount;
            await DragTo(ed.TestPreviewPoint(0.3, 0.2), ed.TestPreviewPoint(0.6, 0.45));
            L($"zmaksymalizowane + odtwarzanie: rysunków {n0} → {ed.TestCount}, ostatni: {ed.TestDescribe(^1)}");

            ed.TestSnapshot(Path.Combine(dir, "edytor-po-tescie.png"));
        }
        catch (Exception ex) { L(ex.ToString()); }
        L("koniec testu");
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

    public void UpdateTrayHotkey(string label) => _tray?.SetHotkey(label);

    private string? _trayReplay;
    public void UpdateTrayReplay(string? label) { _trayReplay = label; _tray?.SetReplay(label); }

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
        Log.Write("WYJĄTEK: " + e.Exception);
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
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
}