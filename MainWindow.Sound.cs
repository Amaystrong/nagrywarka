using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// 1.8.1: sam dźwięk.
///  - „Nagraj dźwięk” (okno, zasobnik): bez zaznaczania obszaru i odliczania, mały pasek ze stopem; źródła jak przy nagrywaniu
///    (dźwięk komputera / wybranej aplikacji i mikrofon, gdy włączony),
///  - „Powtórka dźwięku”: ostatnie 30 s – 5 min dźwięku komputera w pamięci, zapis skrótem (domyślnie Ctrl+Win+A).
/// Wynik: MP3 do schowka (jako plik), komunikat i wpis w „Ostatnich nagraniach”.
/// </summary>
public partial class MainWindow
{
    private const int SoundReplayHotkeyId = 0x5256;
    private const uint SoundDefaultMods = 2 | 8, SoundDefaultKey = 0x41 /* A */, SoundFallbackKey = 0x5A /* Z */;
    private SoundReplay? _soundReplay;
    private bool _soundReplayHotkeyBusy;
    private string? _soundReplayHotkeyNote;
    private bool _soundSaving;

    private bool _soundRecording;
    private TaskCompletionSource<bool>? _soundStop;
    private SoundBar? _soundBar;

    /// <summary>Tylko testy: sztuczne źródła nagrania dźwięku (ścieżka WAV → nagrywanie).</summary>
    internal static Func<string, AudioRecorder>? TestSystemRecorder, TestMicRecorder;
    internal SoundReplay? SoundReplayBuffer => _soundReplay;
    internal SoundBar? SoundBarWindow => _soundBar;
    internal bool SoundRecording => _soundRecording;
    /// <summary>Ostatni wynik (testy).</summary>
    internal SoundExport.Result? LastSound { get; private set; }

    // ---------- powtórka dźwięku: skrót ----------

