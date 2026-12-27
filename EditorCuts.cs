using System.Globalization;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// 2.1.0: wycinanie fragmentów ze środka. ✂ (albo X) w miejscu odtwarzania zaznacza początek, drugie ✂ – miejsce,
/// od którego film gra dalej. Wycięte kawałki są na osi czerwone w paski, każdy z ↺ (przywróć); Ctrl+Z cofa.
/// Podgląd je przeskakuje, długość / szacunek / próbka ruchu / konwersja liczą tylko to, co zostaje.
/// </summary>
public partial class EditorWindow
{
    private readonly List<TimeRange> _cuts = new();
    private readonly Stack<List<TimeRange>> _cutUndo = new();
    private bool _lastChangeWasCut;
    private double? _pendingCut;
    // po przeskoczeniu wycięcia odtwarzacz przez chwilę podaje jeszcze starą pozycję – nie cofamy wtedy znacznika
    private double _skipFloor = -1, _skipGuardUntil;

    private void SetupCuts()
    {
        Timeline.CutRestoreRequested += c =>
        {
            int i = _cuts.FindIndex(x => Math.Abs(x.Start - c.Start) < 1e-9 && Math.Abs(x.End - c.End) < 1e-9);
            if (i < 0) return;
            PushCutUndo();
            _cuts.RemoveAt(i);
            CutsChanged();
            SetStatus(StatusKind.Info, $"Przywrócono {Fmt(c.Start)}–{Fmt(c.End)} · Ctrl+Z cofa");
        };
    }

    /// <summary>Lista wycięć do konwersji (kopia) – null, gdy nic nie wycięto (wynik jak w 2.0.1).</summary>
    private IReadOnlyList<TimeRange>? ExportCuts() => _cuts.Count > 0 ? _cuts.ToList() : null;

    private IReadOnlyList<TimeRange> LocalCuts() => Cuts.Local(_cuts, Timeline.Start, Timeline.End);

    /// <summary>Długość po przycięciu i wycięciu (przed przyspieszeniem).</summary>
    private double KeptLength() => Math.Max(0, Timeline.End - Timeline.Start - Cuts.Removed(LocalCuts()));

    private string CutsKey() => string.Join(",", _cuts.Select(c => FormattableString.Invariant($"{c.Start:0.###}-{c.End:0.###}")));

    /// <summary>Do siatki klatek źródła – wycięcie zaczyna się dokładnie na pokazanej klatce.</summary>
    private double SnapToFrame(double t)
    {
        double fps = _srcFps > 1 ? _srcFps : 30;
        return Math.Clamp(Math.Floor(t * fps + 1e-6) / fps, 0, Timeline.Duration);
    }

    private void Cut_Click(object sender, RoutedEventArgs e) => MarkCut();

    private void MarkCut()
    {
        if (!_mediaReady) return;
        double t = SnapToFrame(Timeline.Position);
        if (_pendingCut is not { } p)
        {
            _pendingCut = t;
            Timeline.PendingCut = t;
            SetStatus(StatusKind.Info, $"Początek wycięcia: {Fmt(t)} – przejdź tam, gdzie film ma grać dalej, i kliknij ✂ (X) jeszcze raz · Esc anuluje");
            return;
        }
        CancelPendingCut();
        double s = Math.Min(p, t), en = Math.Max(p, t);
        double minLen = Math.Max(Cuts.MinPiece, 1 / (_srcFps > 1 ? _srcFps : 30) - 1e-6);
        if (en - s < minLen)
        {
            SetStatus(StatusKind.Info, "Początek i koniec wycięcia są w tym samym miejscu – przesuń znacznik i spróbuj jeszcze raz.");
            return;
        }
        var next = Cuts.Merge(_cuts.Append(new TimeRange(s, en)), Timeline.Duration);
        double kept = Timeline.End - Timeline.Start - Cuts.Removed(Cuts.Local(next, Timeline.Start, Timeline.End));
        if (kept < 0.3)
        {
            SetStatus(StatusKind.Info, "Nie da się wyciąć całego filmu – zostaw choć kawałek.");
            return;
        }
        PushCutUndo();
        _cuts.Clear();
        _cuts.AddRange(next);
        CutsChanged();
        // znacznik za wycięciem – od razu widać, jak film się skleja
        if (Timeline.Position >= s && Timeline.Position < en) SeekTo(Math.Min(en, Timeline.Duration));
        SetStatus(StatusKind.Info, $"Wycięto {Fmt(s)}–{Fmt(en)} ({(en - s).ToString("0.0", CultureInfo.CurrentCulture)} s) · ↺ na osi przywraca, Ctrl+Z cofa");
    }

