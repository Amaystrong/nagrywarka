using System.Diagnostics;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Nagrywarka;

/// <summary>Podgląd nagrania, przycinanie początku/końca, konwersja i kopiowanie do schowka.</summary>
public partial class EditorWindow : Window
{
    private readonly string _recording;
    private readonly string _sessionDir;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private bool _playing;
    private bool _mediaReady;
    private CancellationTokenSource? _cts;
    private string? _result;          // gotowy plik (w schowku)
    private bool _resultStale = true; // zmieniono przycięcie/cel po konwersji
    private bool _saved;
    private bool _loadingUi;

    public EditorWindow(string recording, string sessionDir, AppSettings settings)
    {
        InitializeComponent();
        _recording = recording;
        _sessionDir = sessionDir;
        _settings = settings;

        _loadingUi = true;
        foreach (var t in AppSettings.TargetOrder)
        {
            var item = new ComboBoxItem { Content = settings.TargetLabel(t), Tag = t };
            TargetBox.Items.Add(item);
            if (t == settings.Target) TargetBox.SelectedItem = item;
        }
        if (TargetBox.SelectedItem == null) TargetBox.SelectedIndex = 0;
        _loadingUi = false;
        UpdateSettingsText();

        Timeline.RangeChanged += () => { MarkStale(); UpdateRangeText(); };
        Timeline.ScrubRequested += t => { PausePlayback(); SeekTo(t); };
        Timeline.SeekRequested += t => SeekTo(t);

        Player.MediaOpened += (_, _) =>
        {
            _mediaReady = true;
            Player.Pause();
            SeekTo(Timeline.Start);
        };
        Player.MediaFailed += (_, e) =>
        {
            _mediaReady = false;
            PreviewError.Visibility = Visibility.Visible;
            AppendLog("Podgląd: " + e.ErrorException?.Message);
        };
        Player.MediaEnded += (_, _) => { PausePlayback(); SeekTo(Timeline.Start); };

        _timer.Tick += (_, _) => OnTick();
        Loaded += OnLoaded;
        PreviewKeyDown += OnKey;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var duration = await FFmpeg.GetDurationAsync(_recording);
            Timeline.Duration = duration;
            UpdateRangeText();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Nie udało się odczytać nagrania: " + ex.Message;
            ConvertButton.IsEnabled = false;
            return;
        }

        Player.Source = new Uri(_recording);
        Player.Pause(); // przy LoadedBehavior=Manual otwiera plik i pokazuje pierwszą klatkę
        _timer.Start();
        Activate();