    private void RegisterSoundReplayHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _soundReplayHotkeyBusy = !Native.RegisterHotKey(hwnd, SoundReplayHotkeyId, _settings.SoundReplayHotkeyModifiers | Native.MOD_NOREPEAT, _settings.SoundReplayHotkeyKey);
        // domyślny Ctrl+Win+A zajęty przez inny program → zapasowy Ctrl+Win+Z
        if (_soundReplayHotkeyBusy && _settings.SoundReplayHotkeyModifiers == SoundDefaultMods && _settings.SoundReplayHotkeyKey == SoundDefaultKey
            && Native.RegisterHotKey(hwnd, SoundReplayHotkeyId, SoundDefaultMods | Native.MOD_NOREPEAT, SoundFallbackKey))
        {
            _soundReplayHotkeyBusy = false;
            _settings.SoundReplayHotkeyKey = SoundFallbackKey;
            _settings.Save();
            _soundReplayHotkeyNote = "Ctrl+Win+A był zajęty przez inny program – użyto Ctrl+Win+Z.";
            Log.Write("powtórka dźwięku: Ctrl+Win+A zajęty → Ctrl+Win+Z");
        }
        UpdateSoundReplayTexts();
    }

    private bool TryChangeSoundReplayHotkey(uint mods, uint vk)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.UnregisterHotKey(hwnd, SoundReplayHotkeyId);
        if (Native.RegisterHotKey(hwnd, SoundReplayHotkeyId, mods | Native.MOD_NOREPEAT, vk))
        {
            _settings.SoundReplayHotkeyModifiers = mods;
            _settings.SoundReplayHotkeyKey = vk;
            _settings.Save();
            _soundReplayHotkeyBusy = false;
            _soundReplayHotkeyNote = null;
            UpdateSoundReplayTexts();
            return true;
        }
        _soundReplayHotkeyBusy = !Native.RegisterHotKey(hwnd, SoundReplayHotkeyId, _settings.SoundReplayHotkeyModifiers | Native.MOD_NOREPEAT, _settings.SoundReplayHotkeyKey);
        UpdateSoundReplayTexts();
        return false;
    }

    private void SoundReplayHotkeyDefault_Click(object sender, RoutedEventArgs e)
    {
        if (IsAppHotkey(SoundDefaultMods, SoundDefaultKey, SoundReplayHotkeyBox) is null && TryChangeSoundReplayHotkey(SoundDefaultMods, SoundDefaultKey)) return;
        if (IsAppHotkey(SoundDefaultMods, SoundFallbackKey, SoundReplayHotkeyBox) is null && TryChangeSoundReplayHotkey(SoundDefaultMods, SoundFallbackKey))
        {
            _soundReplayHotkeyNote = "Ctrl+Win+A jest zajęty – użyto Ctrl+Win+Z.";
            UpdateSoundReplayTexts();
            return;
        }
        _ = DarkDialog.ShowAsync(this, "Domyślne skróty Ctrl+Win+A i Ctrl+Win+Z są zajęte.", "Nagrywarka – skrót", DialogKind.Warning);
    }

    /// <summary>Do czego w Nagrywarce jest już użyty skrót (pomijając pole <paramref name="except"/>); null = wolny.</summary>
    private string? IsAppHotkey(uint mods, uint vk, object except)
    {
        if (except != HotkeyBox && mods == _settings.HotkeyModifiers && vk == _settings.HotkeyKey) return "nagrywania";
        if (except != ReplayHotkeyBox && mods == _settings.ReplayHotkeyModifiers && vk == _settings.ReplayHotkeyKey) return "powtórki";
        if (except != SoundReplayHotkeyBox && mods == _settings.SoundReplayHotkeyModifiers && vk == _settings.SoundReplayHotkeyKey) return "powtórki dźwięku";
        return null;
    }

    // ---------- powtórka dźwięku: włączanie i stan ----------

    private void SoundReplay_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi || !IsInitialized) return;
        _settings.SoundReplayEnabled = SoundReplayBox.IsChecked == true;
        _settings.SoundReplaySeconds = Selected(SoundReplayLengthBox, 60);
        _settings.Save();
        ApplySoundReplay();
    }

    /// <summary>Włącza / wyłącza / dostosowuje bufor wg ustawień (długość, źródło dźwięku).</summary>
    internal void ApplySoundReplay()
    {
        if (_settings.SoundReplayEnabled) (_soundReplay ??= new SoundReplay(_settings)).Apply();
        else _soundReplay?.Apply();
        UpdateSoundReplayTexts();
    }

    internal static string LengthLabel(int s) => s switch { 30 => "30 s", 60 => "1 min", 120 => "2 min", 300 => "5 min", _ => $"{s} s" };
    private static string LengthWords(int s) => s switch { 30 => "ostatnie 30 s", 60 => "ostatnią minutę", 120 => "ostatnie 2 minuty", 300 => "ostatnie 5 minut", _ => $"ostatnie {s} s" };

    private void UpdateSoundReplayTexts()
    {
        var k = _settings.SoundReplayHotkeyLabel;
        if (!_capturingHotkey) SoundReplayHotkeyBox.Text = k;
        bool active = _settings.SoundReplayEnabled && _soundReplay?.Running == true;
        string src = _settings.SystemAudioApp.Length == 0 ? "cały komputer" : "tylko " + _settings.SystemAudioApp;
        string status = !_settings.SoundReplayEnabled ? "Wyłączona – nic nie jest nagrywane w tle."
            : active ? $"Aktywna ({src}): {k} zapisuje {LengthWords(_settings.SoundReplaySeconds)} do MP3 w schowku."
            : $"Nie działa: {_soundReplay?.Error ?? "uruchamianie…"}";
        if (_soundReplayHotkeyBusy) status += $"\nSkrót {k} jest zajęty przez inny program – zmień go wyżej.";
        else if (_soundReplayHotkeyNote != null) status += "\n" + _soundReplayHotkeyNote;
        SoundReplayStatusText.Text = status;
        SoundReplayDot.Fill = active ? (Brush)Application.Current.Resources["SuccessBrush"]
            : _settings.SoundReplayEnabled ? (Brush)Application.Current.Resources["DangerBrush"] : new SolidColorBrush(Color.FromRgb(0x5C, 0x5F, 0x6B));
        SoundReplaySaveButton.IsEnabled = active;
        (Application.Current as App)?.UpdateTraySoundReplay(active ? $"{k} ({LengthLabel(_settings.SoundReplaySeconds)})" : null);
    }

    private void SoundReplaySave_Click(object sender, RoutedEventArgs e) => _ = SaveSoundReplayAsync();

    /// <summary>Skrót / zasobnik / przycisk: zapisuje ostatnie N s dźwięku do MP3 w schowku. Bufor nagrywa dalej.</summary>
    internal async Task SaveSoundReplayAsync()
    {
        if (_soundSaving) return;
        if (_soundReplay is not { Running: true } sr)
        {
            Toast.Show(null, false, "Powtórka dźwięku jest wyłączona", "Włącz ją w oknie Nagrywarki");
            return;
        }
        _soundSaving = true;
        try
        {
            int n = _settings.SoundReplaySeconds;
            var r = await sr.SaveAsync();
            bool shorter = r.Seconds < n - 1;
            FinishSound(r, shorter ? $"Zapisano {SoundExport.Length(r.Seconds)} dźwięku (tyle było w pamięci)" : $"Zapisano {LengthWords(n)} dźwięku");
        }
        catch (Exception ex)
        {
            Log.Write("powtórka dźwięku: błąd zapisu – " + ex);
            Toast.Show(null, false, "Nie udało się zapisać dźwięku", ex.Message.Split('\n')[0]);
        }
        finally { _soundSaving = false; }
    }

    // ---------- nagrywanie samego dźwięku ----------

    private void SoundButton_Click(object sender, RoutedEventArgs e) => ToggleSoundRecording();

    /// <summary>Start albo stop (z zapisem) nagrania dźwięku – przycisk w oknie i pozycja w zasobniku.</summary>
    internal void ToggleSoundRecording()
    {
        if (_soundRecording) _soundStop?.TrySetResult(true);
        else _ = RecordSoundAsync();
    }

    private void UpdateSoundButton()
    {
        SoundButtonText.Text = _soundRecording ? "Zatrzymaj dźwięk" : "Nagraj dźwięk";
        SoundButtonIcon.Text = _soundRecording ? "\uE71A" : "\uE720";
        (Application.Current as App)?.UpdateTraySound(_soundRecording);
    }

    private async Task RecordSoundAsync()
    {
        if (_soundRecording) return;
        if (!FFmpeg.Available) { FFmpeg.Locate(); if (!FFmpeg.Available) { ShowMessage("Nie znaleziono ffmpeg.exe – nie da się zapisać MP3.", "Nagrywarka", DialogKind.Warning); return; } }
        _soundRecording = true;
        UpdateSoundButton();
        var recorders = new List<AudioRecorder>();
        string? session = null;
        bool hidNotifications = false;
        AudioPanel? soundPanel = null;
        try
        {
            // 2.1.0: dźwięk powiadomień też by się nagrał – ukryte na czas nagrania, jak przy obrazie
            if (_settings.HideNotificationsWhileRecording && NotificationGuard.Current is { } ng)
            {
                hidNotifications = ng.Begin();
                Log.Write("powiadomienia: " + ng.LastAction);
            }
            session = TempFiles.NewSession();
            var s = _settings;
            // dźwięk komputera, gdy zaznaczony – albo gdy nie ma żadnego źródła (sam przycisk „Nagraj dźwięk” ma coś nagrać)
            bool system = s.RecordSystemAudio || !s.RecordMicrophone;
            var errors = new List<string>();
            void Try(Func<AudioRecorder> create, string what)
            {
                AudioRecorder? r = null;
                try { r = create(); r.Start(); recorders.Add(r); }
                catch (Exception ex) { r?.Dispose(); errors.Add($"{what}: {ex.Message.Split('\n')[0]}"); Log.Write($"nagranie dźwięku: {what} pominięty – {ex.Message}"); }
            }
            if (system)
            {
                var path = Path.Combine(session, "system.wav");
                Try(() => TestSystemRecorder?.Invoke(path) ?? AudioRecorder.SystemAudioFor(path, s.SystemAudioApp, m => Log.Write("nagranie dźwięku: " + m)), "dźwięk komputera");
            }
            if (s.RecordMicrophone)
            {
                var path = Path.Combine(session, "mikrofon.wav");
                Try(() => TestMicRecorder?.Invoke(path) ?? AudioRecorder.Microphone(path), "mikrofon");
            }
            if (recorders.Count == 0)
            {
                ShowMessage("Nie udało się uruchomić nagrywania dźwięku.\n" + string.Join("\n", errors), "Nagrywarka – dźwięk", DialogKind.Error);
                return;
            }
            var when = DateTime.Now;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string source = string.Join(" + ", recorders.Select(r => r.Kind == AudioTracks.Mic ? "mikrofon" : s.SystemAudioApp.Length == 0 || TestSystemRecorder != null ? "komputer" : s.SystemAudioApp));
            Log.Write($"nagranie dźwięku: start ({source})");
            _soundStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _soundBar = new SoundBar(() => clock.Elapsed, source);
            _soundBar.StopRequested += k => _soundStop?.TrySetResult(k);
            try { soundPanel = new AudioPanel(recorders, !system, _replay?.Running == true && _settings.RecordSystemAudio); _soundBar.AttachAudio(soundPanel); }
            catch (Exception ex) { Log.Write("wskaźniki dźwięku: " + ex.Message); }
            _soundBar.Show();
            if (errors.Count > 0) Toast.Show(null, false, "Nagrywam bez części źródeł", errors[0]);

            bool keep = await _soundStop.Task;
            soundPanel?.Dispose();
            soundPanel = null;
            _soundBar.ShowSaving();
            foreach (var r in recorders) await r.StopAsync();
            if (!keep) { Log.Write("nagranie dźwięku: odrzucone"); return; }

            // źródła zatrzymały się razem, ale ruszyły w odstępie ułamka sekundy – nadmiar jest na początku dłuższego
            var durs = recorders.Select(r => r.DurationSeconds()).ToList();
            var ok = recorders.Select((r, i) => (r, d: durs[i])).Where(x => x.d >= 0.2).ToList();
            if (ok.Count == 0) throw new InvalidOperationException("Nagranie dźwięku jest puste.");
            double len = ok.Min(x => x.d);
            var inputs = ok.Select(x => (x.r.FilePath, x.d - len)).ToList();
            var result = await SoundExport.ToMp3Async(inputs, len, s, "Dzwiek", when);
            FinishSound(result, "Nagranie dźwięku gotowe");
        }
        catch (Exception ex)
        {
            Log.Write("nagranie dźwięku: błąd – " + ex);
            Toast.Show(null, false, "Nie udało się zapisać dźwięku", ex.Message.Split('\n')[0]);
        }
        finally
        {
            if (hidNotifications) { NotificationGuard.Current?.End(); Log.Write("powiadomienia: " + NotificationGuard.Current?.LastAction); }
            soundPanel?.Dispose();
            foreach (var r in recorders) r.Dispose();
            TempFiles.DeleteSession(session);
            _soundBar?.Close();
            _soundBar = null;
            _soundStop = null;
            _soundRecording = false;
            UpdateSoundButton();
        }
    }

    /// <summary>Wspólne zakończenie: schowek, kopia w folderze (gdy włączona), komunikat.</summary>
    private void FinishSound(SoundExport.Result r, string title)
    {
        LastSound = r;
        var entry = new RecentFiles.Entry(Path.GetDirectoryName(r.Files[0])!, DateTime.Now, r.Files.ToArray(), r.Summary);
        try { RecentFiles.Copy(entry); }
        catch (Exception ex) { Log.Write("dźwięk: schowek – " + ex.Message); }
        if (_settings.AutoSaveCopy)
        {
            foreach (var f in r.Files)
            {
                try
                {
                    Directory.CreateDirectory(_settings.AutoSaveFolder);
                    var dest = Path.Combine(_settings.AutoSaveFolder, Path.GetFileName(f));
                    if (!File.Exists(dest)) File.Copy(f, dest);
                }
                catch (Exception ex) { Log.Write("dźwięk: kopia w folderze – " + ex.Message); }
            }
        }
        double mb = r.Files.Sum(f => new FileInfo(f).Length) / 1_000_000.0;
        string parts = r.Files.Count > 1 ? $"{r.Files.Count} części w schowku" : "w schowku";
        Toast.Show(null, true, title, $"MP3 {mb.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture)} MB {parts} · wklej Ctrl+V", r.Files[0]);
    }

    /// <summary>Wyjście z programu w trakcie nagrywania dźwięku – stop bez zapisu.</summary>
    internal async Task StopSoundForExitAsync()
    {
        if (!_soundRecording) return;
        _soundStop?.TrySetResult(false);
        for (int i = 0; i < 50 && _soundRecording; i++) await Task.Delay(100);
    }
}
