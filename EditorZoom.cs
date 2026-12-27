using System.Windows;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// 1.9.0: płynne przybliżenie w edytorze. Jeden przełącznik (domyślnie wyłączony). Po włączeniu bloki powstają z kliknięć
/// zapisanych przy nagrywaniu (klikniecia.json); dla starych / obcych plików – przycisk „+” (albo Z) dodaje blok w miejscu
/// odtwarzania. Podgląd: transformacja obrazu, rozmyć i rysunków razem – tym samym torem (ZoomPath) co konwersja.
/// </summary>
public partial class EditorWindow
{
    private readonly List<ZoomBlock> _zoom = new();
    private readonly Stack<List<ZoomBlock>> _zoomUndo = new();
    private double _srcFps = 30;
    private InputLog.SavedClicks? _clicks;

    private bool ZoomOn => ZoomBox.IsChecked == true;

    private void SetupZoom()
    {
        ZoomTrackBar.Items = _zoom;
        ZoomTrackBar.BeforeChange += PushZoomUndo;
        ZoomTrackBar.Changed += ZoomChanged;
        ZoomTrackBar.SelectRequested += b =>
        {
            ZoomTrackBar.Selected = b;
            if (b != null)
            {
                Annotations.Select(null);
                // zaznaczony blok poza bieżącym czasem → przewiń do jego środka (widać, gdzie przybliża)
                var mid = b.Focus.Count > 0 ? Ranges.ClampLow(b.Focus[0].T, b.Start, b.End) : (b.Start + b.End) / 2;
                if (Timeline.Position < b.Start || Timeline.Position > b.End) { PausePlayback(); SeekTo(mid); }
            }
            SyncZoomEdit();
        };
        ZoomEdit.BeforeChange += PushZoomUndo;
        ZoomEdit.Changed += ZoomChanged;
        Annotations.SelectionChanged += () => { if (Annotations.Selected != null && ZoomTrackBar.Selected != null) { ZoomTrackBar.Selected = null; SyncZoomEdit(); } };
        Crop.SizeChanged += (_, _) => UpdateZoomPreview(Timeline.Position);
        UpdateZoomUi();
    }

    /// <summary>Klatki na sekundę źródła (filtr przybliżenia liczy czas z numeru klatki) i kliknięcia z nagrania.</summary>
    private async Task LoadZoomSourceAsync()
    {
        _clicks = InputLog.LoadClicks(_external ? null : _sessionDir);
        try
        {
            var info = _info ?? await MediaInfo.ProbeAsync(_recording);
            if (info.Fps > 1) _srcFps = Math.Min(info.Fps, 240);
        }
        catch { }
        UpdateZoomUi();
    }

    private void UpdateZoomUi()
    {
        bool on = ZoomOn;
        ZoomTrackBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ZoomAddButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        int n = _clicks?.Clicks.Count ?? 0;
        ZoomHint.Text = !on ? (n > 0 ? $"{n} klik. w nagraniu" : "")
            : _zoom.Count == 0 ? (n > 0 ? "" : "Brak zapisanych kliknięć – dodaj przybliżenie przyciskiem +") : "";
        ZoomBox.ToolTip = n > 0 ? $"Płynnie przybliża obraz tam, gdzie klikałeś w trakcie nagrywania ({n} klik.)"
            : "Płynne przybliżenie – w tym pliku nie ma zapisanych kliknięć, dodaj je ręcznie przyciskiem +";
        ZoomTrackBar.InvalidateVisual();
        SyncZoomEdit();
        UpdateZoomPreview(Timeline.Position);
    }

    private void ZoomBox_Click(object sender, RoutedEventArgs e)
    {
        if (ZoomOn && _zoom.Count == 0) _zoom.AddRange(BlocksFromClicks());
        if (!ZoomOn) ZoomTrackBar.Selected = null;
        UpdateZoomUi();
        MarkStale();
    }

    private void ZoomAdd_Click(object sender, RoutedEventArgs e) => AddZoomBlockAtPlayhead();

