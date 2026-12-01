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
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        FillControls();
        SourceInitialized += (_, _) => RegisterHotkey();
        Loaded += (_, _) => UpdateStatus();
    }

    // ---------- skrót klawiszowy ----------

    private void RegisterHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        if (!Native.RegisterHotKey(hwnd, HotkeyId, Native.MOD_CONTROL | Native.MOD_SHIFT | Native.MOD_NOREPEAT, 0x52 /* R */))
            HotkeyText.Text = "Skrót Ctrl+Shift+R jest zajęty przez inny program – używaj przycisku.";
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            OnHotkey();
        }
        return IntPtr.Zero;
    }

    private void OnHotkey()
    {
        if (_stopTcs != null) _stopTcs.TrySetResult(true);  // nagrywa -> stop
        else if (!_busy) _ = NewRecordingAsync();           // nic się nie dzieje -> nowe nagranie
    }

    // ---------- praca w tle (zasobnik) ----------

    public AppSettings Settings => _settings;

    /// <summary>Trwa zaznaczanie / nagrywanie / zapis – nie przerywamy tego aktualizacją.</summary>
    public bool IsBusy => _busy || _stopTcs != null;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void StartRecordingFromAnywhere() => OnHotkey();

    /// <summary>Dźwięk przełączony na pasku „Nagraj” – odśwież przełączniki w oknie głównym.</summary>
    private void RefreshAudioToggles()
    {
        _loadingUi = true;
        SystemAudioBox.IsChecked = _settings.RecordSystemAudio;
        MicBox.IsChecked = _settings.RecordMicrophone;
        _loadingUi = false;
    }

    public void ApplyAutostartChoice(bool enabled)
    {
        _settings.StartWithWindows = enabled;
        _settings.Save();
        _loadingUi = true;
        AutostartBox.IsChecked = enabled;
        _loadingUi = false;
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
            if (!_settings.TrayHintShown)
            {
                _settings.TrayHintShown = true;
                _settings.Save();
                (Application.Current as App)?.ShowTrayHint(
                    "Ctrl+Shift+R dalej nagrywa. Całkiem zamkniesz program z menu ikony obok zegara.");
            }
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Native.UnregisterHotKey(new WindowInteropHelper(this).Handle, HotkeyId);
        base.OnClosed(e);
    }

    private void ShowMessage(string text, string caption, DialogKind kind) =>
        _ = DarkDialog.ShowAsync(IsVisible ? this : DarkDialog.ActiveOwner(), text, caption, kind);

    // ---------- nagrywanie ----------

    private void RecordButton_Click(object sender, RoutedEventArgs e) => _ = NewRecordingAsync();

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
        string? session = null;
        try
        {
            if (wasVisible)
            {
                WindowState = WindowState.Minimized;
                await Task.Delay(250); // animacja minimalizacji, żeby okno nie trafiło na nakładkę
            }

            var region = await RegionSelector.SelectAsync(_settings, RefreshAudioToggles);
            if (region == null) { Restore(previousState, wasVisible); return; }

            border = new RegionBorderWindow(region);
            border.Show();
            _toolbar = new RecordingToolbar(region);
            _toolbar.Show();

            // obszar zatwierdzony już w zaznaczaniu („● Nagraj”) – od razu odliczanie (✕ / Esc anuluje)
            _toolbar.Activate();
            if (!await _toolbar.CountdownAsync(3)) { Restore(previousState, wasVisible); return; }

            session = TempFiles.NewSession();
            recorder = new ScreenRecorder(region, _settings, session);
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

            var keep = await _stopTcs.Task;
            _stopTcs = null;
            _toolbar.ShowSaving();

            string file;
            try
            {
                file = await recorder.StopAsync();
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
            _stopTcs = null;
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

    private static void Fill<T>(ComboBox box, IEnumerable<(string Label, T Value)> items, T selected)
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

    private static T Selected<T>(ComboBox box, T fallback) =>
        box.SelectedItem is ComboBoxItem { Tag: T v } ? v : fallback;

    private void FillControls()
    {
        _loadingUi = true;
        var s = _settings;
        AutostartBox.IsChecked = s.StartWithWindows;
        SystemAudioBox.IsChecked = s.RecordSystemAudio;
        MicBox.IsChecked = s.RecordMicrophone;
        CursorBox.IsChecked = s.ShowCursor;
        Fill(RecordFpsBox, new[] { ("30 FPS", 30), ("60 FPS", 60) }, s.RecordFps);

        Fill(TargetBox, AppSettings.TargetOrder.Select(t => (s.TargetLabel(t), t)), s.Target);
        CustomLimitBox.Text = s.CustomLimitMb.ToString("0.##", CultureInfo.CurrentCulture);
        UpdatesBox.IsChecked = s.CheckUpdates;
        Fill(CodecBox, new[]
        {
            ("AV1 – najmniejszy plik", VideoCodec.AV1),
            ("HEVC – mniejszy plik, słabsza zgodność", VideoCodec.HEVC),
            ("H.264 – najlepsza zgodność", VideoCodec.H264),
        }, s.Codec);
        IncludeAudioBox.IsChecked = s.IncludeAudio;
        Fill(FpsBox, new[] { ("Auto (wg długości)", "auto"), ("60", "60"), ("30", "30"), ("15", "15"), ("10", "10"), ("7.5", "7.5"), ("5", "5") }, s.Fps);
        Fill(HeightBox, new[]
        {
            ("Oryginalna", 0), ("Auto (wg długości)", -1), ("1080p", 1080), ("900p", 900),
            ("720p", 720), ("540p", 540), ("480p", 480),
        }, s.MaxHeight);
        Fill(SpeedBox, new[] { 1.0, 1.25, 1.5, 2.0, 2.5, 3.0 }
            .Select(v => (v.ToString("0.00", CultureInfo.InvariantCulture) + "x", v)), s.Speed);

        ConvertNowBox.IsChecked = s.ConvertImmediately;
        AutoSaveBox.IsChecked = s.AutoSaveCopy;
        FolderBox.Text = s.AutoSaveFolder;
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
        s.RecordSystemAudio = SystemAudioBox.IsChecked == true;
        s.RecordMicrophone = MicBox.IsChecked == true;
        s.ShowCursor = CursorBox.IsChecked == true;
        s.RecordFps = Selected(RecordFpsBox, 30);
        s.Target = Selected(TargetBox, TargetPlatform.Discord);
        s.Codec = Selected(CodecBox, VideoCodec.AV1);
        s.IncludeAudio = IncludeAudioBox.IsChecked == true;
        s.Fps = Selected(FpsBox, "30");
        s.MaxHeight = Selected(HeightBox, 0);
        s.Speed = Selected(SpeedBox, 1.0);
        s.ConvertImmediately = ConvertNowBox.IsChecked == true;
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
