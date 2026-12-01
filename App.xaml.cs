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
            Save(dlg, "okienko.png");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "blad.txt"), ex.ToString()); }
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