    /// <summary>Kliknięcia z pliku → bloki (współrzędne przeliczone na rozmiar filmu).</summary>
    private List<ZoomBlock> BlocksFromClicks()
    {
        if (_clicks is not { Clicks.Count: > 0 } c) return new();
        double sx = c.Width > 0 ? _videoW / (double)c.Width : 1, sy = c.Height > 0 ? _videoH / (double)c.Height : 1;
        return ZoomPath.FromClicks(c.Clicks.Select(k => (k.T, k.X * sx, k.Y * sy)), Timeline.Duration);
    }

    private void AddZoomBlockAtPlayhead()
    {
        double len = 3.0, d = Timeline.Duration;
        if (d < 1.2) return;
        double s = Math.Clamp(Timeline.Position, 0, Math.Max(0, d - len));
        double e = Math.Min(d, s + len);
        // wolne miejsce między sąsiednimi blokami
        var before = _zoom.Where(b => b.Start <= Timeline.Position).OrderBy(b => b.Start).LastOrDefault();
        if (before != null && before.End > s) s = before.End;
        var after = _zoom.Where(b => b.Start > s).OrderBy(b => b.Start).FirstOrDefault();
        if (after != null && after.Start < e) e = after.Start;
        if (e - s < 1.0) { ZoomHint.Text = "Tu nie ma miejsca na nowe przybliżenie"; return; }
        PushZoomUndo();
        if (!ZoomOn) ZoomBox.IsChecked = true;
        var crop = Crop.Crop ?? new Rect(0, 0, _videoW, _videoH);
        var block = new ZoomBlock { Start = s, End = e, Level = 2 };
        block.Focus.Add(new ZoomFocus((s + e) / 2, crop.X + crop.Width / 2, crop.Y + crop.Height / 2));
        _zoom.Add(block);
        _zoom.Sort((a, b) => a.Start.CompareTo(b.Start));
        ZoomTrackBar.Selected = block;
        UpdateZoomUi();
        MarkStale();
    }

    private void DeleteZoomBlock()
    {
        if (ZoomTrackBar.Selected is not { } b) return;
        PushZoomUndo();
        _zoom.Remove(b);
        ZoomTrackBar.Selected = null;
        UpdateZoomUi();
        MarkStale();
    }

    private void PushZoomUndo()
    {
        _zoomUndo.Push(_zoom.Select(b => b.Clone()).ToList());
        if (_zoomUndo.Count > 100) { var keep = _zoomUndo.Take(100).Reverse().ToList(); _zoomUndo.Clear(); foreach (var k in keep) _zoomUndo.Push(k); }
    }

    /// <summary>Ctrl+Z dla przybliżeń (gdy ostatnia zmiana dotyczyła przybliżenia).</summary>
    private bool UndoZoom()
    {
        if (_zoomUndo.Count == 0 || _lastChangeWasZoom == false) return false;
        var prev = _zoomUndo.Pop();
        _zoom.Clear();
        _zoom.AddRange(prev);
        ZoomTrackBar.Selected = null;
        UpdateZoomUi();
        MarkStale();
        return true;
    }

    private bool? _lastChangeWasZoom;

    private void ZoomChanged()
    {
        _lastChangeWasZoom = true;
        _lastChangeWasCut = false;
        ZoomTrackBar.InvalidateVisual();
        ZoomEdit.Refresh();
        UpdateZoomPreview(Timeline.Position);
        MarkStale();
    }

    private void SyncZoomEdit()
    {
        var sel = ZoomOn ? ZoomTrackBar.Selected : null;
        ZoomEdit.Block = sel;
        ZoomEdit.VideoSize = new Size(_videoW, _videoH);
        ZoomEdit.Frame = Crop.Crop ?? Rect.Empty;
        ZoomEdit.Time = Timeline.Position;
        ZoomEdit.Visibility = sel != null && !Crop.Active ? Visibility.Visible : Visibility.Collapsed;
        ZoomEdit.Refresh();
    }

