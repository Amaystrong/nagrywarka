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
    /// <summary>Plik użytkownika (nie nasze nagranie): nigdy go nie zmieniamy ani nie kasujemy – tylko czytamy.</summary>
    private readonly bool _external;
    private readonly string _baseName = "Nagranie";
    private bool _usingProxy;
    private MediaInfo? _info;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private bool _playing;
    private bool _mediaReady;
    private CancellationTokenSource? _cts;
    private string? _result;          // gotowy plik (w schowku)
    private List<string> _resultFiles = new(); // wszystkie części (gdy film podzielono)
    private bool _resultStale = true; // zmieniono przycięcie/cel po konwersji
    private bool _saved;
    private bool _loadingUi;

    private enum StatusKind { Ready, Busy, Success, Error, Info }

    public EditorWindow(string recording, string sessionDir, AppSettings settings, bool external = false)
    {
        _external = external;
        if (external) _baseName = SafeName(Path.GetFileNameWithoutExtension(recording));
        InitializeComponent();
        DarkWindow.Apply(this);
        WindowTitleBar.Title = Title = $"Nagrywarka {Updater.Current} — przytnij i wyślij"; // numer wersji w tytule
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
        Timeline.ScrubRequested += t =>
        {
            // przeciąganie uchwytów przycinania – też bez trzasków z głośników
            MuteForScrub();
            PausePlayback();
            SeekTo(t);
        };
        Timeline.SeekRequested += t => SeekTo(t);
        // przeciąganie znacznika: pauza na czas przeciągania, podgląd przewijany raz na klatkę ekranu, potem wznowienie
        Timeline.PlayheadDragStarted += () =>
        {
            _resumeAfterDrag = _playing;
            PausePlayback();
            // bez „strzałów” z głośników przy przewijaniu – podgląd wyciszony na czas przeciągania
            MuteForScrub();
            CompositionTarget.Rendering += OnScrubFrame;
        };
        Timeline.PlayheadDragged += t => _scrubTarget = t;
        Timeline.PlayheadDragEnded += () =>
        {
            CompositionTarget.Rendering -= OnScrubFrame;
            if (_scrubTarget is { } t) { _scrubTarget = null; SeekTo(t); }
            if (_resumeAfterDrag && _mediaReady)
            {
                _resumeAfterDrag = false;
                if (Timeline.Position >= Timeline.Start && Timeline.Position < Timeline.End - 0.05) PlayFromTimeline();
            }
        };

        Player.MediaOpened += (_, _) =>
        {
            _mediaReady = true;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            Player.Pause();
            SeekTo(Timeline.Start);
        };
        Player.MediaFailed += async (_, e) =>
        {
            _mediaReady = false;
            AppendLog("Podgląd: " + e.ErrorException?.Message);
            // plik spoza programu, którego podgląd nie umie odtworzyć – robimy kopię podglądową (konwersja i tak bierze oryginał)
            if (_external && !_usingProxy && _info != null && await UseProxyAsync()) return;
            PreviewError.Visibility = Visibility.Visible;
        };
        Player.MediaEnded += (_, _) => { PausePlayback(); SeekTo(Timeline.Start); };

        SetupDrawing();
        SetupZoom();
        SetupCuts(); // 2.1.0

        _timer.Tick += (_, _) => OnTick();
        Loaded += OnLoaded;
        PreviewKeyDown += OnKey;
        // w wąskim oknie karty celu w dwóch rzędach (3 + 2) – napisy się nie ucinają
        SizeChanged += (_, _) => CardsGrid.Columns = ActualWidth < 900 ? 3 : 5;
        RecentFiles.Changed += UpdateCopyLast;
        Closed += (_, _) => { RecentFiles.Changed -= UpdateCopyLast; _factorCts?.Cancel(); _factorTimer?.Stop(); };
        Loaded += (_, _) => UpdateCopyLast();
        Activated += (_, _) =>
        {
            UpdateCopyLast();
            // ustawienia (także cel) mogły się zmienić w oknie głównym
            if (_cts == null && _settings.Target != CurrentCardTarget())
            {
                bool was = _loadingUi;
                _loadingUi = true;
                SelectTargetCard(_settings.Target);
                _loadingUi = was;
                UpdateRangeText();
            }
            UpdateCustomCard();
            UpdateSettingsText();
        };
    }

    // ---- 1.8.0: głośność ścieżek ----
    private AudioTracks.Layout? _tracks;
    private double _sysVolBeforeMute = 100, _micVolBeforeMute = 100;

#if DEBUG
    internal AudioMix? TestMix => CurrentMix();
