using System.Diagnostics;
using System.Globalization;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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

    private enum StatusKind { Ready, Busy, Success, Error, Info }

    public EditorWindow(string recording, string sessionDir, AppSettings settings)
    {
        InitializeComponent();
        DarkWindow.Apply(this);
        _recording = recording;
        _sessionDir = sessionDir;
        _settings = settings;

        _loadingUi = true;
        SelectTargetCard(settings.Target);
        CustomLimitBox.Text = settings.CustomLimitMb.ToString("0.##", CultureInfo.CurrentCulture);
        UpdateCustomCard();
        _loadingUi = false;
        UpdateSettingsText();
        SetStatus(StatusKind.Ready, "Gotowy");

        Timeline.RangeChanged += () => { MarkStale(); UpdateRangeText(); };
        Timeline.ScrubRequested += t => { PausePlayback(); SeekTo(t); };
        Timeline.SeekRequested += t => SeekTo(t);

        Player.MediaOpened += (_, _) =>
        {
            _mediaReady = true;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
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
        Activated += (_, _) => UpdateSettingsText(); // ustawienia mogły się zmienić w oknie głównym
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
            SetStatus(StatusKind.Error, "Nie udało się odczytać nagrania: " + ex.Message);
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
        PlayButton.Content = ""; // pauza
    }

    private void PausePlayback()
    {
        if (_mediaReady) Player.Pause();
        _playing = false;
        PlayButton.Content = ""; // odtwórz
    }

    private void SetStart_Click(object sender, RoutedEventArgs e) => Timeline.SetStart(Timeline.Position);
    private void SetEnd_Click(object sender, RoutedEventArgs e) => Timeline.SetEnd(Timeline.Position);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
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

    // ---------- cel (karty) ----------

    private void SelectTargetCard(TargetPlatform t)
    {
        DiscordCard.IsChecked = t == TargetPlatform.Discord;
        MessengerCard.IsChecked = t == TargetPlatform.Messenger;
        CustomCard.IsChecked = t == TargetPlatform.Custom;
    }

    private void TargetCard_Checked(object sender, RoutedEventArgs e)
    {
        UpdateCustomCard();
        if (_loadingUi) return;
        var t = sender == DiscordCard ? TargetPlatform.Discord
              : sender == MessengerCard ? TargetPlatform.Messenger
              : TargetPlatform.Custom;
        _settings.Target = t;
        _settings.Save();
        MarkStale();
        UpdateSettingsText();
        UpdateRangeText();
        if (t == TargetPlatform.Custom)
            Dispatcher.BeginInvoke(() => { CustomLimitBox.Focus(); CustomLimitBox.SelectAll(); }, DispatcherPriority.Input);
    }

    private void UpdateCustomCard()
    {
        bool custom = CustomCard.IsChecked == true;
        CustomLimitPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        CustomCardText.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        CustomCardText.Text = _settings.Target == TargetPlatform.Custom || _settings.CustomLimitMb != 50
            ? $"{_settings.CustomLimitMb.ToString("0.##", CultureInfo.CurrentCulture)} MB"
            : "Ustaw limit";
    }

    private void CustomLimit_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CustomLimit_Commit(sender, e); e.Handled = true; }
    }

    private void CustomLimit_Commit(object sender, RoutedEventArgs e)
    {
        var text = CustomLimitBox.Text.Trim().Replace(',', '.');
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) && mb >= 1 && mb <= 100_000
            && Math.Abs(Math.Round(mb, 2) - _settings.CustomLimitMb) > 0.001)
        {
            _settings.CustomLimitMb = Math.Round(mb, 2);
            _settings.Save();
            MarkStale();
            UpdateRangeText();
        }
        CustomLimitBox.Text = _settings.CustomLimitMb.ToString("0.##", CultureInfo.CurrentCulture);
    }

    /// <summary>Zmiana kodeka / dźwięku / FPS / rozdzielczości / prędkości w edytorze.</summary>
    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi || !IsInitialized) return;
        _settings.Codec = MainWindow.Selected(CodecBox, VideoCodec.AV1);
        _settings.IncludeAudio = IncludeAudioBox.IsChecked == true;
        _settings.Fps = MainWindow.Selected(FpsBox, "auto");
        _settings.MaxHeight = MainWindow.Selected(HeightBox, 0);
        _settings.Speed = MainWindow.Selected(SpeedBox, 1.0);
        _settings.Save();
        MarkStale();
        UpdateRangeText();
    }

    private void MarkStale()
    {
        if (_result != null && !_resultStale)
            SetStatus(StatusKind.Info, "Zmieniono ustawienia – kliknij „Konwertuj”, żeby zrobić nowy plik.");
        _resultStale = true;
        SaveButton.IsEnabled = false;
    }

    // ---------- konwersja ----------

    private async void ConvertButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { _cts.Cancel(); return; }
        await ConvertAsync();
    }

    private async Task ConvertAsync()
    {
        PausePlayback();
        CustomLimit_Commit(this, new RoutedEventArgs());
        _cts = new CancellationTokenSource();
        ConvertLabel.Text = "Anuluj";
        ConvertIcon.Text = "";
        DiscordCard.IsEnabled = MessengerCard.IsEnabled = CustomCard.IsEnabled = false;
        CodecBox.IsEnabled = IncludeAudioBox.IsEnabled = FpsBox.IsEnabled = HeightBox.IsEnabled = SpeedBox.IsEnabled = false;
        SaveButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        LogBox.Clear();
        SetStatus(StatusKind.Busy, "Konwertowanie…");

        var target = _settings.Target;
        var suffix = target switch { TargetPlatform.Discord => "_discord", TargetPlatform.Messenger => "_messenger", TargetPlatform.Custom => "_limit", _ => "" };
        var output = TempFiles.NewClipboardFile(suffix);
        var req = new ConvertRequest(_recording, output, Timeline.Start, Timeline.End, target, _settings.Codec,
            _settings.IncludeAudio, _settings.Fps, _settings.MaxHeight, _settings.Speed, _settings.Window(target));

        int attempt = 1;
        var progress = new Progress<ConvertProgress>(p =>
        {
            if (p.IsLogLine) AppendLog(p.Message);
            if (p.Message.StartsWith("[Próba ") && int.TryParse(p.Message.AsSpan(7, p.Message.IndexOf('/') - 7), out var a)) attempt = a;
            if (p.Percent is { } pct)
            {
                Progress.Value = pct;
                SetStatus(StatusKind.Busy, attempt > 1 ? $"Konwertowanie… {pct:0}%  (próba {attempt})" : $"Konwertowanie… {pct:0}%");
            }
            else if (!p.IsLogLine) SetStatus(StatusKind.Busy, p.Message);
        });

        try
        {
            var result = await Task.Run(() => VideoConverter.ConvertAsync(req, progress, _cts.Token));
            _result = result.Path;
            _resultStale = false;
            ClipboardHelper.CopyFile(result.Path);
            AppendLog("GOTOWE: " + result.Summary);
            SetStatus(StatusKind.Success, $"Skopiowano do schowka – wklej Ctrl+V w Discordzie / Messengerze  ·  {result.Summary}");
            SaveButton.IsEnabled = true;
            ShowFolderButton.IsEnabled = true;
            SystemSounds.Asterisk.Play();
            var where = target switch { TargetPlatform.Discord => " w Discordzie", TargetPlatform.Messenger => " w Messengerze", _ => "" };
            Toast.Show(this, true, "Gotowe – skopiowano do schowka",
                $"{(result.Bytes / 1_000_000.0).ToString("0.00", CultureInfo.CurrentCulture)} MB · wklej Ctrl+V{where}", result.Path);
            TempFiles.Cleanup(keepFile: result.Path);

            if (_settings.AutoSaveCopy) AutoSave(result.Path);
        }
        catch (OperationCanceledException)
        {
            SetStatus(StatusKind.Info, "Anulowano konwersję.");
            TempFiles.DeleteSession(Path.GetDirectoryName(output));
        }
        catch (Exception ex)
        {
            SetStatus(StatusKind.Error, ex.Message.Split('\n')[0]);
            Toast.Show(this, false, "Konwersja nie powiodła się", ex.Message.Split('\n')[0]);
            AppendLog("BŁĄD: " + ex.Message);
            DetailsExpander.IsExpanded = true;
            TempFiles.DeleteSession(Path.GetDirectoryName(output));
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            ConvertLabel.Text = "Konwertuj i kopiuj do schowka";
            ConvertIcon.Text = "";
            DiscordCard.IsEnabled = MessengerCard.IsEnabled = CustomCard.IsEnabled = true;
            CodecBox.IsEnabled = IncludeAudioBox.IsEnabled = FpsBox.IsEnabled = HeightBox.IsEnabled = SpeedBox.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private void SetStatus(StatusKind kind, string text)
    {
        StatusText.Text = text;
        var res = Application.Current.Resources;
        SpinRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        SpinRotate.Angle = 0;
        switch (kind)
        {
            case StatusKind.Busy:
                StatusIcon.Text = ""; // synchronizacja – kręcące się kółko
                StatusIcon.Foreground = (Brush)res["AccentLightBrush"];
                StatusText.Foreground = (Brush)res["TextBrush"];
                SpinRotate.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.2)) { RepeatBehavior = RepeatBehavior.Forever });
                break;
            case StatusKind.Success:
            case StatusKind.Ready:
                StatusIcon.Text = "";
                StatusIcon.Foreground = (Brush)res["SuccessBrush"];
                StatusText.Foreground = kind == StatusKind.Success ? (Brush)res["TextBrush"] : (Brush)res["SubtextBrush"];
                break;
            case StatusKind.Error:
                StatusIcon.Text = "";
                StatusIcon.Foreground = (Brush)res["DangerBrush"];
                StatusText.Foreground = (Brush)res["DangerBrush"];
                break;
            default:
                StatusIcon.Text = "";
                StatusIcon.Foreground = (Brush)res["SubtextBrush"];
                StatusText.Foreground = (Brush)res["SubtextBrush"];
                break;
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
        if (SaveCopy(_result, Path.GetFileName(_result))) SetStatus(StatusKind.Success, "Zapisano.");
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (MoreButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = MoreButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            menu.IsOpen = true;
        }
    }

    private void SaveOriginal_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        if (SaveCopy(_recording, $"Nagranie_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_oryginal.mp4"))
            SetStatus(StatusKind.Success, "Zapisano oryginał.");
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
            DarkDialog.ShowModal(this, "Nie udało się zapisać pliku:\n" + ex.Message, "Nagrywarka", DialogKind.Error);
            return false;
        }
    }

    private void ShowFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_result != null && File.Exists(_result))
            Process.Start("explorer.exe", $"/select,\"{_result}\"");
    }

    // ---------- pomocnicze ----------

    /// <summary>Wypełnia opcje konwersji z ustawień (też po powrocie do okna – mogły się zmienić gdzie indziej).</summary>
    private void UpdateSettingsText()
    {
        if (!IsInitialized || _cts != null) return;
        var s = _settings;
        bool was = _loadingUi;
        _loadingUi = true;
        MainWindow.Fill(CodecBox, new[]
        {
            ("AV1 – najmniejszy plik", VideoCodec.AV1),
            ("HEVC – mniejszy, słabsza zgodność", VideoCodec.HEVC),
            ("H.264 – najlepsza zgodność", VideoCodec.H264),
        }, s.Codec);
        IncludeAudioBox.IsChecked = s.IncludeAudio;
        MainWindow.Fill(FpsBox, new[] { ("Auto", "auto"), ("60", "60"), ("30", "30"), ("15", "15"), ("10", "10"), ("7.5", "7.5"), ("5", "5") }, s.Fps);
        MainWindow.Fill(HeightBox, new[]
        {
            ("Oryginalna", 0), ("Auto", -1), ("1080p", 1080), ("900p", 900), ("720p", 720), ("540p", 540), ("480p", 480),
        }, s.MaxHeight);
        MainWindow.Fill(SpeedBox, new[] { 1.0, 1.25, 1.5, 2.0, 2.5, 3.0 }
            .Select(v => (v.ToString("0.##", CultureInfo.CurrentCulture) + "×", v)), s.Speed);
        _loadingUi = was;
        UpdateRangeText();
    }
    private void UpdateRangeText()
    {
        var len = Math.Max(0, Timeline.End - Timeline.Start);
        var speed = _settings.Speed;
        var outLen = len / speed;
        StartTimeText.Text = Fmt(Timeline.Start);
        EndTimeText.Text = Fmt(Timeline.End);
        LengthText.Text = FmtShort(len);

        var info = Math.Abs(speed - 1) > 0.001 ? $"po przyspieszeniu {FFmpeg.Inv(speed)}×: {FmtShort(outLen)}" : "długość po przycięciu";
        var window = _settings.Window(_settings.Target);
        if (window != null && outLen > 0.05)
        {
            var kbps = VideoConverter.EstimateVideoKbps(window, outLen, _settings.IncludeAudio);
            var quality = kbps >= 6000 ? "bardzo dobra" : kbps >= 2500 ? "dobra" : kbps >= 1000 ? "średnia" : "słaba – przytnij lub przyspiesz";
            info += $"  ·  obraz ≈ {kbps} kb/s ({quality})";
        }
        RangeText.Text = info;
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

    private static string FmtShort(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, s));
        if (t.TotalHours >= 1) return t.ToString(@"h\:mm\:ss");
        if (t.TotalMinutes >= 1) return t.ToString(@"m\:ss\.f");
        return s.ToString("0.0", CultureInfo.CurrentCulture) + " s";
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
            var answer = DarkDialog.ShowModal(this,
                "Nagranie nie zostało ani skopiowane, ani zapisane.\nZamknąć i usunąć je?",
                "Nagrywarka", DialogKind.Question, primary: "Usuń i zamknij", secondary: "Wróć");
            if (answer != true) { e.Cancel = true; return; }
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