    private Rect ZoomFrame => Crop.Crop is { } r && r.Width > 1 ? r : new Rect(0, 0, _videoW, _videoH);

    /// <summary>Przybliżenie do konwersji albo null (wyłączone / brak bloków).</summary>
    private ZoomRequest? ExportZoom() =>
        ZoomOn && _zoom.Count > 0 ? new ZoomRequest(_zoom.Select(b => b.Clone()).ToList(), _videoW, _videoH, _srcFps) : null;

    /// <summary>
    /// Podgląd: prostokąt widoku V (piksele źródła) rozciągnięty na cały kadr C – ta sama geometria co filtr perspective.
    /// Przy ustawianiu przybliżenia (zaznaczony blok) i w trybie kadrowania podgląd pokazuje cały obraz.
    /// </summary>
    private void UpdateZoomPreview(double t)
    {
        bool active = ZoomOn && _zoom.Count > 0 && ZoomTrackBar.Selected == null && !Crop.Active;
        if (ZoomEdit.Visibility == Visibility.Visible) { ZoomEdit.Time = t; ZoomEdit.Refresh(); }
        if (!active) { ZoomHost.RenderTransform = Transform.Identity; return; }
        var frame = ZoomFrame;
        var v = new ZoomPath(_zoom, frame).At(t);
        if (v.W >= frame.Width - 0.01) { ZoomHost.RenderTransform = Transform.Identity; return; }
        double lw = ZoomHost.ActualWidth, lh = ZoomHost.ActualHeight;
        double s = Math.Min(lw / _videoW, lh / _videoH);
        if (s <= 0 || double.IsNaN(s)) return;
        double ox = (lw - _videoW * s) / 2, oy = (lh - _videoH * s) / 2;
        double k = frame.Width / v.W;
        // punkt ekranu p → (p − ekran(V.lewy górny)) · k + ekran(C.lewy górny)
        double vx = ox + (frame.X + v.X) * s, vy = oy + (frame.Y + v.Y) * s;
        double cx = ox + frame.X * s, cy = oy + frame.Y * s;
        ZoomHost.RenderTransform = new MatrixTransform(k, 0, 0, k, cx - vx * k, cy - vy * k);
    }

    // ---------- 2.0.0: odtwarzanie co klatkę ekranu ----------

    private readonly System.Diagnostics.Stopwatch _playClock = System.Diagnostics.Stopwatch.StartNew();
    private bool _playFrames;
    private double _rawPos = -1, _rawAt, _shownPos, _lastFrameAt;

    /// <summary>
    /// Znacznik, czas, rysunki, rozmycia i przybliżenie odświeżane z każdą klatką ekranu (wcześniej co 40 ms, czyli ~21 razy
    /// na sekundę i nierówno). Pozycja odtwarzacza zmienia się skokami, więc znacznik idzie własnym zegarem i jest łagodnie
    /// dociągany do odtwarzacza (duża różnica – np. po przewinięciu – od razu).
    /// </summary>
    private void StartPlayFrames()
    {
        if (_playFrames) return;
        _playFrames = true;
        _rawPos = -1;
        _shownPos = Timeline.Position;
        _lastFrameAt = _playClock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnPlayFrame;
    }

    private void StopPlayFrames()
    {
        if (!_playFrames) return;
        _playFrames = false;
        CompositionTarget.Rendering -= OnPlayFrame;
    }