#endif
    /// <summary>Głośności do konwersji; null = nagranie bez osobnych ścieżek (jak w 1.7.6).</summary>
    private AudioMix? CurrentMix() => _tracks is { HasSeparate: true } t
        ? new AudioMix(SysVolSlider.Value / 100, MicVolSlider.Value / 100, t.System, t.Mic,
            DenoiseBox.IsChecked == true && t.Mic != null ? _denoisedMic : null) : null;

    // ---- odszumianie mikrofonu ----
    private string? _denoisedMic;
    private Task<string?>? _denoiseTask;
    private NAudio.Wave.WasapiOut? _listenOut;

    private Task<string?> EnsureDenoisedAsync()
    {
        if (DenoiseBox.IsChecked != true || _tracks?.Mic is not { } mic) return Task.FromResult<string?>(null);
        double strength = DenoiseSlider.Value / 100;
        var task = _denoiseTask = Task.Run(async () =>
        {
            try { return (string?)await MicDenoiser.DenoiseAsync(_recording, mic, strength); }
            catch (Exception ex) { Log.Write("odszumianie: " + ex.Message.Split('\n')[0]); return null; }
        });
        _ = task.ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            if (_denoiseTask == task) { _denoisedMic = t.Result; MarkStale(); }
        }));
        return task;
    }

    private void Denoise_Changed(object sender, RoutedEventArgs e)
    {
        _denoisedMic = null;
        _ = EnsureDenoisedAsync();
        if (_cts == null) MarkStale();
    }

    private void DenoiseStrength_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsInitialized || DenoiseBox == null || DenoiseBox.IsChecked != true) return;
        _denoisedMic = null;
        _ = EnsureDenoisedAsync();
    }

    /// <summary>
    /// Odsłuch 8 s od bieżącego miejsca: dźwięk tak, jak będzie w wyniku (suwaki, wyciszenie, odszumianie).
    /// Podgląd wideo gra ścieżkę „mix” z nagrania – suwaków nie da się w nim usłyszeć na żywo, stąd ten przycisk.
    /// </summary>
    private async void ListenMic_Click(object sender, RoutedEventArgs e)
    {
        if (_listenOut != null) { StopListening(); return; }
        if (_tracks is not { HasSeparate: true }) return;
        try
        {
            ListenMicButton.Content = SysListenButton.Content = "\uE71A";
            PausePlayback();
            if (DenoiseBox.IsChecked == true && _tracks.Mic != null && _denoisedMic == null) _denoisedMic = await (_denoiseTask ?? EnsureDenoisedAsync());
            var mix = CurrentMix()!;
            double at = Player.Position.TotalSeconds;
            var wav = Path.Combine(Path.GetDirectoryName(_recording)!, "odsluch.wav");
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-ss", FFmpeg.Inv(at, "0.000"), "-t", "8", "-i", _recording };
            int micIn = -1;
            if (mix.MicFile != null) { args.AddRange(new[] { "-ss", FFmpeg.Inv(at, "0.000"), "-t", "8", "-i", mix.MicFile }); micIn = 1; }
            var graph = mix.Graph(null, micIn);
            if (mix.AllMuted) { StopListening(); return; }
            if (graph != null) args.AddRange(new[] { "-filter_complex", graph, "-map", "[aout]" });
            else args.AddRange(new[] { "-map", "0:a:0" });
            args.AddRange(new[] { "-ac", "2", "-ar", "48000", wav });
            var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args);
            if (r.ExitCode != 0 || !File.Exists(wav) || _tracks == null) { StopListening(); return; }
            var reader = new NAudio.Wave.WaveFileReader(wav);
            _listenOut = new NAudio.Wave.WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 100);
            _listenOut.Init(reader);
            _listenOut.PlaybackStopped += (_, _) => { reader.Dispose(); Dispatcher.BeginInvoke(StopListening); };
            _listenOut.Play();
        }
        catch (Exception ex) { Log.Write("odsłuch: " + ex.Message); StopListening(); }
    }

    private void StopListening()
    {
        var o = _listenOut; _listenOut = null;
        try { o?.Stop(); o?.Dispose(); } catch { }
        ListenMicButton.Content = SysListenButton.Content = "\uE768";
    }

    /// <summary>Pokazuje suwaki tylko dla ścieżek, które są w pliku.</summary>
    private async Task LoadTracksAsync()
    {
        try
        {
            var info = _info ?? await MediaInfo.ProbeAsync(_recording);
            _tracks = info.Tracks;
            SysVolPanel.Visibility = _tracks.System != null ? Visibility.Visible : Visibility.Collapsed;
            MicVolPanel.Visibility = _tracks.Mic != null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { _tracks = null; }
    }

    private void TrackVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsInitialized || SysVolText == null || MicVolText == null) return;
        SysVolText.Text = $"{SysVolSlider.Value:0} %";
        MicVolText.Text = $"{MicVolSlider.Value:0} %";
        SysVolMute.Content = SysVolSlider.Value <= 0 ? "\uE74F" : "\uE767";
        MicVolMute.Content = MicVolSlider.Value <= 0 ? "\uE74F" : "\uE767";
        if (_cts == null) MarkStale();
    }

    private void TrackMute_Click(object sender, RoutedEventArgs e)
    {
        bool sys = sender == SysVolMute;
        var slider = sys ? SysVolSlider : MicVolSlider;
        if (slider.Value > 0)
        {
            if (sys) _sysVolBeforeMute = slider.Value; else _micVolBeforeMute = slider.Value;
            slider.Value = 0;
        }
        else slider.Value = sys ? _sysVolBeforeMute : _micVolBeforeMute;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            double duration;
            if (_external)
            {
                // plik z dysku: obrót z telefonu, zmienny FPS, brak dźwięku, nietypowy kodek
                _info = await MediaInfo.ProbeAsync(_recording);
                duration = _info.Duration;
                _videoW = _info.Width; _videoH = _info.Height;
                Annotations.VideoSize = new Size(_videoW, _videoH); Crop.VideoSize = Annotations.VideoSize;
                if (!_info.HasAudio) IncludeAudioBox.ToolTip = "Ten film nie ma dźwięku.";
                AppendLog($"Plik: {Path.GetFileName(_recording)} – {_info.Codec}, {_info.Width}×{_info.Height}" +
                    (_info.Rotation != 0 ? $", obrót {_info.Rotation}°" : "") + (_info.VariableFps ? ", zmienny FPS" : $", {_info.Fps:0.##} FPS") +
                    (_info.HasAudio ? "" : ", bez dźwięku"));
            }
            else
            {
                duration = await FFmpeg.GetDurationAsync(_recording);
                if (await FFmpeg.GetVideoSizeAsync(_recording) is { } size)
                {
                    _videoW = size.W; _videoH = size.H;
                    Annotations.VideoSize = new Size(size.W, size.H); Crop.VideoSize = Annotations.VideoSize;
                }
            }
            Timeline.Duration = duration;
            AnnTrack.Duration = duration;
            ZoomTrackBar.Duration = duration;
            _ = LoadZoomSourceAsync();
            _ = LoadTracksAsync(); // 1.8.0: suwaki głośności, gdy nagranie ma osobne ścieżki
            Log.Write($"edytor: {_recording} czas {duration:0.0}s wideo {_videoW}x{_videoH}; okno {ActualWidth:0}x{ActualHeight:0} stan {WindowState}; DPI {VisualTreeHelper.GetDpi(this).PixelsPerDip:0.##}; podgląd {Annotations.ActualWidth:0}x{Annotations.ActualHeight:0}");
            UpdateRangeText();
        }
        catch (Exception ex)
        {
            SetStatus(StatusKind.Error, "Nie udało się odczytać nagrania: " + ex.Message);
            ConvertButton.IsEnabled = false;
            return;
        }

        if (_external && _info is { NeedsPreviewProxy: true }) await UseProxyAsync();
        else
        {
            Player.Source = new Uri(_recording);
            Player.Pause(); // przy LoadedBehavior=Manual otwiera plik i pokazuje pierwszą klatkę
        }
        _timer.Start();
        if (!App.TestMode) Activate(); // testy pamięci: okno poza ekranem nie zabiera fokusu

        if (_settings.ConvertImmediately) await ConvertAsync();
    }

    // ---------- odtwarzanie ----------

    private void OnTick()
    {
        if (!_mediaReady) return;
        if (_playing && _playFrames) return; // 2.0.0: w trakcie odtwarzania znacznik i podgląd co klatkę ekranu (OnPlayFrame)
        var pos = Player.Position.TotalSeconds;
        if (_playing)
        {
            double nowT = _playClock.Elapsed.TotalSeconds;
            if (IgnoreStaleAfterSkip(pos, nowT)) pos = _skipFloor;
            if (SkipCutDuringPlay(pos, nowT) is { } skipped) { if (double.IsNaN(skipped)) return; pos = skipped; }
            Timeline.Position = pos;
            if (pos >= Timeline.End)
            {
                PausePlayback();
                SeekTo(Timeline.Start);
            }
        }
        TimeText.Text = $"{Fmt(Timeline.Position)} / {Fmt(Timeline.Duration)}";
        Annotations.Time = Timeline.Position;
        Blurs.Time = Timeline.Position;
        UpdateZoomPreview(Timeline.Position);
    }

    private double? _scrubTarget;
    // 2.1.3: podgląd wyciszony od otwarcia (IsMuted w XAML) – dźwięk włącza dopiero odtwarzanie (RestoreSound w PlayFromTimeline)
    private bool _scrubMuted = true, _mutedBeforeScrub, _resumeAfterDrag;
    /// <summary>Tylko testy: zachowanie sprzed 2.1.3 (przewijanie przy pauzie bez wyciszenia).</summary>
    internal static bool TestOldSeekSound;

    // UWAGA (przyczyna błędu z 1.6.4): zmiana IsMuted / Volume w WPF MediaElement przy pauzie przestawia podgląd
    // na pierwszą klatkę filmu. Dlatego wyciszamy tylko na początku przeciągania (potem i tak jest przewinięcie),
    // a dźwięk przywracamy dopiero tuż przed odtwarzaniem – i od razu ustawiamy pozycję jeszcze raz.
    private void MuteForScrub()
    {
        if (_scrubMuted) return;
        _mutedBeforeScrub = Player.IsMuted;
        _scrubMuted = true;
        Player.IsMuted = true;
        if (_mediaReady) Player.Position = TimeSpan.FromSeconds(Timeline.Position);
    }

    private void RestoreSound()
    {
        if (!_scrubMuted) return;
        _scrubMuted = false;
        Player.IsMuted = _mutedBeforeScrub; // pozycję ustawia PlayFromTimeline() po Play() – inaczej film rusza od 0
    }

    /// <summary>Odtwarzanie od pozycji znacznika z przywróconym dźwiękiem (kolejność: dźwięk, Play, pozycja – sprawdzona testem).</summary>
    private void PlayFromTimeline()
    {
        RestoreSound();
        Player.Play();
        Player.Position = TimeSpan.FromSeconds(Timeline.Position);
        _playing = true;
        PlayButton.Content = ""; // pauza
        StartPlayFrames();
    }

    private void OnScrubFrame(object? sender, EventArgs e)
    {
        if (_scrubTarget is not { } t) return;
        _scrubTarget = null;
        SeekTo(t);
    }

    private void SeekTo(double t)
    {
        // 2.1.3: przy pauzie każde przewinięcie (strzałki, kliknięcie w oś, skok do wycięcia…) bez dźwięku – MediaElement
        // z ScrubbingEnabled odtwarza po przewinięciu ułamek sekundy dźwięku („strzał” z głośników). W trakcie odtwarzania bez zmian.
        if (!_playing && !TestOldSeekSound) MuteForScrub();
        Timeline.Position = t;
        Annotations.Time = Timeline.Position;
        Blurs.Time = Timeline.Position;
        UpdateZoomPreview(Timeline.Position);
        if (_mediaReady) Player.Position = TimeSpan.FromSeconds(t);
        TimeText.Text = $"{Fmt(t)} / {Fmt(Timeline.Duration)}";
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void TogglePlay()
    {
        if (!_mediaReady) return;
        if (_playing) { PausePlayback(); return; }
        if (Timeline.Position < Timeline.Start || Timeline.Position >= Timeline.End - 0.05) SeekTo(Timeline.Start);
        SkipCutAtStart(); // 2.1.0: start w wyciętym kawałku – od jego końca
        PlayFromTimeline();
    }

    private void PausePlayback()
    {
        if (_mediaReady) Player.Pause();
        _playing = false;
        PlayButton.Content = ""; // odtwórz
        StopPlayFrames();
    }

    private void SetStart_Click(object sender, RoutedEventArgs e) => Timeline.SetStart(Timeline.Position);
    private void SetEnd_Click(object sender, RoutedEventArgs e) => Timeline.SetEnd(Timeline.Position);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { UndoAny(); e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.X when Keyboard.Modifiers == ModifierKeys.None: MarkCut(); e.Handled = true; break;
            case Key.Escape when _pendingCut != null: CancelPendingCut(); SetStatus(StatusKind.Info, "Anulowano wycinanie."); e.Handled = true; break;
            case Key.C when Keyboard.Modifiers == ModifierKeys.None: SetCropMode(!Crop.Active); e.Handled = true; break;
            case Key.Enter when Crop.Active: SetCropMode(false); e.Handled = true; break;
            case Key.Escape when Crop.Active: SetCropMode(false); e.Handled = true; break;
            case Key.Delete when ZoomTrackBar.Selected != null && Annotations.Selected == null: DeleteZoomBlock(); e.Handled = true; break;
            case Key.Delete: DeleteSelected(); e.Handled = true; break;
            case Key.Z when Keyboard.Modifiers == ModifierKeys.None: AddZoomBlockAtPlayhead(); e.Handled = true; break;
            case Key.Escape when Annotations.Tool != null: SetTool(null); e.Handled = true; break;
            case Key.V when Keyboard.Modifiers == ModifierKeys.None: SetTool(null); e.Handled = true; break;
            case Key.A when Keyboard.Modifiers == ModifierKeys.None: SetTool(AnnotationKind.Arrow); e.Handled = true; break;
            case Key.R when Keyboard.Modifiers == ModifierKeys.None: SetTool(AnnotationKind.Box); e.Handled = true; break;
            case Key.T when Keyboard.Modifiers == ModifierKeys.None: SetTool(AnnotationKind.Text); e.Handled = true; break;
            case Key.P when Keyboard.Modifiers == ModifierKeys.None: SetTool(AnnotationKind.Pen); e.Handled = true; break;
            case Key.B when Keyboard.Modifiers == ModifierKeys.None: SetTool(AnnotationKind.Blur); e.Handled = true; break;
            case Key.Space: TogglePlay(); e.Handled = true; break;
            case Key.Enter: if (ConvertButton.IsEnabled && _cts == null) _ = ConvertAsync(); e.Handled = true; break;
            case Key.I: Timeline.SetStart(Timeline.Position); e.Handled = true; break;
            case Key.O: Timeline.SetEnd(Timeline.Position); e.Handled = true; break;
            case Key.Left: PausePlayback(); SeekTo(Math.Max(0, Timeline.Position - 1)); e.Handled = true; break;
            case Key.Right: PausePlayback(); SeekTo(Math.Min(Timeline.Duration, Timeline.Position + 1)); e.Handled = true; break;
        }
    }

    // ---------- rysowanie (strzałki / ramki) ----------

    private readonly List<Annotation> _ann = new();
    private readonly Stack<List<Annotation>> _undo = new();
    private int _videoW = 1920, _videoH = 1080;
    private RegionSelector.BarToggle? _toolSelect, _toolArrow, _toolBox;
    private ComboBox? _thicknessBox;
    private readonly List<Button> _swatches = new();

    private static readonly (string Name, Color Color)[] DrawColors =
    {
        ("Czerwony", Color.FromRgb(0xFF, 0x3B, 0x3B)), ("Żółty", Color.FromRgb(0xFF, 0xD4, 0x00)),
        ("Zielony", Color.FromRgb(0x3B, 0xD1, 0x6F)), ("Niebieski", Color.FromRgb(0x3E, 0xA6, 0xFF)), ("Biały", Colors.White),
    };

    private void SetupDrawing()
    {
        Annotations.Items = _ann;
        AnnTrack.Items = _ann;
        Blurs.Items = _ann;
        Blurs.Source = Player;
        Annotations.BlurMoved += () => { Blurs.VideoSize = Annotations.VideoSize; Blurs.Time = Annotations.Time; Blurs.Refresh(); };
        Annotations.NewTimes = () =>
        {
            // domyślnie 3 s od pozycji odtwarzania, ZAWSZE w przyciętym zakresie: przy końcu filmu początek cofa się,
            // a krótki film (< 3 s) – rysunek przez cały czas. Dzięki temu nowy rysunek jest od razu widoczny.
            double rs = Timeline.Start, re = Timeline.End;
            double len = Math.Min(3, Math.Max(0.2, re - rs));
            double s = Math.Clamp(Timeline.Position, rs, Math.Max(rs, re - len));
            return (s, s + len);
        };
        Timeline.RangeChanged += ClampAnnotationsToRange;
        // kliknięcie na podglądzie kończy edycję tekstu (warstwa nie bierze fokusu, więc pole samo by go nie straciło)
        Annotations.PreviewMouseLeftButtonDown += (_, _) => { if (_editing != null) EndTextEdit(true); };
        Annotations.BeforeChange += PushUndo;
        AnnTrack.BeforeChange += PushUndo;
        Annotations.Changed += AnnotationsChanged;
        AnnTrack.Changed += AnnotationsChanged;
        Annotations.SelectionChanged += () =>
        {
            AnnTrack.Selected = Annotations.Selected;
            AnnTrack.Refresh();
            if (Annotations.Selected is { Kind: AnnotationKind.Text } t && _fontSizeBox != null)
                _fontSizeBox.Text = ((int)Math.Round(t.TextSize * 1080)).ToString(); // pokaż rozmiar zaznaczonego tekstu
        };
        AnnTrack.SelectRequested += a =>
        {
            Annotations.Select(a);
            // zaznaczony rysunek poza bieżącym czasem → przewiń do jego początku, żeby był widoczny
            if (a != null && !a.VisibleAt(Timeline.Position)) { PausePlayback(); SeekTo(a.Start); }
        };
        BuildDrawToolbar();
    }

    private RegionSelector.BarToggle? _toolText, _bgToggle, _toolPen, _toolCrop, _toolBlur;
    private ComboBox? _fontBox;

    private void BuildDrawToolbar()
    {
        var res = Application.Current.Resources;
        DrawToolbar.Children.Add(new TextBlock { Text = "Rysuj:", Foreground = (Brush)res["SubtextBrush"], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) });
        _toolSelect = new RegionSelector.BarToggle { ShowSlash = false };
        _toolArrow = new RegionSelector.BarToggle { ShowSlash = false, Margin = new Thickness(6, 0, 0, 0) };
        _toolBox = new RegionSelector.BarToggle { ShowSlash = false, Margin = new Thickness(6, 0, 0, 0) };
        _toolText = new RegionSelector.BarToggle { ShowSlash = false, Margin = new Thickness(6, 0, 0, 0) };
        _toolSelect.Click += (_, _) => SetTool(null);
        _toolArrow.Click += (_, _) => SetTool(AnnotationKind.Arrow);
        _toolBox.Click += (_, _) => SetTool(AnnotationKind.Box);
        _toolText.Click += (_, _) => SetTool(AnnotationKind.Text);
        _toolPen = new RegionSelector.BarToggle { ShowSlash = false, Margin = new Thickness(6, 0, 0, 0) };
        _toolPen.Click += (_, _) => SetTool(AnnotationKind.Pen);
        DrawToolbar.Children.Add(_toolSelect);
        DrawToolbar.Children.Add(_toolPen);
        DrawToolbar.Children.Add(_toolArrow);
        DrawToolbar.Children.Add(_toolBox);
        DrawToolbar.Children.Add(_toolText);
        // 1.9.0: rozmycie fragmentu (np. dane, hasła) – prostokąt jak ramka
        _toolBlur = new RegionSelector.BarToggle { ShowSlash = false, Margin = new Thickness(6, 0, 0, 0) };
        _toolBlur.Click += (_, _) => SetTool(AnnotationKind.Blur);
        DrawToolbar.Children.Add(_toolBlur);
        // kadrowanie: osobny tryb (rysunki zostają na swoim miejscu – kadr obejmuje je tak jak obraz)
        _toolCrop = new RegionSelector.BarToggle { ShowSlash = false, Margin = new Thickness(6, 0, 0, 0) };
        _toolCrop.Click += (_, _) => SetCropMode(!Crop.Active);
        DrawToolbar.Children.Add(_toolCrop);
        Crop.CropChanged += () => { MarkStale(); UpdateCropToggle(); UpdateRangeText(); };
        UpdateCropToggle();
        DrawToolbar.Children.Add(Separator());

        foreach (var (name, color) in DrawColors)
        {
            var b = new Button { Width = 22, Height = 22, Margin = new Thickness(0, 0, 6, 0), ToolTip = name, Cursor = Cursors.Hand, Tag = color, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
            b.Click += (_, _) => SetColor(color);
            _swatches.Add(b);
            DrawToolbar.Children.Add(b);
        }
        DrawToolbar.Children.Add(Separator());

        _thicknessBox = new ComboBox { Width = 100, Height = 32, Margin = new Thickness(0), Focusable = false, ToolTip = "Grubość linii (strzałka, ramka)" };
        MainWindow.Fill(_thicknessBox, new[] { ("Cienka", 4.0), ("Średnia", 7.0), ("Gruba", 11.0) }, 7.0);
        _thicknessBox.SelectionChanged += (_, _) =>
        {
            var th = MainWindow.Selected(_thicknessBox, 7.0);
            Annotations.CurrentThickness = th;
            if (Annotations.Selected is { Kind: not AnnotationKind.Text } s && Math.Abs(s.Thickness - th) > 0.01) { PushUndo(); s.Thickness = th; AnnotationsChanged(); }
        };
        DrawToolbar.Children.Add(_thicknessBox);

        _fontBox = new ComboBox { Width = 150, Height = 32, Margin = new Thickness(8, 0, 0, 0), Focusable = false, ToolTip = "Czcionka tekstu" };
        MainWindow.Fill(_fontBox, new[] { ("Montserrat ExtraBold", "Montserrat"), ("Segoe UI Semibold", "Segoe") }, "Montserrat");
        _fontBox.SelectionChanged += (_, _) =>
        {
            var f = MainWindow.Selected(_fontBox, "Montserrat");
            Annotations.CurrentFont = f;
            if (Annotations.Selected is { Kind: AnnotationKind.Text } s && s.Font != f) { PushUndo(); s.Font = f; AnnotationsChanged(); }
        };
        DrawToolbar.Children.Add(_fontBox);

        // rozmiar czcionki: liczba w punktach względem filmu 1080p (8–200); kliknięcie = suwak w okienku, kółko myszy, strzałki ▲▼
        _fontSizeBox = new TextBox { Width = 46, Height = 32, Margin = new Thickness(8, 0, 0, 0), Text = "70", VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, IsReadOnly = true, IsReadOnlyCaretVisible = false, Focusable = false, Cursor = Cursors.Hand,
            ToolTip = "Rozmiar czcionki (pkt przy filmie 1080p, 8–200). Kliknij – suwak; kółko myszy też zmienia." };
        // otwieranie przy puszczeniu przycisku – okienko otwarte przy wciśnięciu zamykałoby się od razu (StaysOpen = false)
        _fontSizeBox.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
        _fontSizeBox.PreviewMouseLeftButtonUp += (_, e) => { ToggleFontPopup(); e.Handled = true; };
        _fontSizeBox.PreviewMouseWheel += (_, e) => { StepFontSize(e.Delta > 0 ? +2 : -2); e.Handled = true; };
        BuildFontPopup();
        var up = new Button { Style = (Style)res["IconButton"], Content = "", Width = 20, Height = 15, FontSize = 9, Focusable = false, ToolTip = "Większa czcionka" };
        var down = new Button { Style = (Style)res["IconButton"], Content = "", Width = 20, Height = 15, FontSize = 9, Focusable = false, ToolTip = "Mniejsza czcionka", Margin = new Thickness(0, 2, 0, 0) };
        _fontUp = up;
        up.Click += (_, _) => StepFontSize(+2);
        down.Click += (_, _) => StepFontSize(-2);
        var arrows = new StackPanel { Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        arrows.Children.Add(up);
        arrows.Children.Add(down);
        DrawToolbar.Children.Add(_fontSizeBox);
        DrawToolbar.Children.Add(arrows);
        DrawToolbar.Children.Add(new TextBlock { Text = "pkt", Foreground = (Brush)res["SubtextBrush"], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) });

        _bgToggle = new RegionSelector.BarToggle { ShowSlash = false, Margin = new Thickness(8, 0, 0, 0) };
        _bgToggle.Click += (_, _) =>
        {
            Annotations.CurrentTextBackground = !Annotations.CurrentTextBackground;
            UpdateBgToggle();
            if (Annotations.Selected is { Kind: AnnotationKind.Text } s) { PushUndo(); s.TextBackground = Annotations.CurrentTextBackground; AnnotationsChanged(); }
        };
        DrawToolbar.Children.Add(_bgToggle);
        UpdateBgToggle();
        DrawToolbar.Children.Add(Separator());

        var undo = new Button { Style = (Style)res["IconButton"], Content = "", Width = 34, Height = 32, ToolTip = "Cofnij (Ctrl+Z)", Focusable = false };
        undo.Click += (_, _) => UndoAny();
        var del = new Button { Style = (Style)res["IconButton"], Content = "", Width = 34, Height = 32, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Usuń zaznaczony rysunek (Delete)", Focusable = false };
        del.Click += (_, _) => DeleteSelected();
        DrawToolbar.Children.Add(undo);
        DrawToolbar.Children.Add(del);

        Annotations.TextEditRequested += (a, isNew) => BeginTextEdit(a, isNew);
        Annotations.Hint += h => SetStatus(StatusKind.Info, h);
        SetTool(AnnotationKind.Pen); // domyślnie Pędzel – od razu można rysować (wybrane narzędzie jest podświetlone)
        SetColor(DrawColors[0].Color);
    }

    private TextBox? _fontSizeBox;
    private Button? _fontUp;

    private void StepFontSize(int delta)
    {
        if (_fontSizeBox == null) return;
        int v = int.TryParse(_fontSizeBox.Text, out var cur) ? cur : 70;
        _fontSizeBox.Text = Math.Clamp(v + delta, 8, 200).ToString();
        CommitFontSize();
    }

    /// <summary>Rozmiar w pkt (film 1080p) → TextSize jako część wysokości filmu; działa na nowy i zaznaczony tekst.</summary>
    /// <param name="undo">false = bez nowego kroku cofania (kolejne ruchy tego samego suwaka).</param>
    private void CommitFontSize(bool undo = true)
    {
        if (_fontSizeBox == null) return;
        int pt = Math.Clamp(int.TryParse(_fontSizeBox.Text, out var v) ? v : 70, 8, 200);
        _fontSizeBox.Text = pt.ToString();
        if (_fontSlider != null && (int)Math.Round(_fontSlider.Value) != pt) { _syncingSlider = true; _fontSlider.Value = pt; _syncingSlider = false; }
        if (_fontPopupValue != null) _fontPopupValue.Text = $"{pt} pkt";
        double z = pt / 1080.0;
        Annotations.CurrentTextSize = z;
        if ((_editing ?? Annotations.Selected) is { Kind: AnnotationKind.Text } s && Math.Abs(s.TextSize - z) > 0.00001)
        {
            if (undo) PushUndo();
            s.TextSize = z;
            AnnotationsChanged();
        }
    }

    // ---------- okienko z suwakiem rozmiaru czcionki ----------

    private System.Windows.Controls.Primitives.Popup? _fontPopup;
    private Slider? _fontSlider;
    private TextBlock? _fontPopupValue;
    private bool _syncingSlider;
    private bool _fontUndoPushed; // jeden krok cofania na jedno otwarcie suwaka
    private long _fontPopupClosedAt;

    private void BuildFontPopup()
    {
        var res = Application.Current.Resources;
        _fontSlider = new Slider
        {
            Minimum = 8, Maximum = 200, Value = 70, Width = 240, SmallChange = 1, LargeChange = 10,
            IsSnapToTickEnabled = true, TickFrequency = 1, Focusable = false, VerticalAlignment = VerticalAlignment.Center,
            IsMoveToPointEnabled = true,
        };
        _fontPopupValue = new TextBlock
        {
            Text = "70 pkt", Width = 62, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)res["TextBrush"], FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 0, 0),
        };
        _fontSlider.ValueChanged += (_, e) =>
        {
            if (_syncingSlider || _fontSizeBox == null) return;
            _fontSizeBox.Text = ((int)Math.Round(e.NewValue)).ToString();
            CommitFontSize(undo: !_fontUndoPushed); // tekst zmienia się na żywo
            if (Annotations.Selected is { Kind: AnnotationKind.Text } || _editing != null) _fontUndoPushed = true;
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "8", Foreground = (Brush)res["DimTextBrush"], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), FontSize = 11 });
        row.Children.Add(_fontSlider);
        row.Children.Add(new TextBlock { Text = "200", Foreground = (Brush)res["DimTextBrush"], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontSize = 11 });
        row.Children.Add(_fontPopupValue);
        var panel = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x23, 0x24, 0x2B)),
            BorderBrush = (Brush)res["BorderBrush"], BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10), Child = row,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.5 },
        };
        panel.PreviewMouseWheel += (_, e) => { StepFontSize(e.Delta > 0 ? +2 : -2); e.Handled = true; };
        _fontPopup = new System.Windows.Controls.Primitives.Popup
        {
            Child = panel, PlacementTarget = _fontSizeBox, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            VerticalOffset = 6, HorizontalOffset = -40, StaysOpen = false, AllowsTransparency = true,
            PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade,
        };
        _fontPopup.Closed += (_, _) => { _fontUndoPushed = false; _fontPopupClosedAt = Environment.TickCount64; };
        // Esc zamyka okienko (zanim edytor potraktuje Esc po swojemu)
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _fontPopup.IsOpen) { _fontPopup.IsOpen = false; e.Handled = true; }
        };
    }

    private void ToggleFontPopup()
    {
        if (_fontPopup == null || _fontSlider == null || _fontSizeBox == null) return;
        if (_fontPopup.IsOpen) { _fontPopup.IsOpen = false; return; }
        if (Environment.TickCount64 - _fontPopupClosedAt < 250) return; // to kliknięcie właśnie zamknęło okienko
        _syncingSlider = true;
        _fontSlider.Value = Math.Clamp(int.TryParse(_fontSizeBox.Text, out var v) ? v : 70, 8, 200);
        _syncingSlider = false;
        _fontPopupValue!.Text = $"{(int)_fontSlider.Value} pkt";
        _fontUndoPushed = false;
        _fontPopup.IsOpen = true;
    }

