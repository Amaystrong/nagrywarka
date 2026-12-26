using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Nagrywarka;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x5251;
    private readonly AppSettings _settings = AppSettings.Load();
    private bool _loadingUi;
    private bool _busy;
    private bool _exiting;
    private TaskCompletionSource<bool>? _stopTcs; // ustawione w trakcie nagrywania
    private RecordingToolbar? _toolbar;

    public MainWindow()
    {
        InitializeComponent();
        DarkWindow.Apply(this, resizable: false);
        // równoległe części: o jedną sesję kodera mniej, gdy w tle nagrywa powtórka albo trwa nagranie
        VideoConverter.IsCaptureActive = () => _replay?.Running == true || _stopTcs != null;
        WindowTitleBar.Title = Title = $"Nagrywarka {Updater.Current}"; // numer wersji w tytule
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        FillControls();
        SourceInitialized += (_, _) =>
        {
            RegisterHotkey();
            if (!App.TestMode) { RegisterReplayHotkey(); _ = ApplyReplayAsync(); RegisterSoundReplayHotkey(); ApplySoundReplay(); }
            else { UpdateReplayTexts(); UpdateSoundReplayTexts(); }
        };
        Loaded += (_, _) => UpdateStatus();
        InitRecent();
        InitOpenFile();
    }

    // ---------- skrót klawiszowy ----------

    private void RegisterHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        if (!Native.RegisterHotKey(hwnd, HotkeyId, _settings.HotkeyModifiers | Native.MOD_NOREPEAT, _settings.HotkeyKey))
            _hotkeyBusy = true;
        UpdateHotkeyTexts();
    }

    private bool _hotkeyBusy;

    /// <summary>Zmienia skrót od razu (bez restartu). Gdy nowy jest zajęty – wraca do poprzedniego i zwraca false.</summary>
    private bool TryChangeHotkey(uint mods, uint vk)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.UnregisterHotKey(hwnd, HotkeyId);
        if (Native.RegisterHotKey(hwnd, HotkeyId, mods | Native.MOD_NOREPEAT, vk))
        {
            _settings.HotkeyModifiers = mods;
            _settings.HotkeyKey = vk;
            _settings.Save();
            _hotkeyBusy = false;
            UpdateHotkeyTexts();
            return true;
        }
        _hotkeyBusy = !Native.RegisterHotKey(hwnd, HotkeyId, _settings.HotkeyModifiers | Native.MOD_NOREPEAT, _settings.HotkeyKey);
        UpdateHotkeyTexts();
        return false;
    }

    /// <summary>Wszystkie opisy skrótu (okno, ikona w zasobniku) pokazują aktualny skrót.</summary>
    private void UpdateHotkeyTexts()
    {
        var k = _settings.HotkeyLabel;
        HotkeyText.Text = _hotkeyBusy
            ? $"Skrót {k} jest zajęty przez inny program – zmień go niżej albo używaj przycisku."
            : $"{k} – start / stop, działa też przy zamkniętym oknie";
        if (!_capturingHotkey) HotkeyBox.Text = k;
        (Application.Current as App)?.UpdateTrayHotkey(k);
    }

    // ---------- powtórka (ostatnie N sekund) ----------

    private const int ReplayHotkeyId = 0x5254;
    private ReplayBuffer? _replay;
    private bool _replayHotkeyBusy;
    private string? _replayHotkeyNote; // np. „Ctrl+Win+R był zajęty – użyto Ctrl+Win+S”
    private bool _replaySaving;

    internal ReplayBuffer? Replay => _replay;

    private void RegisterReplayHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _replayHotkeyBusy = !Native.RegisterHotKey(hwnd, ReplayHotkeyId, _settings.ReplayHotkeyModifiers | Native.MOD_NOREPEAT, _settings.ReplayHotkeyKey);
        // domyślny Ctrl+Win+R zajęty (np. przez inny program) → zapasowy Ctrl+Win+S
        if (_replayHotkeyBusy && _settings.ReplayHotkeyModifiers == (2 | 8) && _settings.ReplayHotkeyKey == 0x52
            && Native.RegisterHotKey(hwnd, ReplayHotkeyId, 2 | 8 | Native.MOD_NOREPEAT, 0x53))
        {
            _replayHotkeyBusy = false;
            _settings.ReplayHotkeyKey = 0x53;
            _settings.Save();
            _replayHotkeyNote = "Ctrl+Win+R był zajęty przez inny program – użyto Ctrl+Win+S.";
            Log.Write("powtórka: Ctrl+Win+R zajęty → Ctrl+Win+S");
        }
        UpdateReplayTexts();
    }

    private bool TryChangeReplayHotkey(uint mods, uint vk)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.UnregisterHotKey(hwnd, ReplayHotkeyId);
        if (Native.RegisterHotKey(hwnd, ReplayHotkeyId, mods | Native.MOD_NOREPEAT, vk))
        {
            _settings.ReplayHotkeyModifiers = mods;
            _settings.ReplayHotkeyKey = vk;
            _settings.Save();
            _replayHotkeyBusy = false;
            _replayHotkeyNote = null;
            UpdateReplayTexts();
            return true;
        }
        _replayHotkeyBusy = !Native.RegisterHotKey(hwnd, ReplayHotkeyId, _settings.ReplayHotkeyModifiers | Native.MOD_NOREPEAT, _settings.ReplayHotkeyKey);
        UpdateReplayTexts();
        return false;
    }

    private void ReplayHotkeyDefault_Click(object sender, RoutedEventArgs e)
    {
        if (!TryChangeReplayHotkey(2 | 8, 0x52) && !TryChangeReplayHotkey(2 | 8, 0x53))
            _ = DarkDialog.ShowAsync(this, "Domyślne skróty Ctrl+Win+R i Ctrl+Win+S są zajęte przez inny program.", "Nagrywarka – skrót", DialogKind.Warning);
        else if (_settings.ReplayHotkeyKey == 0x53)
        {
            _replayHotkeyNote = "Ctrl+Win+R jest zajęty przez inny program – użyto Ctrl+Win+S.";
            UpdateReplayTexts();
        }
    }

    private async void Replay_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi || !IsInitialized) return;
        int secs = Selected(ReplayLengthBox, 30);
        bool on = ReplayBox.IsChecked == true;
        bool changed = on != _settings.ReplayEnabled || secs != _settings.ReplaySeconds;
        _settings.ReplayEnabled = on;
        _settings.ReplaySeconds = secs;
        _settings.Save();
        if (changed) await ApplyReplayAsync();
    }

    /// <summary>Włącza / wyłącza / restartuje bufor wg ustawień (np. po zmianie długości albo dźwięku).</summary>
    internal async Task ApplyReplayAsync()
    {
        if (_settings.ReplayEnabled)
        {
            if (_replay == null)
            {
                _replay = new ReplayBuffer(_settings);
                _replay.StatusChanged += UpdateReplayTexts;
            }
            await _replay.StartAsync();
        }
        else if (_replay != null)
        {
            await _replay.StopAsync();
        }
        UpdateReplayTexts();
    }

    private void UpdateReplayTexts()
    {
        var k = _settings.ReplayHotkeyLabel;
        if (!_capturingHotkey) ReplayHotkeyBox.Text = k;
        bool active = _settings.ReplayEnabled && _replay?.Running == true;
        string status = !_settings.ReplayEnabled ? "Wyłączona – nic nie jest nagrywane w tle."
            : active ? $"Aktywna: {k} zapisuje ostatnie {_settings.ReplaySeconds} s i otwiera edytor."
            : $"Powtórka: {_replay?.Status ?? "uruchamianie…"}";
        if (_replayHotkeyBusy) status += $"\nSkrót {k} jest zajęty przez inny program – zmień go wyżej.";
        else if (_replayHotkeyNote != null) status += "\n" + _replayHotkeyNote;
        ReplayStatusText.Text = status;
        (Application.Current as App)?.UpdateTrayReplay(active ? $"{k} ({_settings.ReplaySeconds} s)" : null);
    }

    /// <summary>Skrót powtórki: zapisuje ostatnie N s i otwiera edytor (albo od razu konwertuje). Bufor nagrywa dalej.</summary>
    internal async Task SaveReplayAsync()
    {
        if (_replaySaving) return;
        if (_replay == null || !_replay.Running)
        {
            Toast.Show(null, false, "Powtórka jest wyłączona", "Włącz ją w oknie Nagrywarki");
            return;
        }
        _replaySaving = true;
        try
        {
            int secs = _settings.ReplaySeconds;
            var (file, session) = await _replay.SaveAsync(secs);
            var editor = new EditorWindow(file, session, _settings);
            editor.Show();
            editor.Activate();
            Toast.Show(editor, true, $"Zapisano ostatnie {secs} s", "Powtórka otwarta w edytorze");
        }
        catch (Exception ex)
        {
            Log.Write("powtórka: błąd zapisu – " + ex);
            Toast.Show(null, false, "Nie udało się zapisać powtórki", ex.Message.Split('\n')[0]);
        }
        finally { _replaySaving = false; }
    }

    // ---------- zmiana skrótu ----------

    private bool _capturingHotkey;

    private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = true;
        ((TextBox)sender).Text = "Naciśnij nowy skrót…  (Esc = anuluj)";
    }

    private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = false;
        HotkeyBox.Text = _settings.HotkeyLabel;
        ReplayHotkeyBox.Text = _settings.ReplayHotkeyLabel;
        SoundReplayHotkeyBox.Text = _settings.SoundReplayHotkeyLabel;
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        if (key == System.Windows.Input.Key.Escape) { Keyboard_ClearFocus(); return; } // anuluj
        if (key is System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl or System.Windows.Input.Key.LeftShift
            or System.Windows.Input.Key.RightShift or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt
            or System.Windows.Input.Key.LWin or System.Windows.Input.Key.RWin) return; // czekamy na właściwy klawisz

        var m = System.Windows.Input.Keyboard.Modifiers;
        uint mods = 0;
        if (m.HasFlag(System.Windows.Input.ModifierKeys.Alt)) mods |= 1;
        if (m.HasFlag(System.Windows.Input.ModifierKeys.Control)) mods |= 2;
        if (m.HasFlag(System.Windows.Input.ModifierKeys.Shift)) mods |= 4;
        if (m.HasFlag(System.Windows.Input.ModifierKeys.Windows)) mods |= 8;
        bool fkey = key >= System.Windows.Input.Key.F1 && key <= System.Windows.Input.Key.F24;
        if ((mods & (1 | 2 | 8)) == 0 && !fkey)
        {
            ((TextBox)sender).Text = "Dodaj Ctrl, Alt lub Win (albo użyj F1–F24)…";
            return;
        }
        uint vk = (uint)System.Windows.Input.KeyInterop.VirtualKeyFromKey(key);
        var name = AppSettings.HotkeyName(mods, vk);
        bool replay = sender == ReplayHotkeyBox, sound = sender == SoundReplayHotkeyBox;
        var clash = IsAppHotkey(mods, vk, sender); // 1.8.1: trzy skróty – nagrywanie, powtórka, powtórka dźwięku
        bool ok = clash == null && (sound ? TryChangeSoundReplayHotkey(mods, vk) : replay ? TryChangeReplayHotkey(mods, vk) : TryChangeHotkey(mods, vk));
        Keyboard_ClearFocus();
        if (!ok)
            _ = DarkDialog.ShowAsync(this, clash != null
                    ? $"Skrót {name} jest już użyty w Nagrywarce do {clash}."
                    : $"Skrót {name} jest zajęty przez inny program albo system.\nZostaje {(sound ? _settings.SoundReplayHotkeyLabel : replay ? _settings.ReplayHotkeyLabel : _settings.HotkeyLabel)}.",
                "Nagrywarka – skrót", DialogKind.Warning);
    }

    private void Keyboard_ClearFocus()
    {
        System.Windows.Input.FocusManager.SetFocusedElement(this, this);
        System.Windows.Input.Keyboard.Focus(this);
    }

    private void HotkeyDefault_Click(object sender, RoutedEventArgs e)
    {
        if (!TryChangeHotkey(2 | 4, 0x52))
            _ = DarkDialog.ShowAsync(this, "Domyślny skrót Ctrl+Shift+R jest zajęty przez inny program.", "Nagrywarka – skrót", DialogKind.Warning);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            OnHotkey();
        }
        else if (msg == Native.WM_HOTKEY && wParam.ToInt32() == ReplayHotkeyId)
        {
            handled = true;
            _ = SaveReplayAsync();
        }
        else if (msg == Native.WM_HOTKEY && wParam.ToInt32() == SoundReplayHotkeyId)
        {
            handled = true;
            _ = SaveSoundReplayAsync();
        }
        return IntPtr.Zero;
    }

    private void OnHotkey()
    {
        if (_stopTcs != null) _stopTcs.TrySetResult(true);  // nagrywa -> stop
        else if (!_busy)
        {
            _prevForeground = ForeignForeground();         // np. gra – po „Nagraj” oddajemy jej fokus (Esc zamknie menu gry)
            _ = NewRecordingAsync();
        }
    }

    // ---------- praca w tle (zasobnik) ----------

    public AppSettings Settings => _settings;

    /// <summary>Trwa zaznaczanie / nagrywanie / zapis – nie przerywamy tego aktualizacją.</summary>
    public bool IsBusy => _busy || _stopTcs != null || _soundRecording;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void StartRecordingFromAnywhere() => OnHotkey();