    private void OnPlayFrame(object? sender, EventArgs e)
    {
        if (!_playing || !_mediaReady) { StopPlayFrames(); return; }
        double now = _playClock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrameAt, 0, 0.1);
        _lastFrameAt = now;
        double raw = Player.Position.TotalSeconds;
        if (IgnoreStaleAfterSkip(raw, now)) raw = _skipFloor; // 2.1.0: tuż po przeskoku wycięcia
        if (raw != _rawPos) { _rawPos = raw; _rawAt = now; }
        double est = _rawPos + Math.Min(0.1, now - _rawAt); // od ostatniej zmiany pozycji film szedł dalej
        _shownPos += dt;
        double err = est - _shownPos;
        if (Math.Abs(err) > 0.25) _shownPos = est; else _shownPos += err * 0.08;
        double pos = Math.Clamp(_shownPos, 0, Timeline.Duration);
        if (SkipCutDuringPlay(pos, now) is { } skipped)
        {
            if (double.IsNaN(skipped)) return; // wycięcie do końca przycięcia – stop
            pos = _shownPos = _rawPos = skipped; _rawAt = now;
        }
        Timeline.Position = pos;
        if (pos >= Timeline.End)
        {
            PausePlayback();
            SeekTo(Timeline.Start);
            return;
        }
        TimeText.Text = $"{Fmt(pos)} / {Fmt(Timeline.Duration)}";
        Annotations.Time = pos;
        Blurs.Time = pos;
        UpdateZoomPreview(pos);
    }

#if DEBUG
    internal List<ZoomBlock> TestZoomBlocks => _zoom;
    internal ZoomTrack TestZoomTrack => ZoomTrackBar;
    internal ZoomLayer TestZoomLayer => ZoomEdit;
    internal Transform TestZoomTransform => ZoomHost.RenderTransform;
    internal void TestZoomPreviewAt(double t) => UpdateZoomPreview(t);
    internal double TestSourceFps => _srcFps;
    internal FrameworkElement TestBlurToolButton => _toolBlur!;
    internal AnnotationLayer TestAnnotationLayer => Annotations;
    internal void TestSetToolSelect() => SetTool(null);
    internal void TestUndo() { if (!UndoZoom()) Undo(); }
    internal void TestDeleteZoom() => DeleteZoomBlock();
    internal void TestAddBlur(Rect r, double start, double end)
    {
        _ann.Add(new Annotation { Kind = AnnotationKind.Blur, P1 = r.TopLeft, P2 = r.BottomRight, Start = start, End = end });
        AnnotationsChanged();
    }
    internal string TestBlurInfo() => $"warstwa {Blurs.ActualWidth:0}×{Blurs.ActualHeight:0}, wideo {Blurs.VideoSize}, czas {Blurs.Time:0.00}, elementów {Blurs.Children.Count}: " +
        string.Join("; ", Blurs.Children.OfType<System.Windows.Controls.Border>().Select(b => $"{System.Windows.Controls.Canvas.GetLeft(b):0},{System.Windows.Controls.Canvas.GetTop(b):0} {b.Width:0}×{b.Height:0} efekt {b.Effect?.GetType().Name}/{(b.Child as UIElement)?.Effect?.GetType().Name}"));
    /// <summary>Obraz filmu w oknie (piksele, względem obszaru klienta) – do przechwycenia podglądu.</summary>
    internal Rect TestPlayerClientRect()
    {
        double lw = ZoomHost.ActualWidth, lh = ZoomHost.ActualHeight, s = Math.Min(lw / _videoW, lh / _videoH);
        var host = (FrameworkElement)ZoomHost.Parent; // ten sam rozmiar, ale bez transformacji przybliżenia
        var tl = host.TranslatePoint(new Point((lw - _videoW * s) / 2, (lh - _videoH * s) / 2), this);
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Rect(Math.Round(tl.X * dpi.DpiScaleX), Math.Round(tl.Y * dpi.DpiScaleY), Math.Round(_videoW * s * dpi.DpiScaleX), Math.Round(_videoH * s * dpi.DpiScaleY));
    }
    internal ConvertRequest TestRequest(string output) => new(_recording, output, Timeline.Start, Timeline.End, _settings.Target, _settings.Codec,
        _settings.IncludeAudio, _settings.Fps, _settings.MaxHeight, _settings.Speed, _settings.Window(_settings.Target),
        ExportAnnotations(), CurrentCrop(), CurrentMix(), null, ExportBlurs(), ExportZoom());
#endif
}