#if DEBUG
    internal bool TestFontPopupOpen => _fontPopup?.IsOpen == true;
    internal Point TestFontSizeBoxPoint() => _fontSizeBox!.PointToScreen(new Point(_fontSizeBox.ActualWidth / 2, _fontSizeBox.ActualHeight / 2));
    internal Point TestFontSliderPoint(double frac)
    {
        var s = _fontSlider!;
        return s.PointToScreen(new Point(6 + (s.ActualWidth - 12) * frac, s.ActualHeight / 2));
    }
    internal string TestFontSizeText => _fontSizeBox!.Text;
#endif

    private void UpdateBgToggle() =>
        _bgToggle?.Set("", Annotations.CurrentTextBackground, $"Ciemne tło pod tekstem: {(Annotations.CurrentTextBackground ? "wł." : "wył.")}");

    // ---------- tekst: edycja w miejscu ----------

    private Annotation? _editing;
    private bool _editingNew;

    /// <summary>Po zmianie przycięcia czasy rysunków są przycinane do nowego zakresu (nie giną).</summary>
    private void ClampAnnotationsToRange()
    {
        double rs = Timeline.Start, re = Timeline.End;
        bool changed = false;
        foreach (var a in _ann)
        {
            var (s, e) = Ranges.FitToRange(a.Start, a.End, rs, re); // 2.2.1: bez wyjątku przy zaokrągleniu (min > max o 1e-15)
#if DEBUG
            if (TestOldClamp) (s, e) = OldFit(a.Start, a.End, rs, re);
#endif
            if (Math.Abs(s - a.Start) > 0.0001 || Math.Abs(e - a.End) > 0.0001) { a.Start = s; a.End = e; changed = true; }
        }
        if (changed) { Annotations.Refresh(); AnnTrack.Refresh(); }
    }

    private int _undoAtTextStart;

    private void BeginTextEdit(Annotation a, bool isNew)
    {
        if (_editing != null && _editing != a) EndTextEdit(true); // poprzednie pole zamknij (puste zniknie)
        PausePlayback();
        _undoAtTextStart = _undo.Count;
        _editing = a;
        _editingNew = isNew;
        Annotations.Editing = a; // rysunek tekstu ukryty – widać tylko pole edycji (jedna warstwa)
        TextEditor.Text = a.Text;
        RefreshTextEditor();
        TextEditor.Visibility = Visibility.Visible;
        Annotations.Refresh();
        TextEditor.Focus();
        TextEditor.CaretIndex = TextEditor.Text.Length;
    }

    /// <summary>
    /// Pole edycji wygląda jak gotowy tekst: ta sama czcionka, rozmiar, kolor, szerokość i położenie (bez osobnego tła).
    /// Wołane też przy zmianie rozmiaru / koloru / czcionki / tła / szerokości w trakcie edycji.
    /// </summary>
    private void RefreshTextEditor()
    {
        if (_editing is not { } a) return;
        double s = Annotations.ScreenScale;
        var r = Annotations.ScreenRect(a);
        double pad = a.TextPadding(_videoH) * s;
        Canvas.SetLeft(TextEditor, r.Left + pad - 1);
        Canvas.SetTop(TextEditor, r.Top + pad - 1);
        TextEditor.FontFamily = a.Font == "Segoe" ? new FontFamily("Segoe UI") : new FontFamily(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Montserrat");
        TextEditor.FontWeight = a.Font == "Segoe" ? FontWeights.SemiBold : FontWeights.ExtraBold;
        TextEditor.FontSize = Math.Max(6, a.TextSize * _videoH * s);
        TextEditor.Foreground = new SolidColorBrush(a.Color);
        TextEditor.Background = a.TextBackground ? new SolidColorBrush(Color.FromArgb(200, 0x14, 0x14, 0x18)) : Brushes.Transparent;
        // pole o stałej szerokości → zawijanie jak na filmie
        if (a.TextWidth > 1) { TextEditor.Width = a.TextWidth * s + 2; TextEditor.TextWrapping = TextWrapping.Wrap; }
        else { TextEditor.Width = double.NaN; TextEditor.TextWrapping = TextWrapping.NoWrap; }
        TextEditor.MinWidth = Math.Max(20, a.TextSize * _videoH * s * 2);
    }

    private void EndTextEdit(bool commit)
    {
        if (_editing is not { } a) return;
        _editing = null;
        Annotations.Editing = null;
        TextEditor.Visibility = Visibility.Collapsed;
        var text = TextEditor.Text.TrimEnd();
        bool hasText = !string.IsNullOrWhiteSpace(text);
        if (commit && hasText)
        {
            if (!_editingNew && a.Text != text) PushUndo();
            a.Text = text;
        }
        else if (_editingNew)
        {
            // nowe pole puste (albo same spacje) lub anulowane – znika razem z paskiem na osi i bez wpisu do „Cofnij”
            _ann.Remove(a);
            Annotations.Select(null);
            while (_undo.Count > _undoAtTextStart) _undo.Pop();
            if (_undo.Count > 0) _undo.Pop(); // wpis z chwili utworzenia pola
        }
        else if (commit && !hasText)
        {
            PushUndo(); // istniejący tekst wyczyszczony – usuwamy (Ctrl+Z przywróci)
            _ann.Remove(a);
            Annotations.Select(null);
        }
        AnnotationsChanged();
        Focus(); // skróty edytora znowu działają
    }

    private void TextEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { EndTextEdit(false); e.Handled = true; }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            int i = TextEditor.CaretIndex;
            TextEditor.Text = TextEditor.Text.Insert(i, "\n");
            TextEditor.CaretIndex = i + 1;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter) { EndTextEdit(true); e.Handled = true; }
    }

    // ---------- pliki spoza programu ----------

    /// <summary>Kopia podglądowa w folderze sesji (obrócone / nietypowe filmy). false = nie udało się.</summary>
    private async Task<bool> UseProxyAsync()
    {
        if (_info == null) return false;
        _usingProxy = true;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        PreviewPlaceholderText.Text = "Przygotowywanie podglądu…";
        try
        {
            var proxy = await MediaInfo.MakePreviewAsync(_recording, _info, _sessionDir,
                new Progress<double>(p => PreviewPlaceholderText.Text = $"Przygotowywanie podglądu… {p:0}%"), CancellationToken.None);
            Player.Source = new Uri(proxy);
            Player.Pause();
            AppendLog("Podgląd z kopii (oryginał używany do konwersji).");
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("Podgląd: " + ex.Message.Split('\n')[0]);
            PreviewPlaceholderText.Text = "Podgląd nagrania";
            return false;
        }
    }

    private static string SafeName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        if (s.Length > 60) s = s[..60];
        return s.Length == 0 ? "Film" : s;
    }

    private void TextEditor_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_editing != null) EndTextEdit(true);
    }

