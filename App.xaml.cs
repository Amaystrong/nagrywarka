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
    /// <summary>Testy: kopiowanie do schowka tylko zapisywane w logu (schowek użytkownika nietknięty).</summary>
    public static bool NoClipboard { get; private set; }
    /// <summary>
    /// Testy (tylko Debug): WSZYSTKIE dane programu w osobnym folderze %TEMP%\Nagrywarka-testy – ustawienia, log, pliki
    /// tymczasowe, ostatnie nagrania, powtórka. null = prawdziwe foldery użytkownika (zwykły program).
    /// </summary>
    internal static string? TestDataRoot { get; private set; }

    /// <summary>Kopia testowa uruchomiona obok zainstalowanego programu (tylko Debug).</summary>
    private static bool SideBySide { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 2.1.0: deinstalator / RunOnce / instalator – tylko przywrócenie powiadomień po przerwanym nagraniu, bez okien
        if (e.Args.Any(a => a.Equals("--przywroc-powiadomienia", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var g = new NotificationGuard(new RegistryNotificationStore(), NotificationGuard.DefaultMarkerPath, null);
                Log.Write("powiadomienia (--przywroc-powiadomienia): " + g.RecoverIfNeeded());
            }
            catch (Exception ex) { Log.Write("powiadomienia: przywracanie nie wyszło – " + ex.Message); }
            // 2.2.0: to samo dla głośności aplikacji („bez odsłuchu”) – RunOnce przy logowaniu, deinstalator
            try { Log.Write("bez odsłuchu (--przywroc-powiadomienia): " + AppSilencer.Recover(AppSilencer.DefaultMarkerPath)); }
            catch (Exception ex) { Log.Write("bez odsłuchu: przywracanie nie wyszło – " + ex.Message); }
            Shutdown();
            return;
        }
#if DEBUG
        Mark("OnStartup: początek");
        TestMode = e.Args.Any(a => (a.StartsWith("--test", StringComparison.OrdinalIgnoreCase) && !a.Equals("--test-powtorka", StringComparison.OrdinalIgnoreCase) && !a.Equals("--test-wyjscie", StringComparison.OrdinalIgnoreCase))
            || a.Equals("--zrzut", StringComparison.OrdinalIgnoreCase) || a.Equals("--edytor", StringComparison.OrdinalIgnoreCase));
        // żaden test nie dotyka schowka użytkownika (2.0.0: --test-klik nadpisywał go plikiem testowym)
        NoClipboard = e.Args.Any(a => a.StartsWith("--test", StringComparison.OrdinalIgnoreCase));
        // testy bez okien (--test-170) działają obok zainstalowanej Nagrywarki: własny mutex, bez autostartu i bez „pokaż okno”
        SideBySide = e.Args.Any(a => a.Equals("--test-170", StringComparison.OrdinalIgnoreCase) || a.Equals("--test-pamiec", StringComparison.OrdinalIgnoreCase) || a.Equals("--test-wyglad", StringComparison.OrdinalIgnoreCase) || a.Equals("--test-klik", StringComparison.OrdinalIgnoreCase));
        if (e.Args.Any(a => a.StartsWith("--test", StringComparison.OrdinalIgnoreCase) || a.Equals("--zrzut", StringComparison.OrdinalIgnoreCase) || a.Equals("--edytor", StringComparison.OrdinalIgnoreCase)))
        {
            var realSettings = AppSettings.FilePath;
            var realTemp = TempFiles.Root;
            var realLog = Log.FilePath;
            TestDataRoot = Path.Combine(Path.GetTempPath(), "Nagrywarka-testy");
            Directory.CreateDirectory(TestDataRoot);
            // ustawienia testów = kopia ustawień użytkownika (ten sam wygląd i skróty), ale zapisy idą do kopii
            if (File.Exists(realSettings)) File.Copy(realSettings, AppSettings.FilePath, true);
            // bezpiecznik: test nigdy nie startuje na prawdziwych danych
            if (string.Equals(AppSettings.FilePath, realSettings, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFullPath(TempFiles.Root), Path.GetFullPath(realTemp), StringComparison.OrdinalIgnoreCase)
                || string.Equals(Log.FilePath, realLog, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("Test odmówił startu: dane testowe wskazują na prawdziwe foldery Nagrywarki.", "Nagrywarka – test");
                Environment.Exit(3);
            }
            SideBySide = true; // osobne dane = może działać obok zainstalowanego programu
        }
#endif
#if DEBUG
        // tryb testowy (--test-…): każda kopia osobno, nigdy nie budzi innej (zwłaszcza prawdziwej Nagrywarki)
        bool testRun = e.Args.Any(a => a.StartsWith("--test-", StringComparison.OrdinalIgnoreCase));
        _mutex = new Mutex(true, testRun ? $"{MutexName}_test_{Environment.ProcessId}" : SideBySide ? MutexName + "_test" : MutexName, out _ownsMutex);
#else
        _mutex = new Mutex(true, MutexName, out _ownsMutex);
#endif
        if (!_ownsMutex)
        {
            // Program już działa (np. w zasobniku) – pokaż jego okno i zakończ tę kopię.
            try
            {
#if DEBUG
                if (SideBySide) { Shutdown(); return; } // kopia testowa nie pokazuje okna innej kopii
#endif
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        // 2.1.0: najpierw (przed wszystkim innym) przywrócenie powiadomień, gdyby poprzednie nagranie skończyło się awarią
        // albo brakiem prądu. W testach – zawsze udawany rejestr (prawdziwego ustawienia użytkownika testy nie dotykają).
        try
        {
            NotificationGuard.Current = new NotificationGuard(
                TestMode ? new FakeNotificationStore() : new RegistryNotificationStore(), NotificationGuard.DefaultMarkerPath,
                TestMode || Environment.ProcessPath is not { } exe ? null : $"\"{exe}\" --przywroc-powiadomienia");
            var rec = NotificationGuard.Current.RecoverIfNeeded();
            if (rec != "brak znacznika") Log.Write("powiadomienia: " + rec);
        }
        catch (Exception ex) { Log.Write("powiadomienia: " + ex.Message); }
        SessionEnding += (_, _) => { NotificationGuard.Current?.End(); AppSilencer.StopAll(); }; // wylogowanie / zamknięcie Windows w trakcie nagrania
        // 2.2.0: głośność aplikacji po „bez odsłuchu”, które nie skończyło się normalnie (awaria, brak prądu)
        try
        {
            var vr = AppSilencer.Recover(AppSilencer.DefaultMarkerPath);
            if (vr != "brak znacznika") Log.Write("bez odsłuchu: " + vr);
            AppSilencer.StartWatcher(AppSilencer.DefaultMarkerPath, m => Log.Write("bez odsłuchu: " + m));
        }
        catch (Exception ex) { Log.Write("bez odsłuchu: " + ex.Message); }

        DispatcherUnhandledException += OnUnhandled;
        FFmpeg.Locate();
        if (!TestMode) RecentFiles.MigrateFromOldLocation(); // 1.7.2: gotowe pliki z powrotem w %TEMP% (jak w 1.6.5)
        TempFiles.Cleanup();
#if DEBUG
        Mark("FFmpeg.Locate + sprzątanie");
#endif
        base.OnStartup(e);

        _main = new MainWindow();
#if DEBUG
        Mark("MainWindow: konstruktor (XAML)");
#endif
        new WindowInteropHelper(_main).EnsureHandle(); // SourceInitialized -> skrót zarejestrowany także przy ukrytym oknie
#if DEBUG
        Mark("MainWindow: uchwyt okna + skrót");
#endif
        if (!SideBySide)
        {
            ApplyInstallerChoices(_main);
            Autostart.Apply(_main.Settings.StartWithWindows);
        }

        var settings = _main.Settings;
        _tray = new TrayIcon(onOpen: _main.ShowFromTray, onRecord: _main.StartRecordingFromAnywhere,
            onCheckUpdates: () => _ = Updater.CheckAsync(settings, manual: true), onExit: ExitApp,
            onReplay: () => _ = _main.SaveReplayAsync(),
            onRecentCopy: () =>
            {
                if (RecentFiles.Latest is not { } r) return;
                RecentFiles.Copy(r);
                Toast.Show(null, true, "Skopiowano do schowka", r.Name);
            },
            onRecentShow: () => { if (RecentFiles.Latest is { } r) RecentFiles.ShowInFolder(r); },
            onRecentSave: () => { if (RecentFiles.Latest is { } r) RecentFiles.SaveAs(r, null, settings.AutoSaveFolder); },
            onSound: _main.ToggleSoundRecording, onSoundReplay: () => _ = _main.SaveSoundReplayAsync());
        _tray.SetRecentAvailable(RecentFiles.Latest != null);
        _tray.SetHotkey(settings.HotkeyLabel);
        _tray.SetReplay(_trayReplay);
        _tray.SetSoundReplay(_traySoundReplay);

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

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SideBySide ? ShowEventName + "_test" : ShowEventName);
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

#if DEBUG
        Mark("OnStartup: okno główne i zasobnik utworzone");
        if (RunTestMode(e)) return; // tryby testowe (tylko kompilacja Debug)
#endif
        if (!e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)))
            _main.Show();
        LogStartupTime();
        FFmpeg.ProbeEncodersInBackground();
    }

    /// <summary>Czas od uruchomienia procesu do gotowości (ikona w zasobniku, skróty) – w log.txt, do porównań wydajności.</summary>
    private void LogStartupTime()
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                Log.Write($"start: {(DateTime.Now - self.StartTime).TotalMilliseconds:0} ms do gotowości");
            }
            catch { }
        }, DispatcherPriority.ApplicationIdle);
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


    public async void ExitApp()
    {
        _tray?.Dispose();
        _tray = null;
        // trwa nagrywanie? zatrzymaj je (bez zapisu) i poczekaj, aż FFmpeg się zamknie
        if (_main != null) await _main.StopRecordingForExitAsync();
        _main?.CloseForReal();
        Shutdown();
    }

    public void ShowTrayHint(string text) => _tray?.ShowBalloon(text);

    public void UpdateTrayHotkey(string label) => _tray?.SetHotkey(label);

    public void UpdateTrayRecent(bool any) => _tray?.SetRecentAvailable(any);

    private string? _trayReplay;
    public void UpdateTrayReplay(string? label) { _trayReplay = label; _tray?.SetReplay(label); }

    private string? _traySoundReplay;
    public void UpdateTraySoundReplay(string? label) { _traySoundReplay = label; _tray?.SetSoundReplay(label); }
    public void UpdateTraySound(bool recording) => _tray?.SetSoundRecording(recording);

    protected override void OnExit(ExitEventArgs e)
    {
        try { NotificationGuard.Current?.End(); } catch { }
        try { AppSilencer.StopAll(); } catch { }
        _tray?.Dispose();
        _tray = null;
        _showEvent?.Dispose();
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        base.OnExit(e);
    }

    /// <summary>Pierwsza metoda Nagrywarki w stosie wywołań (zamiast pomocniczej metody .NET, która rzuciła wyjątek).</summary>
    private static string OurMethod(Exception ex)
    {
        try
        {
            var st = new System.Diagnostics.StackTrace(ex, false);
            foreach (var f in st.GetFrames())
            {
                var m = f.GetMethod();
                var t = m?.DeclaringType;
                if (t?.Namespace != "Nagrywarka") continue;
                var cls = t.Name.StartsWith("<") || t.Name.Contains("DisplayClass") ? t.DeclaringType?.Name ?? t.Name : t.Name;
                var name = m!.Name.StartsWith("<") ? m.Name[1..Math.Max(1, m.Name.IndexOf('>'))] : m.Name;
                return $"{cls}.{name}";
            }
        }
        catch { }
        return ex.TargetSite?.Name ?? "?";
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Write("WYJĄTEK: " + e.Exception);
        e.Handled = true;
        try
        {
            DarkDialog.ShowModal(DarkDialog.ActiveOwner(), e.Exception.Message + "\n\nSzczegóły:\n" + e.Exception.GetType().Name +
                " w " + OurMethod(e.Exception), "Nagrywarka – nieoczekiwany błąd", DialogKind.Error);
        }
        catch
        {
            MessageBox.Show(e.Exception.ToString(), "Nagrywarka – nieoczekiwany błąd", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