        if (_settings.ConvertImmediately) await ConvertAsync();
    }

    // ---------- odtwarzanie ----------

    private void OnTick()
    {
        if (!_mediaReady) return;
        var pos = Player.Position.TotalSeconds;
        if (_playing)
        {
            Timeline.Position = pos;
            if (pos >= Timeline.End)
            {
                PausePlayback();
                SeekTo(Timeline.Start);
            }
        }
        TimeText.Text = $"{Fmt(Timeline.Position)} / {Fmt(Timeline.Duration)}";
    }

    private void SeekTo(double t)
    {
        Timeline.Position = t;
        if (_mediaReady) Player.Position = TimeSpan.FromSeconds(t);
        TimeText.Text = $"{Fmt(t)} / {Fmt(Timeline.Duration)}";
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void TogglePlay()
    {
        if (!_mediaReady) return;
        if (_playing) { PausePlayback(); return; }
        if (Timeline.Position < Timeline.Start || Timeline.Position >= Timeline.End - 0.05) SeekTo(Timeline.Start);
        Player.Play();
        _playing = true;
        PlayButton.Content = "❚❚  Pauza";
    }

    private void PausePlayback()
    {
        if (_mediaReady) Player.Pause();
        _playing = false;
        PlayButton.Content = "▶  Odtwórz";
    }

    private void SetStart_Click(object sender, RoutedEventArgs e) => Timeline.SetStart(Timeline.Position);
    private void SetEnd_Click(object sender, RoutedEventArgs e) => Timeline.SetEnd(Timeline.Position);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is ComboBox) return;
        switch (e.Key)
        {
            case Key.Space: TogglePlay(); e.Handled = true; break;
            case Key.Enter: if (ConvertButton.IsEnabled && _cts == null) _ = ConvertAsync(); e.Handled = true; break;
            case Key.I: Timeline.SetStart(Timeline.Position); e.Handled = true; break;
            case Key.O: Timeline.SetEnd(Timeline.Position); e.Handled = true; break;
            case Key.Left: PausePlayback(); SeekTo(Math.Max(0, Timeline.Position - 1)); e.Handled = true; break;
            case Key.Right: PausePlayback(); SeekTo(Math.Min(Timeline.Duration, Timeline.Position + 1)); e.Handled = true; break;
        }
    }

    // ---------- konwersja ----------

    private void TargetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || TargetBox.SelectedItem is not ComboBoxItem { Tag: TargetPlatform t }) return;
        _settings.Target = t;
        _settings.Save();
        MarkStale();
        UpdateSettingsText();
        UpdateRangeText();
    }

    private void MarkStale()
    {
        if (_result != null && !_resultStale)
            StatusText.Text = "Zmieniono ustawienia – kliknij „Konwertuj”, żeby zrobić nowy plik.";
        _resultStale = true;
        SaveButton.IsEnabled = false;
    }

    private async void ConvertButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { _cts.Cancel(); return; }
        await ConvertAsync();
    }

    private async Task ConvertAsync()
    {
        PausePlayback();
        _cts = new CancellationTokenSource();
        ConvertButton.Content = "Anuluj";
        TargetBox.IsEnabled = false;
        SaveButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        LogBox.Clear();

        var target = _settings.Target;
        var suffix = target switch { TargetPlatform.Discord => "_discord", TargetPlatform.Messenger => "_messenger", TargetPlatform.Custom => "_limit", _ => "" };
        var output = TempFiles.NewClipboardFile(suffix);
        var req = new ConvertRequest(_recording, output, Timeline.Start, Timeline.End, target, _settings.Codec,
            _settings.IncludeAudio, _settings.Fps, _settings.MaxHeight, _settings.Speed, _settings.Window(target));

        var progress = new Progress<ConvertProgress>(p =>
        {
            if (p.IsLogLine) AppendLog(p.Message);
            if (p.Percent is { } pct) Progress.Value = pct;
            if (!p.IsLogLine || p.Message.StartsWith("[Próba")) StatusText.Text = p.Message;
        });

        try
        {
            var result = await Task.Run(() => VideoConverter.ConvertAsync(req, progress, _cts.Token));
            _result = result.Path;
            _resultStale = false;
            ClipboardHelper.CopyFile(result.Path);
            AppendLog("GOTOWE: " + result.Summary);
            StatusText.Text = $"✔ Skopiowano do schowka – wklej Ctrl+V w Discordzie / Messengerze.   ({result.Summary})";
            SaveButton.IsEnabled = true;
            ShowFolderButton.IsEnabled = true;
            SystemSounds.Asterisk.Play();
            TempFiles.Cleanup(keepFile: result.Path);

            if (_settings.AutoSaveCopy) AutoSave(result.Path);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Anulowano konwersję.";
            TempFiles.DeleteSession(Path.GetDirectoryName(output));
        }
        catch (Exception ex)
        {
            StatusText.Text = "✖ " + ex.Message.Split('\n')[0];
            AppendLog("BŁĄD: " + ex.Message);
            TempFiles.DeleteSession(Path.GetDirectoryName(output));
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            ConvertButton.Content = "Konwertuj i kopiuj do schowka  (Enter)";
            TargetBox.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private void AutoSave(string file)
    {
        try
        {
            Directory.CreateDirectory(_settings.AutoSaveFolder);
            var dest = UniquePath(Path.Combine(_settings.AutoSaveFolder, Path.GetFileName(file)));
            File.Copy(file, dest);
            _saved = true;
            AppendLog("Zapisano kopię: " + dest);
        }
        catch (Exception ex)
        {
            AppendLog("Nie udało się zapisać kopii: " + ex.Message);
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_result == null || !File.Exists(_result)) return;
        if (SaveCopy(_result, Path.GetFileName(_result))) StatusText.Text = "✔ Zapisano.";
    }

    private void SaveOriginal_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        if (SaveCopy(_recording, $"Nagranie_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_oryginal.mp4"))
            StatusText.Text = "✔ Zapisano oryginał.";
    }

    private bool SaveCopy(string source, string suggestedName)
    {
        var dlg = new SaveFileDialog
        {
            FileName = suggestedName,
            Filter = "Wideo MP4|*.mp4",
            InitialDirectory = Directory.Exists(_settings.AutoSaveFolder)
                ? _settings.AutoSaveFolder
                : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        };
        if (dlg.ShowDialog(this) != true) return false;
        try
        {
            File.Copy(source, dlg.FileName, true);
            _saved = true;
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Nie udało się zapisać pliku:\n" + ex.Message, "Nagrywarka", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void ShowFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_result != null && File.Exists(_result))
            Process.Start("explorer.exe", $"/select,\"{_result}\"");
    }

    // ---------- pomocnicze ----------

    private void UpdateSettingsText()
    {
        var res = _settings.MaxHeight switch { 0 => "oryginalna rozdzielczość", -1 => "rozdzielczość auto", var h => $"maks. {h}p" };
        var fps = _settings.Fps == "auto" ? "FPS auto" : $"{_settings.Fps} FPS";
        SettingsText.Text = $"{_settings.Codec} · {(_settings.IncludeAudio ? "z dźwiękiem (Opus 48 kb/s)" : "bez dźwięku")} · {res} · {fps} · " +
                            $"prędkość {FFmpeg.Inv(_settings.Speed)}x   (zmienisz w oknie głównym)";
    }

    private void UpdateRangeText()
    {
        var len = Math.Max(0, Timeline.End - Timeline.Start);
        var speed = _settings.Speed;
        var outLen = len / speed;
        LengthText.Text = Math.Abs(speed - 1) > 0.001
            ? $"Długość: {FmtShort(len)}  →  {FmtShort(outLen)} po przyspieszeniu {FFmpeg.Inv(speed)}x"
            : $"Długość: {FmtShort(len)}";

        var range = $"od {Fmt(Timeline.Start)} do {Fmt(Timeline.End)}  (całe nagranie {Fmt(Timeline.Duration)})";
        var window = _settings.Window(_settings.Target);
        if (window != null && outLen > 0.05)
        {
            var kbps = VideoConverter.EstimateVideoKbps(window, outLen, _settings.IncludeAudio);
            var quality = kbps >= 6000 ? "bardzo dobra" : kbps >= 2500 ? "dobra" : kbps >= 1000 ? "średnia" : "słaba – przytnij lub przyspiesz";
            range += $"  ·  obraz ≈ {kbps} kb/s ({quality})";
        }
        RangeText.Text = range;
    }

    private static string FmtShort(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, s));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.f") : t.TotalMinutes >= 1 ? t.ToString(@"m\:ss\.f") : t.ToString(@"s\.f") + " s";
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private static string Fmt(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, s));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.f") : t.ToString(@"mm\:ss\.f");
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var p = Path.Combine(dir, $"{name}_{i}{ext}");
            if (!File.Exists(p)) return p;
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        bool keptSomething = _saved || _result != null;
        if (!keptSomething && _cts == null)
        {
            var answer = MessageBox.Show(this,
                "Nagranie nie zostało ani skopiowane, ani zapisane.\nZamknąć i usunąć je?",
                "Nagrywarka", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) { e.Cancel = true; return; }
        }
        _cts?.Cancel();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        try { Player.Stop(); Player.Close(); Player.Source = null; } catch { }
        var dir = _sessionDir;
        // MediaElement zwalnia plik z opóźnieniem – kasujemy w tle z kilkoma próbami
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 10 && Directory.Exists(dir); i++)
            {
                TempFiles.DeleteSession(dir);
                await Task.Delay(500);
            }
        });
        base.OnClosed(e);
    }
}