#if DEBUG
    // ---------- do testów myszą ----------
    internal (int VideoW, int VideoH) TestProbe() => (_videoW, _videoH);
    internal void TestSeekEnd() { PausePlayback(); SeekTo(Timeline.End); }
    internal int TestPenPoints(Index i) => _ann[i].Points.Count;
    internal Point TestFontUpButton() => _fontUp!.PointToScreen(new Point(_fontUp.ActualWidth / 2, _fontUp.ActualHeight / 2));
    internal double TestEditorFontSize => TextEditor.FontSize;
    internal bool TestEditingHidden => Annotations.Editing != null;
    /// <summary>Czy na początku pociągnięcia jest „haczyk” (zawrócenie kierunku w pierwszych punktach).</summary>
    internal bool TestPenHook(Index i)
    {
        var pts = _ann[i].Points;
        for (int k = 1; k + 1 < Math.Min(pts.Count, 8); k++)
        {
            var a = pts[k] - pts[k - 1]; var b = pts[k + 1] - pts[k];
            if (a.Length > 0.5 && b.Length > 0.5 && Vector.Multiply(a, b) / (a.Length * b.Length) < -0.2) return true;
        }
        return false;
    }
    internal Point TestPenPoint(Index i, int k) => _ann[i].Points[k];
    internal double TestPosition => Timeline.Position;
    internal double TestPlayerPosition => Player.Position.TotalSeconds;
    internal bool TestPlaying => _playing;
    internal void TestRefreshCards() => UpdateCustomCard();
    internal string TestRangeText => RangeText.Text;
    internal async Task<double> TestWaitMediaReadyAsync(System.Diagnostics.Stopwatch sw, int timeoutMs)
    {
        while (!_mediaReady && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(5);
        return sw.Elapsed.TotalMilliseconds;
    }
    internal void TestSelectTarget(TargetPlatform t) { SelectTargetCard(t); UpdateCustomCard(); UpdateRangeText(); }
    internal bool TestAnimHighlighted(string f) =>
        ((f == "webp" ? AnimWebpButton : AnimGifButton).Background as SolidColorBrush)?.Color == ((SolidColorBrush)Application.Current.Resources["AccentBrush"]).Color;
    internal FrameworkElement TestCropToggle() => _toolCrop!;
    internal bool TestCropActive => Crop.Active;
    internal MenuItem TestShareMenuItem() => MoreButton.ContextMenu!.Items.OfType<MenuItem>().First(m => m.Header.ToString()!.StartsWith("Udostępnij"));
    internal async Task<string?> TestConvertAsync() { await ConvertAsync(); return _result; }
    internal void TestSeek(double t) { PausePlayback(); SeekTo(t); }
    internal double TestTrimEnd => Timeline.End;
    internal bool TestMuted => Player.IsMuted;
    internal void TestSetMuted(bool m) => Player.IsMuted = m;
    internal void TestKey(Key k) => OnKey(this, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, k) { RoutedEvent = Keyboard.KeyDownEvent });
    internal void TestTimelineClick(double t) => Timeline.TestRaiseSeek(t);
    internal double TestVolume => Player.Volume;
    internal void TestSetVolume(double v) => Player.Volume = v;
    internal string TestMediaState => $"gotowy={_mediaReady}, czas={(Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : -1):0.0}, Player.Position={Player.Position.TotalSeconds:0.00}, CanPause={Player.CanPause}";
    internal void TestDragTrimEnd(double t) => Timeline.TestDragThumb(true, t);
    internal void TestDragTrimStart(double t) => Timeline.TestDragThumb(false, t);
    internal void TestDragPlayhead(double t) => Timeline.TestDragPlayhead(t);
    internal TrimSlider TestTimeline => Timeline;
    internal Rect TestPlayerScreenRect()
    {
        var a = Player.PointToScreen(new Point(0, 0));
        var b = Player.PointToScreen(new Point(Player.ActualWidth, Player.ActualHeight));
        return new Rect(a, b);
    }
    internal double TestDuration => Timeline.Duration;
    internal double TestTrimStart => Timeline.Start;
    internal void TestSetTrim(double s, double e) { Timeline.SetEnd(e); Timeline.SetStart(s); }
    internal void TestTogglePlay() => TogglePlay();
    /// <summary>Punkt na osi czasu (ekran) dla czasu t (s).</summary>
    internal Point TestTimelinePoint(double t) =>
        Timeline.PointToScreen(new Point(8 + t / Timeline.Duration * Math.Max(1, Timeline.ActualWidth - 16), Timeline.ActualHeight / 2));
    internal bool TestVisibleNow(Index i) => _ann.Count > 0 && _ann[i].VisibleAt(Timeline.Position);
    internal Point TestTextRightHandle(int i) { var b = _ann[i].Bounds(_videoH); return new Point(b.Right, b.Top + b.Height / 2); }
    internal double TestTextWidth(int i) => _ann[i].TextWidth;
    internal int TestUndoCount => _undo.Count;
    internal AnnotationKind? TestTool => Annotations.Tool;
    internal int TestCount => _ann.Count;
    internal bool TestTextEditorVisible => TextEditor.Visibility == Visibility.Visible;
    internal Point TestToolButton(int i)
    {
        var b = new[] { _toolSelect, _toolArrow, _toolBox, _toolText }[i]!;
        return b.PointToScreen(new Point(b.ActualWidth / 2, b.ActualHeight / 2));
    }
    internal Point TestVideoToScreen(Point v) => Annotations.PointToScreen(Annotations.VideoToLayer(v));
    internal Point TestPreviewPoint(double fx, double fy) => TestVideoToScreen(new Point(_videoW * fx, _videoH * fy));
    internal string TestDescribe(Index i)
    {
        if (_ann.Count == 0) return "brak";
        var a = _ann[i];
        return $"{a.Kind} ({a.P1.X:0},{a.P1.Y:0})→({a.P2.X:0},{a.P2.Y:0}) „{a.Text}” {a.Start:0.0}–{a.End:0.0}s";
    }
    internal Point TestMidpoint(int i)
    {
        var a = _ann[i];
        if (a.Kind == AnnotationKind.Text) { var b = a.Bounds(_videoH); return new Point(b.X + b.Width / 2, b.Y + b.Height / 2); }
        return new Point((a.P1.X + a.P2.X) / 2, (a.P1.Y + a.P2.Y) / 2);
    }
    internal Point TestMidpointOfEdge(int i) { var b = _ann[i].Bounds(_videoH); return new Point(b.Left, b.Top + b.Height / 2); }
    internal Point TestCorner(int i) => _ann[i].Bounds(_videoH).BottomRight;
    internal void TestSnapshot(string path)
    {
        var src = (FrameworkElement)Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(src.ActualWidth * dpi.DpiScaleX), (int)(src.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Background, null, new Rect(0, 0, src.ActualWidth, src.ActualHeight));
            dc.DrawRectangle(new VisualBrush(src), null, new Rect(0, 0, src.ActualWidth, src.ActualHeight));
        }
        rtb.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    /// <summary>2.2.0 i starsze (do testu, że błąd jest odtworzony): Math.Clamp rzuca, gdy min &gt; max przez zaokrąglenie.</summary>
    internal static bool TestOldClamp;
    internal static (double S, double E) OldFit(double start, double end, double rs, double re)
    {
        double len = Math.Min(Math.Max(0.2, end - start), re - rs);
        double s = Math.Clamp(start, rs, re - len);
        double e = Math.Clamp(end, s + Math.Min(0.2, re - s), re);
        return (s, e);
    }
    internal void TestAddSpan(double s, double e) { _ann.Add(new Annotation { Kind = AnnotationKind.Box, P1 = new Point(10, 10), P2 = new Point(200, 120), Start = s, End = e }); AnnotationsChanged(); }
    internal void TestClearAnnotations() { _ann.Clear(); AnnotationsChanged(); }
    internal List<(double S, double E)> TestAnnTimes => _ann.Select(a => (a.Start, a.End)).ToList();
    internal (double S, double E) TestTrim => (Timeline.Start, Timeline.End);

    /// <summary>Do zrzutu ekranu: przykładowe rysunki.</summary>
    internal void TestAddAnnotations()
    {
        _ann.Add(new Annotation { Kind = AnnotationKind.Arrow, P1 = new Point(_videoW * 0.18, _videoH * 0.25), P2 = new Point(_videoW * 0.42, _videoH * 0.5), Start = 0, End = 3 });
        _ann.Add(new Annotation { Kind = AnnotationKind.Box, P1 = new Point(_videoW * 0.55, _videoH * 0.2), P2 = new Point(_videoW * 0.85, _videoH * 0.62), Color = DrawColors[1].Color, Start = 0, End = 5 });
        _ann.Add(new Annotation { Kind = AnnotationKind.Arrow, P1 = new Point(_videoW * 0.7, _videoH * 0.85), P2 = new Point(_videoW * 0.6, _videoH * 0.68), Color = DrawColors[2].Color, Thickness = 11, Start = 6, End = 9 });
        _ann.Add(new Annotation { Kind = AnnotationKind.Text, P1 = new Point(_videoW * 0.06, _videoH * 0.72), Text = "Kliknij tutaj", Color = Colors.White, Start = 0, End = 5 });
        _ann.Add(new Annotation { Kind = AnnotationKind.Text, P1 = new Point(_videoW * 0.5, _videoH * 0.78), Text = "Segoe UI z tłem", Font = "Segoe", TextSize = 0.045, TextBackground = true, Color = DrawColors[1].Color, Start = 0, End = 5 });
        var pen = new Annotation { Kind = AnnotationKind.Pen, Color = DrawColors[3].Color, Thickness = 7, Start = 0, End = 5 };
        for (int k = 0; k <= 30; k++) pen.Points.Add(new Point(_videoW * (0.1 + 0.25 * k / 30.0), _videoH * (0.15 + 0.08 * Math.Sin(k / 30.0 * Math.PI * 3))));
        pen.UpdatePenBounds();
        _ann.Add(pen);
        Annotations.Select(_ann[1]);
        AnnotationsChanged();
    }