#if DEBUG
    /// <summary>Do testów: jak naciśnięcie skrótu nagrywania.</summary>
    internal void TestHotkey() => OnHotkey();
#endif

    // ---------- efekty: kolor i rozmiar podświetlenia ----------

    private static readonly (string Name, string Hex)[] Swatches =
        { ("Żółty", "#FFD400"), ("Niebieski", "#3EA6FF"), ("Zielony", "#3BD16F"), ("Różowy", "#FF5FA8") };

    private void BuildSwatches()
    {
        SwatchPanel.Children.Clear();
        foreach (var (name, hex) in Swatches)
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            bool selected = string.Equals(_settings.HighlightColor, hex, StringComparison.OrdinalIgnoreCase);
            var b = new Button
            {
                Width = 28, Height = 28, Margin = new Thickness(0, 0, 8, 0), ToolTip = name, Cursor = System.Windows.Input.Cursors.Hand,
                Template = SwatchTemplate(color, selected),
            };
            var h = hex;
            b.Click += (_, _) => { _settings.HighlightColor = h; _settings.Save(); BuildSwatches(); };
            SwatchPanel.Children.Add(b);
        }
    }

    private static ControlTemplate SwatchTemplate(System.Windows.Media.Color color, bool selected)
    {
        var t = new ControlTemplate(typeof(Button));
        var e = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
        e.SetValue(System.Windows.Shapes.Shape.FillProperty, new System.Windows.Media.SolidColorBrush(color));
        e.SetValue(System.Windows.Shapes.Shape.StrokeProperty, selected ? System.Windows.Media.Brushes.White : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2B, 0x33)));
        e.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, selected ? 3.0 : 1.0);
        t.VisualTree = e;
        return t;
    }

    private void OpacitySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityText == null) return;
        OpacityText.Text = $"{(int)OpacitySlider.Value}%";
        if (_loadingUi || !IsInitialized) return;
        _settings.HighlightOpacity = (int)OpacitySlider.Value;
        _settings.Save();
    }

    private void SizeSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SizeText == null) return;
        SizeText.Text = $"{(int)SizeSlider.Value} px";
        if (_loadingUi || !IsInitialized) return; // w trakcie InitializeComponent suwak zgłasza wartość minimalną
        _settings.HighlightSize = (int)SizeSlider.Value;
        _settings.Save();
    }

    public void ApplyAutostartChoice(bool enabled)
    {
        _settings.StartWithWindows = enabled;
        _settings.Save();
        _loadingUi = true;
        AutostartBox.IsChecked = enabled;
        _loadingUi = false;
    }

    /// <summary>Przy wyjściu z programu w trakcie nagrywania: zatrzymaj nagranie bez zapisu i poczekaj (maks. 8 s) na sprzątnięcie.</summary>
    internal async Task StopRecordingForExitAsync()
    {
        await StopSoundForExitAsync();
        if (!_busy) return;
        _stopTcs?.TrySetResult(false);
        _toolbar?.CancelCountdown();
        RegionSelector.CancelActive(); // zaznaczanie obszaru jeszcze trwa → anuluj
        for (int i = 0; i < 80 && _busy; i++) await Task.Delay(100);
    }

    public void CloseForReal()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting)
        {
            // X tylko chowa okno – program zostaje w zasobniku, skrót dalej działa.
            e.Cancel = true;
            Hide();
            MemoryTrim.Later(); // w zasobniku program oddaje pamięć po oknie
            if (!_settings.TrayHintShown)
            {
                _settings.TrayHintShown = true;
                _settings.Save();
                (Application.Current as App)?.ShowTrayHint(
                    $"{_settings.HotkeyLabel} dalej nagrywa. Całkiem zamkniesz program z menu ikony obok zegara.");
            }
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Native.UnregisterHotKey(new WindowInteropHelper(this).Handle, HotkeyId);
        Native.UnregisterHotKey(new WindowInteropHelper(this).Handle, ReplayHotkeyId);
        Native.UnregisterHotKey(new WindowInteropHelper(this).Handle, SoundReplayHotkeyId);
        _soundReplay?.Dispose(); // bufor dźwięku znika z pamięci
        _soundReplay = null;
        _replay?.Dispose(); // zatrzymuje FFmpeg i kasuje segmenty powtórki
        _replay = null;
        base.OnClosed(e);
    }

    private void ShowMessage(string text, string caption, DialogKind kind) =>
        _ = DarkDialog.ShowAsync(IsVisible ? this : DarkDialog.ActiveOwner(), text, caption, kind);

    // ---------- nagrywanie ----------

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        _prevForeground = IntPtr.Zero;
        _ = NewRecordingAsync();
    }

    // ---------- fokus okna sprzed skrótu ----------

    private IntPtr _prevForeground;

    /// <summary>Aktywne okno innego programu albo Zero, gdy aktywne jest okno Nagrywarki.</summary>
    private static IntPtr ForeignForeground()
    {
        var h = Native.GetForegroundWindow();
        if (h == IntPtr.Zero) return IntPtr.Zero;
        Native.GetWindowThreadProcessId(h, out var pid);
        return pid == (uint)Environment.ProcessId ? IntPtr.Zero : h;
    }

    private static void RestoreForeground(IntPtr h)
    {
        if (h != IntPtr.Zero && Native.IsWindow(h) && Native.GetForegroundWindow() != h) Native.SetForegroundWindow(h);
    }

    private async Task NewRecordingAsync()
    {
        if (_busy) return;
        if (!FFmpeg.Available)
        {
            FFmpeg.Locate();
            if (!FFmpeg.Available)
            {
                ShowMessage("Nie znaleziono ffmpeg.exe / ffprobe.exe.\nWrzuć je do folderu „ffmpeg” obok programu (albo dodaj do PATH).",
                    "Nagrywarka", DialogKind.Warning);
                UpdateStatus();
                return;
            }
        }

        bool wasVisible = IsVisible && WindowState != WindowState.Minimized;
        _busy = true;
        RecordButton.IsEnabled = false;
        var previousState = WindowState;
        RegionBorderWindow? border = null;
        ScreenRecorder? recorder = null;
        RecordingEffects? effects = null;
        InputLog? input = null;
        string? session = null;
        bool hidNotifications = false;
        AudioPanel? audioPanel = null;
        try
        {
            if (wasVisible)
            {
                WindowState = WindowState.Minimized;
                await Task.Delay(250); // animacja minimalizacji, żeby okno nie trafiło na nakładkę
            }

            // ustawienia z okna głównego to domyślne – przełączniki na pasku „Nagraj” zmieniają tylko kopię dla tego nagrania
            var rec = _settings.CopyForRecording();
            var region = await RegionSelector.SelectAsync(rec, windowModeChanged: on => { _settings.SelectWindowMode = on; _settings.Save(); });
            if (region == null) { Restore(previousState, wasVisible); return; }

            border = new RegionBorderWindow(region);
            border.Show();
            _toolbar = new RecordingToolbar(region);
            _toolbar.Show();

            // obszar zatwierdzony już w zaznaczaniu („● Nagraj”) – od razu odliczanie. Fokus wraca do okna sprzed skrótu
            // (np. gry), żeby Esc zamykał menu gry; odliczanie anuluje tylko ✕ na pasku (pasek nie bierze fokusu ani klawiszy).
            RestoreForeground(_prevForeground);
            if (!await _toolbar.CountdownAsync(2)) { Restore(previousState, wasVisible); return; }

            // 2.1.0: powiadomienia Windows ukryte na czas nagrania (gdy włączone w ustawieniach); powtórki to nie dotyczy
            if (_settings.HideNotificationsWhileRecording && NotificationGuard.Current is { } ng)
            {
                hidNotifications = ng.Begin();
                Log.Write("powiadomienia: " + ng.LastAction);
            }
            session = TempFiles.NewSession();
            recorder = new ScreenRecorder(region, rec, session);
            try
            {
                await recorder.StartAsync();
            }
            catch (Exception ex)
            {
                CloseOverlays(ref border);
                TempFiles.DeleteSession(session);
                Restore(previousState, wasVisible);
                ShowMessage(ex.Message, "Nagrywarka – błąd nagrywania", DialogKind.Error);
                return;
            }

            _stopTcs = new TaskCompletionSource<bool>();
            _toolbar.StopRequested += k => _stopTcs?.TrySetResult(k);
            _toolbar.ShowRecording(() => recorder.Elapsed);
            // 2.2.0: wskaźniki dźwięku i „bez odsłuchu” (gdy dźwięk komputera to jedna aplikacja)
            try
            {
                audioPanel = new AudioPanel(recorder.AudioSources, !rec.RecordSystemAudio, _replay?.Running == true && _settings.RecordSystemAudio);
                _toolbar.AttachAudio(audioPanel);
            }
            catch (Exception ex) { Log.Write("wskaźniki dźwięku: " + ex.Message); }
            // 1.9.0: nagrywane okno zamknięte → koniec nagrania, plik zostaje
            bool windowClosed = false;
            recorder.CaptureEnded += () => Dispatcher.BeginInvoke(() => { windowClosed = true; _stopTcs?.TrySetResult(true); });

            // efekty do poradników (kursor / kliknięcia / klawisze) – tylko w trakcie nagrywania.
            // Tryb okna: okienka efektów nie trafiają do nagrania okna – zapisujemy zdarzenia i wtapiamy je po zatrzymaniu.
            // 2.1.1: także sam kursor (nagranie okna jest bez kursora Windows – dorysowujemy go tylko nad widoczną częścią okna)
            bool burnEffects = region.IsWindow && (RecordingEffects.AnyEnabled(rec) || rec.ShowCursor);
            if (region.IsWindow) Log.Write($"nagrywanie okna: {WindowTarget.Refresh(region.Window)?.ProcessName ?? "?"}, {recorder.OutputSize.Width}x{recorder.OutputSize.Height}, dźwięk: {(rec.RecordSystemAudio ? (ScreenRecorder.AudioAppFor(region, rec) is { Length: > 0 } a ? "aplikacja " + a : "cały komputer") : "wył.")}");
            if (RecordingEffects.AnyEnabled(rec) && !region.IsWindow)
            {
                try { effects = new RecordingEffects(region, rec); effects.Start(); }
                catch { effects?.Dispose(); effects = null; }
            }
            // 1.9.0: pozycje i czasy kliknięć (do płynnego przybliżenia w edytorze)
            try { input = new InputLog(region, recorder.OutputSize.Width, recorder.OutputSize.Height, rec, cursorAndKeys: burnEffects); input.Start(); }
            catch (Exception ex) { Log.Write("kliknięcia: " + ex.Message); input?.Dispose(); input = null; }

            var keep = await _stopTcs.Task;
            _stopTcs = null;
            audioPanel?.Dispose(); // głośność aplikacji wraca od razu po Stop
            audioPanel = null;
            effects?.Dispose();
            effects = null;
            input?.Stop();
            _toolbar.ShowSaving();

            string file;
            try
            {
                file = await recorder.StopAsync();
                if (keep && input != null)
                {
                    double dur = await FFmpeg.GetDurationAsync(file);
                    input.SaveClicks(session, dur, recorder.StopClock);
                    if (burnEffects && EffectsBurner.HasWork(input, rec))
                    {
                        _toolbar.ShowSaving(RecordingEffects.AnyEnabled(rec) ? "Dodaję efekty…" : "Dodaję kursor…");
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var res = await EffectsBurner.BurnAsync(file, input, rec, recorder.StopClock, recorder.EncoderName,
                            new Progress<double>(p => _toolbar?.ShowSaving($"{(RecordingEffects.AnyEnabled(rec) ? "Dodaję efekty…" : "Dodaję kursor…")} {p:P0}")));
                        Log.Write($"efekty w nagraniu okna: {(res.Done ? "dodane" : "pominięte")} ({res.Info}), {sw.ElapsedMilliseconds} ms");
                    }
                }
                if (windowClosed && keep) Toast.Show(null, true, "Nagrywane okno zostało zamknięte", "Nagranie zapisane do tej chwili");
            }
            catch (Exception ex)
            {
                CloseOverlays(ref border);
                TempFiles.DeleteSession(session);
                Restore(previousState, wasVisible);
                ShowMessage(ex.Message, "Nagrywarka – błąd zapisu", DialogKind.Error);
                return;
            }
            CloseOverlays(ref border);

            if (!keep)
            {
                TempFiles.DeleteSession(session);
                Restore(previousState, wasVisible);
                return;
            }

            var editor = new EditorWindow(file, session, _settings);
            editor.Show();
            editor.Activate();
        }
        finally
        {
            if (hidNotifications) { NotificationGuard.Current?.End(); Log.Write("powiadomienia: " + NotificationGuard.Current?.LastAction); }
            _stopTcs = null;
            audioPanel?.Dispose();
            effects?.Dispose(); // haki zawsze zdjęte – także przy błędzie
            input?.Dispose();
            CloseOverlays(ref border);
            recorder?.Dispose();
            _busy = false;
            RecordButton.IsEnabled = true;
        }
    }

    private void CloseOverlays(ref RegionBorderWindow? border)
    {
        border?.Close();
        border = null;
        _toolbar?.Close();
        _toolbar = null;
    }

    private void Restore(WindowState state, bool wasVisible)
    {
        if (!wasVisible) return; // okno było schowane w zasobniku / zminimalizowane – nie wyciągamy go
        WindowState = state == WindowState.Minimized ? WindowState.Normal : state;
        Activate();
    }

    // ---------- ustawienia ----------

    internal static void Fill<T>(ComboBox box, IEnumerable<(string Label, T Value)> items, T selected)
    {
        box.Items.Clear();
        foreach (var (label, value) in items)
        {
            var item = new ComboBoxItem { Content = label, Tag = value };
            box.Items.Add(item);
            if (EqualityComparer<T>.Default.Equals(value, selected)) box.SelectedItem = item;
        }
        if (box.SelectedItem == null && box.Items.Count > 0) box.SelectedIndex = 0;
    }

    internal static T Selected<T>(ComboBox box, T fallback) =>
        box.SelectedItem is ComboBoxItem { Tag: T v } ? v : fallback;

    private void FillControls()
    {
        _loadingUi = true;
        var s = _settings;
        AutostartBox.IsChecked = s.StartWithWindows;
        SystemAudioBox.IsChecked = s.RecordSystemAudio;
        FillAudioSources(false);
        MicBox.IsChecked = s.RecordMicrophone;
        CursorBox.IsChecked = s.ShowCursor;
        HideNotificationsBox.IsChecked = s.HideNotificationsWhileRecording;
        FxCursorBox.IsChecked = s.EffectCursor;
        FxClicksBox.IsChecked = s.EffectClicks;
        FxKeysBox.IsChecked = s.EffectKeys;
        FxAllKeysBox.IsChecked = s.EffectShowAllKeys;
        FxAllKeysBox.IsEnabled = s.EffectKeys;
        SizeSlider.Value = Math.Clamp(s.HighlightSize, 24, 96);
        SizeText.Text = $"{s.HighlightSize} px";
        OpacitySlider.Value = Math.Clamp(s.HighlightOpacity, 10, 60);
        OpacityText.Text = $"{s.HighlightOpacity}%";
        BuildSwatches();
        Fill(KeyPositionBox, new[] { ("Dół", "Dol"), ("Środek", "Srodek"), ("Góra", "Gora") }, s.KeyPosition);
        Fill(RecordFpsBox, new[] { ("30 FPS", 30), ("60 FPS", 60) }, s.RecordFps);

        Fill(TargetBox, AppSettings.TargetOrder.Select(t => (s.TargetLabel(t), t)), s.Target);
        CustomLimitBox.Text = s.CustomLimitMb.ToString("0.##", CultureInfo.CurrentCulture);
        UpdatesBox.IsChecked = s.CheckUpdates;
        ConvertNowBox.IsChecked = s.ConvertImmediately;
        SplitBox.IsChecked = s.SplitLongVideos;
        AutoSaveBox.IsChecked = s.AutoSaveCopy;
        FolderBox.Text = s.AutoSaveFolder;
        ReplayBox.IsChecked = s.ReplayEnabled;
        Fill(ReplayLengthBox, new[] { ("15 sekund", 15), ("30 sekund", 30), ("1 minuta", 60), ("2 minuty", 120) }, s.ReplaySeconds);
        SoundReplayBox.IsChecked = s.SoundReplayEnabled;
        Fill(SoundReplayLengthBox, new[] { ("30 sekund", 30), ("1 minuta", 60), ("2 minuty", 120), ("5 minut", 300) }, s.SoundReplaySeconds);
        _loadingUi = false;
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi || !IsInitialized) return;
        var s = _settings;
        bool autostart = AutostartBox.IsChecked == true;
        if (autostart != s.StartWithWindows)
        {
            s.StartWithWindows = autostart;
            Autostart.Apply(autostart);
        }
        bool audioChanged = s.RecordSystemAudio != (SystemAudioBox.IsChecked == true) || s.RecordMicrophone != (MicBox.IsChecked == true);
        s.RecordSystemAudio = SystemAudioBox.IsChecked == true;
        s.RecordMicrophone = MicBox.IsChecked == true;
        AudioSourcePanel.Visibility = s.RecordSystemAudio ? Visibility.Visible : Visibility.Collapsed;
        if (audioChanged && s.ReplayEnabled) _ = ApplyReplayAsync(); // powtórka nagrywa dźwięk wg tych samych ustawień
        s.ShowCursor = CursorBox.IsChecked == true;
        s.HideNotificationsWhileRecording = HideNotificationsBox.IsChecked == true;
        s.EffectCursor = FxCursorBox.IsChecked == true;
        s.EffectClicks = FxClicksBox.IsChecked == true;
        s.EffectKeys = FxKeysBox.IsChecked == true;
        s.EffectShowAllKeys = FxAllKeysBox.IsChecked == true;
        s.KeyPosition = Selected(KeyPositionBox, "Dol");
        FxAllKeysBox.IsEnabled = s.EffectKeys;
        s.RecordFps = Selected(RecordFpsBox, 30);
        s.Target = Selected(TargetBox, TargetPlatform.Discord);
        s.ConvertImmediately = ConvertNowBox.IsChecked == true;
        s.SplitLongVideos = SplitBox.IsChecked == true;
        s.AutoSaveCopy = AutoSaveBox.IsChecked == true;
        s.CheckUpdates = UpdatesBox.IsChecked == true;
        s.Save();
    }

    private void CustomLimit_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) CustomLimit_Changed(sender, e);
    }

    private void CustomLimit_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        var text = CustomLimitBox.Text.Trim().Replace(',', '.');
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) && mb >= 1 && mb <= 100_000)
        {
            _settings.CustomLimitMb = Math.Round(mb, 2);
            _settings.Save();
            // odśwież etykietę „Własny limit (X MB)” na liście celów
            _loadingUi = true;
            Fill(TargetBox, AppSettings.TargetOrder.Select(t => (_settings.TargetLabel(t), t)), _settings.Target);
            _loadingUi = false;
        }
        CustomLimitBox.Text = _settings.CustomLimitMb.ToString("0.##", CultureInfo.CurrentCulture);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        UpdateButtonText.Text = "Sprawdzanie…";
        try { await Updater.CheckAsync(_settings, manual: true); }
        finally
        {
            UpdateButton.IsEnabled = true;
            UpdateButtonText.Text = "Sprawdź aktualizacje";
        }
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Folder na kopie nagrań" };
        if (Directory.Exists(_settings.AutoSaveFolder)) dlg.InitialDirectory = _settings.AutoSaveFolder;
        if (dlg.ShowDialog(this) == true)
        {
            _settings.AutoSaveFolder = dlg.FolderName;
            FolderBox.Text = dlg.FolderName;
            _settings.Save();
        }
    }

    private void UpdateStatus()
    {
        StatusText.Text = FFmpeg.Available
            ? $"Wersja {Updater.Current}  ·  FFmpeg: {FFmpeg.FfmpegPath}"
            : "⚠ Brak FFmpeg – wrzuć ffmpeg.exe i ffprobe.exe do folderu „ffmpeg” obok programu.";
    }
}