    private bool CancelPendingCut()
    {
        if (_pendingCut == null) return false;
        _pendingCut = null;
        Timeline.PendingCut = null;
        return true;
    }

    private void PushCutUndo()
    {
        _cutUndo.Push(_cuts.ToList());
        if (_cutUndo.Count > 100) { var keep = _cutUndo.Take(100).Reverse().ToList(); _cutUndo.Clear(); foreach (var k in keep) _cutUndo.Push(k); }
        _lastChangeWasCut = true;
        _lastChangeWasZoom = false;
    }

    /// <summary>Ctrl+Z dla wycięć (gdy ostatnia zmiana dotyczyła wycięcia).</summary>
    private bool UndoCut()
    {
        if (!_lastChangeWasCut || _cutUndo.Count == 0) return false;
        var prev = _cutUndo.Pop();
        _cuts.Clear();
        _cuts.AddRange(prev);
        CutsChanged();
        if (_cutUndo.Count == 0) _lastChangeWasCut = false;
        SetStatus(StatusKind.Info, "Cofnięto zmianę wycięcia.");
        return true;
    }

    /// <summary>Ctrl+Z / przycisk cofania: ostatnia zmiana – wycięcie, przybliżenie albo rysunek.</summary>
    private void UndoAny()
    {
        if (!UndoCut() && !UndoZoom()) Undo();
    }

    private void CutsChanged()
    {
        Timeline.Cuts = _cuts;
        MarkStale();
        UpdateRangeText();
    }

    /// <summary>
    /// Podgląd: gdy odtwarzanie wchodzi w wycięty kawałek, skok na jego koniec (albo koniec przycięcia → stop).
    /// Bez zmiany IsMuted (błąd 1.6.4) – tylko pozycja. Zwraca nową pozycję albo null.
    /// </summary>
    private double? SkipCutDuringPlay(double pos, double now)
    {
        if (_cuts.Count == 0 || pos < Timeline.Start) return null;
        if (Cuts.SkipTo(_cuts, pos, 0.02) is not { } to) return null;
        if (to >= Timeline.End - 0.02)
        {
            PausePlayback();
            SeekTo(Timeline.Start);
            return double.NaN;
        }
        Player.Position = TimeSpan.FromSeconds(to);
        _skipFloor = to;
        _skipGuardUntil = now + 0.4;
        _skips++;
        return to;
    }

    private int _skips;

    /// <summary>Stara pozycja odtwarzacza tuż po przeskoku – ignorowana.</summary>
    private bool IgnoreStaleAfterSkip(double raw, double now) => now < _skipGuardUntil && raw < _skipFloor - 0.05;

    /// <summary>Start odtwarzania w wyciętym kawałku – od jego końca.</summary>
    private void SkipCutAtStart()
    {
        if (Cuts.SkipTo(_cuts, Timeline.Position) is { } to && to < Timeline.End - 0.05) SeekTo(to);
    }

#if DEBUG
    internal IReadOnlyList<TimeRange> TestCuts => _cuts;
    internal double? TestPendingCut => _pendingCut;
    internal int TestSkips => _skips;
    internal double TestKeptLength => KeptLength();
    internal string TestLengthText => LengthText.Text;
    internal string TestStatusText => StatusText.Text;
    internal ConvertRequest TestBuildRequest() => new(_recording, "", Timeline.Start, Timeline.End, _settings.Target, _settings.Codec,
        _settings.IncludeAudio, _settings.Fps, _settings.MaxHeight, _settings.Speed, _settings.Window(_settings.Target),
        ExportAnnotations(), CurrentCrop(), CurrentMix(), null, ExportBlurs(), ExportZoom(), ExportCuts());
    internal void TestCtrlZ() => UndoAny();
    internal void TestMarkCut() => MarkCut();
    /// <summary>Zamknięcie bez pytania „usunąć nagranie?” (okno dialogowe wzięłoby fokus).</summary>
    internal void TestCloseQuietly() { _saved = true; Close(); }
    internal void TestPlay() { if (!_playing) TogglePlay(); }
    internal void TestPause() => PausePlayback();
#endif
}