#endif

    private static Border Separator() => new()
    {
        Width = 1, Height = 22, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)),
    };

    private void SetCropMode(bool on)
    {
        if (on) { PausePlayback(); if (_editing != null) EndTextEdit(true); }
        Crop.Active = on;
        UpdateCropToggle();
        SetStatus(StatusKind.Info, on ? "Kadrowanie: przeciągnij ramkę albo jej rogi; dwuklik = cały obraz; Enter / C = gotowe." : "Gotowy");
    }

    private void UpdateCropToggle()
    {
        var c = Crop.Crop;
        _toolCrop?.Set("\uE7A8", Crop.Active || c != null,
            c is { } r ? $"Kadruj (C) – teraz {(int)r.Width} × {(int)r.Height}; dwuklik w trybie kadrowania przywraca cały obraz" : "Kadruj (C) – zostaw tylko fragment obrazu");
    }

    /// <summary>Kadr do konwersji (parzyste wymiary) albo null.</summary>
    private CropRect? CurrentCrop() =>
        Crop.Crop is { } r ? new CropRect((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height)).Normalized(_videoW, _videoH) : null;

    private void SetTool(AnnotationKind? tool)
    {
        if (Crop.Active) SetCropMode(false);
        Annotations.Tool = tool;
        _toolSelect?.Set("\uE8B0", tool == null, "Zaznacz (V) – wybieranie i przesuwanie rysunków");
        _toolArrow?.Set("\uE72A", tool == AnnotationKind.Arrow, "Strzałka (A) – przeciągnij na podglądzie");
        _toolBox?.Set("\uE739", tool == AnnotationKind.Box, "Ramka (R) – przeciągnij na podglądzie");
        _toolText?.Set("\uE8D2", tool == AnnotationKind.Text, "Tekst (T) – kliknij na podglądzie i pisz");
        _toolPen?.Set("", tool == AnnotationKind.Pen, "Pędzel (P) – rysuj odręcznie, przytrzymując lewy przycisk");
        _toolBlur?.Set("\uED1A", tool == AnnotationKind.Blur, "Rozmyj (B) – przeciągnij prostokąt, np. na dane albo hasło; nie da się ich odczytać");
        if (tool != null) PausePlayback();
    }
    private void SetColor(Color color)
    {
        Annotations.CurrentColor = color;
        foreach (var b in _swatches)
        {
            var c = (Color)b.Tag;
            var t = new ControlTemplate(typeof(Button));
            var e = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
            e.SetValue(System.Windows.Shapes.Shape.FillProperty, new SolidColorBrush(c));
            bool sel = c == color;
            e.SetValue(System.Windows.Shapes.Shape.StrokeProperty, sel ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)));
            e.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, sel ? 3.0 : 1.0);
            t.VisualTree = e;
            b.Template = t;
        }
        if (Annotations.Selected is { } s && s.Color != color) { PushUndo(); s.Color = color; AnnotationsChanged(); }
    }

    private void PushUndo()
    {
        _lastChangeWasZoom = false;
        _lastChangeWasCut = false;
        _undo.Push(_ann.Select(a => a.Clone()).ToList());
        if (_undo.Count > 100) { var keep = _undo.Take(100).Reverse().ToList(); _undo.Clear(); foreach (var k in keep) _undo.Push(k); }
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        var prev = _undo.Pop();
        _ann.Clear();
        _ann.AddRange(prev);
        Annotations.Select(null);
        AnnotationsChanged();
    }

    private void DeleteSelected()
    {
        if (Annotations.Selected is not { } s) return;
        PushUndo();
        _ann.Remove(s);
        Annotations.Select(null);
        AnnotationsChanged();
    }

    private void AnnotationsChanged()
    {
        RefreshTextEditor(); // edytowany tekst od razu w nowym rozmiarze / kolorze / czcionce
        Annotations.Refresh();
        AnnTrack.Selected = Annotations.Selected;
        AnnTrack.Refresh();
        MarkStale();
    }

    /// <summary>Rysunki jako przezroczyste PNG (rozdzielczość źródła) do nałożenia przy konwersji.</summary>
    private List<OverlayImage> ExportAnnotations()
    {
        var list = new List<OverlayImage>();
        for (int i = 0; i < _ann.Count; i++)
        {
            var a = _ann[i];
            if (a.Kind == AnnotationKind.Blur) continue; // rozmycie robi FFmpeg (ExportBlurs)
            var png = Path.Combine(_sessionDir, $"rysunek_{i + 1}.png");
            a.SavePng(png, _videoW, _videoH);
            list.Add(new OverlayImage(png, a.Start, a.End));
        }
        return list;
    }

    /// <summary>1.9.0: rozmyte fragmenty do konwersji (te same bloki i siła co w podglądzie).</summary>
    private List<BlurArea> ExportBlurs() =>
        _ann.Where(a => a.Kind == AnnotationKind.Blur).Select(a => BlurArea.From(a, new Size(_videoW, _videoH))).ToList();

    // ---------- cel (karty) ----------

    private void SelectTargetCard(TargetPlatform t)
    {
        DiscordCard.IsChecked = t == TargetPlatform.Discord;
        MessengerCard.IsChecked = t == TargetPlatform.Messenger;
        CustomCard.IsChecked = t == TargetPlatform.Custom;
        NoLimitCard.IsChecked = t == TargetPlatform.NoLimit;
        GifCard.IsChecked = t == TargetPlatform.Gif;
    }

    private TargetPlatform? CurrentCardTarget() =>
        DiscordCard.IsChecked == true ? TargetPlatform.Discord : MessengerCard.IsChecked == true ? TargetPlatform.Messenger
        : CustomCard.IsChecked == true ? TargetPlatform.Custom : NoLimitCard.IsChecked == true ? TargetPlatform.NoLimit
        : GifCard.IsChecked == true ? TargetPlatform.Gif : null;

    private void TargetCard_Checked(object sender, RoutedEventArgs e)
    {
        UpdateCustomCard();
        if (_loadingUi) return;
        var t = sender == DiscordCard ? TargetPlatform.Discord
              : sender == MessengerCard ? TargetPlatform.Messenger
              : sender == NoLimitCard ? TargetPlatform.NoLimit
              : sender == GifCard ? TargetPlatform.Gif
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
        // karta „GIF / WebP”: przełącznik formatu widoczny, gdy karta jest wybrana (zapamiętywany w ustawieniach)
        bool gif = GifCard.IsChecked == true;
        AnimFormatPanel.Visibility = gif ? Visibility.Visible : Visibility.Collapsed;
        GifCardText.Visibility = gif ? Visibility.Collapsed : Visibility.Visible;
        bool webp = _settings.AnimationFormat == "webp";
        var res = Application.Current.Resources;
        AnimGifButton.Background = !webp ? (Brush)res["AccentBrush"] : (Brush)res["ControlBrush"];
        AnimWebpButton.Background = webp ? (Brush)res["AccentBrush"] : (Brush)res["ControlBrush"];
    }

    private void AnimFormat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string f }) return;
        e.Handled = true;
        if (_settings.AnimationFormat == f) return;
        _settings.AnimationFormat = f;
        _settings.Save();
        UpdateCustomCard();
        MarkStale();
    }

    // ---------- kopiuj ostatnie skonwertowane nagranie ----------

    private void UpdateCopyLast() => CopyLastButton.IsEnabled = RecentFiles.Latest != null;

    private async void ShareLink_Click(object sender, RoutedEventArgs e)
    {
#if DEBUG
        if (App.TestDryRun is { } dry) { dry.Add("udostepnij"); return; }
#endif

        PausePlayback();
        var files = _resultFiles.Count > 0 && !_resultStale && _resultFiles.All(File.Exists) ? _resultFiles
                  : RecentFiles.Latest?.Files.ToList();
        if (files == null || files.Count == 0)
        {
            await DarkDialog.ShowAsync(this, "Najpierw przekonwertuj nagranie – link dostaje gotowy plik.", "Udostępnij linkiem", DialogKind.Info);
            return;
        }
        var links = await CatboxUploader.ShareAsync(files, _settings, this);
        if (links != null) SetStatus(StatusKind.Success, links.Count == 1 ? $"Link w schowku: {links[0]}" : $"{links.Count} linki w schowku");
    }

    private void CopyLast_Click(object sender, RoutedEventArgs e)
    {
#if DEBUG
        if (App.TestDryRun is { } dry) { dry.Add("kopiuj-ostatnie"); return; }
#endif

        if (RecentFiles.Latest is not { } r) { UpdateCopyLast(); return; }
        RecentFiles.Copy(r); // wszystkie części, gdy film był podzielony
        SetStatus(StatusKind.Success, $"Skopiowano do schowka: {r.Name} – wklej Ctrl+V");
        Toast.Show(this, true, "Skopiowano ostatnie nagranie", r.Name, r.Files[0]);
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
        DiscordCard.IsEnabled = MessengerCard.IsEnabled = CustomCard.IsEnabled = NoLimitCard.IsEnabled = GifCard.IsEnabled = false;
        CodecBox.IsEnabled = IncludeAudioBox.IsEnabled = FpsBox.IsEnabled = HeightBox.IsEnabled = SpeedBox.IsEnabled = false;
        SaveButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        LogBox.Clear();
        SetStatus(StatusKind.Busy, "Konwertowanie…");
        StopListening();
        if (DenoiseBox.IsChecked == true && _tracks?.Mic != null && _denoisedMic == null)
        {
            // odszumianie jeszcze trwa (albo nie startowało) – dokończ przed konwersją
            SetStatus(StatusKind.Busy, $"Odszumiam mikrofon ({MicDenoiser.Describe(MicDenoiser.Best)})…");
            _denoisedMic = await (_denoiseTask ?? EnsureDenoisedAsync());
            if (_denoisedMic == null) AppendLog("Odszumianie nie wyszło – w wyniku surowy mikrofon.");
            SetStatus(StatusKind.Busy, "Konwertowanie…");
        }

        var target = _settings.Target;
        var suffix = target switch { TargetPlatform.Discord => "_discord", TargetPlatform.Messenger => "_messenger", TargetPlatform.Custom => "_limit", _ => "" };
        var animFormat = _settings.AnimationFormat == "webp" ? AnimationExporter.Format.WebP : AnimationExporter.Format.Gif;
        var ext = target != TargetPlatform.Gif ? ".mp4" : animFormat == AnimationExporter.Format.WebP ? ".webp" : ".gif";
        var output = TempFiles.NewClipboardFile(suffix, ext, baseName: _baseName);
        var req = new ConvertRequest(_recording, output, Timeline.Start, Timeline.End, target, _settings.Codec,
            _settings.IncludeAudio, _settings.Fps, _settings.MaxHeight, _settings.Speed, _settings.Window(target),
            ExportAnnotations(), CurrentCrop(), CurrentMix(), _factorKey == FactorKey() ? _factor : null, ExportBlurs(), ExportZoom(), ExportCuts());

        int attempt = 1;
        var progress = new Progress<ConvertProgress>(p =>
        {
            // postęp nigdy nie może przerwać konwersji (1.7.0: „[Próba 1] GIF…” bez „/” wywracało tę linię)
            try
            {
                if (p.IsLogLine) AppendLog(p.Message);
                if (ParseAttempt(p.Message) is { } a) attempt = a;
                if (p.Percent is { } pct)
                {
                    Progress.Value = pct;
                    SetStatus(StatusKind.Busy, attempt > 1 ? $"Konwertowanie… {pct:0}%  (próba {attempt})" : $"Konwertowanie… {pct:0}%");
                }
                else if (!p.IsLogLine) SetStatus(StatusKind.Busy, p.Message);
            }
            catch (Exception ex) { Log.Write("postęp konwersji: " + ex.Message); }
        });

        try
        {
            var token = _cts.Token;
            int srcW = req.Crop?.W ?? _videoW;
            var results = target == TargetPlatform.Gif
                ? new List<ConvertResult> { await Task.Run(() => AnimationExporter.ExportAsync(req, animFormat, _settings.AnimationLimitBytes, srcW, progress, token)) }
                : await Task.Run(() => VideoConverter.ConvertSplitAsync(req, progress, token, EffectiveSplitMode()));
            var files = results.Select(r => r.Path).ToList();
            var summary = results.Count == 1 ? results[0].Summary : $"{results.Count} części · " + string.Join(" + ", results.Select(r => (r.Bytes / 1_000_000.0).ToString("0.00", CultureInfo.CurrentCulture) + " MB"));
            long bytes = results.Sum(r => r.Bytes);
            _result = files[0];
            _resultFiles = files;
            _resultStale = false;
            ClipboardHelper.CopyFiles(files);
            AppendLog("GOTOWE: " + summary);
            RecentFiles.Register(files, summary);
            SetStatus(StatusKind.Success, files.Count == 1
                ? $"Skopiowano do schowka – wklej Ctrl+V w Discordzie / Messengerze  ·  {summary}"
                : $"Film podzielony na {files.Count} części – wszystkie są w schowku, wklej je naraz Ctrl+V  ·  {summary}");
            SaveButton.IsEnabled = true;
            ShowFolderButton.IsEnabled = true;
            SystemSounds.Asterisk.Play();
            var where = target switch { TargetPlatform.Discord => " w Discordzie", TargetPlatform.Messenger => " w Messengerze", _ => "" };
            Toast.Show(this, true, files.Count == 1 ? "Gotowe – skopiowano do schowka" : $"Gotowe – {files.Count} części w schowku",
                $"{(bytes / 1_000_000.0).ToString("0.00", CultureInfo.CurrentCulture)} MB · wklej Ctrl+V{where}", files[0]);
            TempFiles.Cleanup(keepFile: files[0]);

            if (_settings.AutoSaveCopy) foreach (var f in files) AutoSave(f);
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
            DiscordCard.IsEnabled = MessengerCard.IsEnabled = CustomCard.IsEnabled = NoLimitCard.IsEnabled = GifCard.IsEnabled = true;
            CodecBox.IsEnabled = IncludeAudioBox.IsEnabled = FpsBox.IsEnabled = HeightBox.IsEnabled = SpeedBox.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Numer próby z „[Próba 3/12] …” (film) albo „[Próba 3] …” (GIF / WebP); null gdy to inna linia.</summary>
    internal static int? ParseAttempt(string message)
    {
        if (!message.StartsWith("[Próba ", StringComparison.Ordinal)) return null;
        int i = 7, j = i;
        while (j < message.Length && char.IsDigit(message[j])) j++;
        return j > i && int.TryParse(message.AsSpan(i, j - i), out var a) ? a : null;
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
        if (_resultFiles.Count > 1)
        {
            var entry = new RecentFiles.Entry(Path.GetDirectoryName(_result)!, DateTime.Now, _resultFiles.ToArray(), "");
            if (RecentFiles.SaveAs(entry, this, _settings.AutoSaveFolder)) { _saved = true; SetStatus(StatusKind.Success, "Zapisano wszystkie części."); }
            return;
        }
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
        if (SaveCopy(_recording, _external ? Path.GetFileName(_recording) : $"Nagranie_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_oryginal.mp4"))
            SetStatus(StatusKind.Success, "Zapisano oryginał.");
    }

    private bool SaveCopy(string source, string suggestedName)
    {
        var dlg = new SaveFileDialog
        {
            FileName = suggestedName,
            Filter = Path.GetExtension(suggestedName).ToLowerInvariant() switch
            {
                ".gif" => "Animacja GIF|*.gif", ".webp" => "Animacja WebP|*.webp", ".mp4" => "Wideo MP4|*.mp4",
                var x => $"Wideo ({x})|*{x}",
            },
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
            Process.Start(Native.ExplorerPath, $"/select,\"{_result}\"");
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
        HeightBox.ToolTip = "Gdy w limicie zabraknie miejsca na tę rozdzielczość, program sam ją zmniejszy – obraz będzie ostrzejszy niż rozmyty w pełnym rozmiarze.";
        MainWindow.Fill(HeightBox, new[]
        {
            ("Oryginalna", 0), ("Auto", -1), ("1080p", 1080), ("900p", 900), ("720p", 720), ("540p", 540), ("480p", 480),
        }, s.MaxHeight);
        MainWindow.Fill(SpeedBox, new[] { 1.0, 1.25, 1.5, 2.0, 2.5, 3.0 }
            .Select(v => (v.ToString("0.##", CultureInfo.CurrentCulture) + "×", v)), s.Speed);
        _loadingUi = was;
        UpdateRangeText();
    }
    /// <summary>Wybór „Podziel na części” tylko dla tego nagrania (null = jak w ustawieniach / reguła automatyczna).</summary>
    private bool? _splitOverride;

    private VideoConverter.SplitMode EffectiveSplitMode() =>
        _splitOverride is { } o ? (o ? VideoConverter.SplitMode.On : VideoConverter.SplitMode.Off)
        : _settings.SplitLongVideos ? VideoConverter.SplitMode.Auto : VideoConverter.SplitMode.Off;

    /// <summary>Co wyjdzie z konwersji – tym samym kodem, którego używa konwersja (szacunek: wynik może się nieco różnić).</summary>
    private string PlanText(double len, SizeWindow? window)
    {
        int srcW = CurrentCrop()?.W ?? _videoW, srcH = CurrentCrop()?.H ?? _videoH;
        if (srcW <= 0 || srcH <= 0) return "";
        bool audio = _settings.IncludeAudio && (_info?.HasAudio ?? true);
        var mode = EffectiveSplitMode();
        // 1.7.7: próbka ruchu w tle (ta sama, której potem użyje konwersja – szacunek i wynik liczone z tego samego mnożnika)
        bool sampling = false;
        double factor = 1;
        if (window != null && len >= MotionSampler.MinSeconds)
        {
            if (_factorKey == FactorKey()) factor = _factor ?? 1;
            else { ScheduleSample(); sampling = true; }
        }
        int parts = VideoConverter.PartsFor(srcW, srcH, len, _settings.Speed, _settings.Fps, _settings.MaxHeight, _settings.Codec, window, audio, mode, factor);
        var p = VideoConverter.PlanFor(srcW, srcH, len / parts, _settings.Speed, _settings.Fps, _settings.MaxHeight, _settings.Codec, window, audio, factor);
        // przełącznik tylko, gdy jeden plik coś traci albo podział już działa
        var single = VideoConverter.PlanFor(srcW, srcH, len, _settings.Speed, _settings.Fps, _settings.MaxHeight, _settings.Codec, window, audio, factor);
        bool loses = window != null && (single.Height < single.CapHeight || (_settings.Fps == "auto" && single.Fps < 30));
        SplitPanel.Visibility = window != null && (loses || parts > 1 || _splitOverride != null) ? Visibility.Visible : Visibility.Collapsed;
        bool wasLoading = _loadingUi; // PlanText bywa wołane w trakcie wypełniania pól – nie wolno wtedy zdjąć blokady
        _loadingUi = true; SplitBox.IsChecked = parts > 1; _loadingUi = wasLoading;
        string fpsTxt = p.Fps.ToString("0.#", CultureInfo.CurrentCulture);
        var what = parts == 1 ? "1 plik" : $"{parts} części po ~{FmtPart(len / parts / _settings.Speed)}";
        return $"szacunkowo: {what} · {p.Height}p · {fpsTxt} kl./s" + (sampling ? " · sprawdzam obraz…" : "");
    }

    private double? _factor;
    private string? _factorKey, _factorPending;
    private DispatcherTimer? _factorTimer;
    private CancellationTokenSource? _factorCts;

    /// <summary>Od czego zależy próbka: plik, zakres, przyspieszenie, kodek, kadr.</summary>
    private string FactorKey() =>
        FormattableString.Invariant($"{Timeline.Start:0.0}|{Timeline.End:0.0}|{_settings.Speed}|{_settings.Codec}|{CurrentCrop()}|{CutsKey()}");

    /// <summary>Próbka po 0,8 s spokoju (przesuwanie suwaków nie odpala jej co chwilę); w trakcie konwersji – nie.</summary>
    private void ScheduleSample()
    {
        var key = FactorKey();
        if (_factorPending == key) return;
        _factorPending = key;
        _factorCts?.Cancel();
        _factorTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(800), DispatcherPriority.Background, async (_, _) =>
        {
            _factorTimer!.Stop();
            if (_cts != null || !IsLoaded) { _factorPending = null; return; }
            var k = FactorKey();
            var cts = _factorCts = new CancellationTokenSource();
            var req = new ConvertRequest(_recording, "", Timeline.Start, Timeline.End, _settings.Target, _settings.Codec,
                false, _settings.Fps, _settings.MaxHeight, _settings.Speed, null, null, CurrentCrop(), Cuts: ExportCuts());
            double? f = null;
            try { f = await Task.Run(() => MotionSampler.FactorAsync(req, cts.Token)); }
            catch (OperationCanceledException) { return; }
            if (cts.IsCancellationRequested || !IsLoaded) return;
            _factor = f ?? 1; _factorKey = k; _factorPending = null;
            if (FactorKey() == k) UpdateRangeText();
        }, Dispatcher);
        _factorTimer.Stop();
        _factorTimer.Start();
    }

    private void Split_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _splitOverride = SplitBox.IsChecked == true;
        MarkStale();
        UpdateRangeText();
    }

    private void UpdateRangeText()
    {
        var len = KeptLength(); // 2.1.0: bez wyciętych fragmentów
        int cutCount = LocalCuts().Count;
        var speed = _settings.Speed;
        var outLen = len / speed;
        StartTimeText.Text = Fmt(Timeline.Start);
        EndTimeText.Text = Fmt(Timeline.End);
        LengthText.Text = FmtShort(len);

        var info = Math.Abs(speed - 1) > 0.001 ? $"po przyspieszeniu {FFmpeg.Inv(speed)}×: {FmtShort(outLen)}" : "długość po przycięciu";
        if (cutCount > 0) info = $"{Cuts.Describe(LocalCuts())} mniej  ·  " + info;
        LengthText.ToolTip = cutCount > 0 ? "Długość po przycięciu i wycięciu fragmentów" : "Długość po przycięciu";
        var window = _settings.Window(_settings.Target);
        if (_settings.Target == TargetPlatform.Gif) info += "  ·  animacja bez dźwięku, rozmiar dobierany automatycznie";
        else if (outLen > 0.05) info += "  ·  " + PlanText(len, window);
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

    private static string FmtPart(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Round(Math.Max(0, s)));
        return t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}:{t.Seconds:00}" : $"{t.TotalSeconds:0} s";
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
        bool keptSomething = _saved || _result != null || _external; // plik z dysku zostaje tam, gdzie był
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
        MemoryTrim.Later(3000); // podgląd filmu i rysunki zwalniają sporo pamięci
        base.OnClosed(e);
    }
}
