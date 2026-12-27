using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace Nagrywarka;

/// <summary>
/// 2.2.0: „Nagrywaj bez odsłuchu” – dźwięk jednej aplikacji nagrywa się, ale prawie nie słychać go w głośnikach.
/// Sesje dźwięku tej aplikacji (wszystkie procesy jej drzewa, na każdym wyjściu) są ściszane do <see cref="Factor"/> dotychczasowej
/// głośności, a nagranie (process loopback, który bierze dźwięk PO głośności sesji) jest wzmacniane z powrotem 1/Factor
/// (<see cref="SafeGain"/>). Zapis jest zmiennoprzecinkowy, więc ściszenie i wzmocnienie niczego nie psują.
///  - przed ściszeniem znacznik na dysku (stara głośność każdej sesji) + RunOnce; po wyłączeniu – dokładnie stara głośność,
///  - gdy użytkownik sam zmieni głośność albo wyciszenie aplikacji – zostaje jego wybór, tryb się wyłącza,
///  - nowe sesje w trakcie (np. nowa karta przeglądarki) – też ściszane,
///  - awaria / brak prądu / zamknięta aplikacja: przywraca start programu, obserwator w tle (gdy aplikacja znowu zagra),
///    RunOnce przy logowaniu i deinstalator (--przywroc-powiadomienia).
/// Wyciszenia (Mute) nie rusza – wyciszona sesja nagrałaby się jako cisza.
/// </summary>
public sealed class AppSilencer : IDisposable
{
    /// <summary>Ściszenie: −80 dB (zmierzone: głośność sesji działa liniowo na próbki w nagraniu).</summary>
    public const float Factor = 1e-4f;
    /// <summary>Potrzebny dźwięk jednej aplikacji (process loopback, Windows 10 2004+).</summary>
    public static bool Supported => ProcessLoopbackCapture.Supported;
    public sealed record Entry(string Identifier, string Process, float Old, float Set, DateTime At);

    public static string DefaultMarkerPath => Path.Combine(Path.GetDirectoryName(AppSettings.FilePath)!, "glosnosc-przywroc.json");
    private const string RunOnceName = "NagrywarkaGlosnosc";
    /// <summary>Ile ściszeń działa teraz w tym procesie (obserwator przywracania wtedy czeka).</summary>
    public static int ActiveCount;
    private static readonly HashSet<AppSilencer> All = new();
    private static Timer? _watch;

    /// <summary>Wylogowanie / zamknięcie programu w trakcie: każda ściszona aplikacja od razu wraca.</summary>
    public static void StopAll()
    {
        List<AppSilencer> l; lock (All) l = All.ToList();
        foreach (var s in l) try { s.Stop(); } catch { }
    }

    /// <summary>
    /// Obserwator w tle: wpis w znaczniku (np. aplikacja była zamknięta, gdy program padł) – co 3 s próba przywrócenia,
    /// czyli zaraz po tym, jak aplikacja znowu zagra. Nie działa w trakcie własnego ściszania.
    /// </summary>
    public static void StartWatcher(string markerPath, Action<string> log)
    {
        _watch ??= new Timer(_ =>
        {
            try
            {
                if (ActiveCount > 0 || !HasPending(markerPath)) return;
                var r = Recover(markerPath);
                if (!r.Contains("przywrócone 0, zmienione przez użytkownika 0")) log(r);
            }
            catch { }
        }, null, 3000, 3000);
    }
    /// <summary>Tylko testy: inny klucz RunOnce (prawdziwego nie dotykamy).</summary>
    internal static string RunOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private static readonly object FileLock = new();

    private readonly string _name, _marker;
    private int _root;
    private readonly string? _runOnce;
    private readonly object _lock = new();
    private readonly Dictionary<string, Managed> _managed = new(); // klucz: identyfikator instancji sesji
    private Timer? _poll;
    private bool _active;

    private sealed class Managed
    {
        public required AudioSessionControl Session;
        public required Entry Entry;
        public required bool Mute;
    }

    /// <summary>Użytkownik sam zmienił głośność / wyciszenie – tryb wyłączony (opis do paska).</summary>
    public event Action<string>? UserTookOver;
    public bool Active { get { lock (_lock) return _active; } }
    public int Sessions { get { lock (_lock) return _managed.Count; } }
    public string LastAction { get; private set; } = "";

    public AppSilencer(int rootPid, string processName, string markerPath, string? runOnceCommand)
    {
        _root = rootPid; _name = processName; _marker = markerPath; _runOnce = runOnceCommand;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_active) return;
            _active = true;
            Interlocked.Increment(ref ActiveCount);
            lock (All) All.Add(this);
            try { if (_runOnce != null) SetRunOnce(_runOnce); } catch { }
            ScanLocked();
            LastAction = $"bez odsłuchu: {_name} – ściszone sesje: {_managed.Count}";
        }
        _poll = new Timer(_ => Poll(), null, 250, 250);
    }

    /// <summary>Wyłączenie: każda sesja, której nikt nie ruszał – dokładnie stara głośność.</summary>
    public void Stop() => StopCore(null);

    private void StopCore(string? keepInstance)
    {
        _poll?.Dispose(); _poll = null;
        lock (_lock)
        {
            if (!_active) return;
            _active = false;
            Interlocked.Decrement(ref ActiveCount);
            lock (All) All.Remove(this);
            int restored = 0, left = 0, kept = 0, gone = 0;
            var done = new List<Entry>();
            // każdy proces aplikacji ma własną głośność sesji; Windows pamięta ostatnią ustawioną dla aplikacji
            // i daje ją następnemu procesowi – dlatego każda sesja wraca do swojej starej głośności
            foreach (var (inst, m) in _managed)
            {
                var e = m.Entry;
                if (inst == keepInstance) { done.Add(e); kept++; continue; }
                // 2.2.1: proces aplikacji już zamknięty – jego sesja jeszcze wisi na liście, ale zmiana jej głośności nic nie daje
                // (Windows zapamiętał ściszenie dla następnego uruchomienia) – wpis zostaje, przywróci obserwator, gdy aplikacja znowu zagra
                if (!Live(m.Session)) { gone++; continue; }
                try
                {
                    var v = m.Session.SimpleAudioVolume;
                    float cur = v.Volume;
                    if (Near(cur, e.Set)) { v.Volume = e.Old; restored++; }
                    else if (!Near(cur, e.Old)) left++; // ktoś zmienił – zostaje jego głośność
                    done.Add(e);
                }
                catch { } // sesja zniknęła (proces zamknięty) – wpis zostaje, przywróci obserwator przy następnym uruchomieniu
            }
            _managed.Clear();
            RemoveEntries(_marker, done);
            if (ReadEntries(_marker).Count == 0) try { if (_runOnce != null) SetRunOnce(null); } catch { }
            LastAction = $"bez odsłuchu wyłączone: {_name} – przywrócone {restored}" + (left + kept > 0 ? $", zmienione przez użytkownika {left + kept}" : "") + (gone > 0 ? $", aplikacja zamknięta – czeka na ponowne uruchomienie {gone}" : "");
        }
    }

    private void Poll()
    {
        string? tookOver = null, keep = null;
        lock (_lock)
        {
            if (!_active) return;
            try
            {
                foreach (var (inst, m) in _managed)
                {
                    float v; bool mute;
                    try { v = m.Session.SimpleAudioVolume.Volume; mute = m.Session.SimpleAudioVolume.Mute; }
                    catch { continue; }
                    if (!Near(v, m.Entry.Set) || mute != m.Mute)
                    {
                        // zmieniona głośność – zostaje jego; samo wyciszenie – głośność wraca, wyciszenia nie ruszamy
                        keep = Near(v, m.Entry.Set) ? null : inst;
                        tookOver = mute != m.Mute ? "wyciszenie" : "głośność";
                        break;
                    }
                }
                if (tookOver == null)
                {
                    if (!AppAudio.IsAlive(_root) && AppAudio.FindRootProcess(_name) is { } r) _root = r; // aplikacja uruchomiona ponownie
                    ScanLocked();
                }
            }
            catch { }
        }
        if (tookOver != null)
        {
            StopCore(keep);
            LastAction = $"bez odsłuchu: użytkownik zmienił {tookOver} aplikacji {_name} – zostaje jego wybór, tryb wyłączony";
            UserTookOver?.Invoke(tookOver == "wyciszenie" ? "Zmieniłeś wyciszenie aplikacji – odsłuch wrócił." : "Zmieniłeś głośność aplikacji – odsłuch wrócił.");
        }
    }

    /// <summary>Nowe sesje drzewa procesów aplikacji: znacznik na dysku, potem ściszenie.</summary>
    private void ScanLocked()
    {
        var tree = AppAudio.Snapshot();
        var pending = ReadEntries(_marker);
        foreach (var s in AllSessions())
        {
            string inst;
            try
            {
                if (s.IsSystemSoundsSession) continue;
                int pid = (int)s.GetProcessID;
                if (pid == 0 || AppAudio.RootOf(pid, tree) != _root) continue;
                inst = s.GetSessionInstanceIdentifier;
                if (_managed.ContainsKey(inst)) continue;
            }
            catch { continue; }
            try
            {
                var vol = s.SimpleAudioVolume;
                float now = vol.Volume;
                string id = s.GetSessionIdentifier;
                // nowy proces aplikacji w trakcie: Windows daje mu ostatnią głośność aplikacji, czyli już ściszoną –
                // nie ściszamy drugi raz, prawdziwa stara głośność to ta z wpisu
                if (_managed.Values.FirstOrDefault(m => m.Entry.Identifier == id && Near(now, m.Entry.Set)) is { } same)
                {
                    var e2 = same.Entry with { At = DateTime.Now };
                    AddEntry(_marker, e2);
                    _managed[inst] = new Managed { Session = s, Entry = e2, Mute = vol.Mute };
                    continue;
                }
                // sesja po awarii (Windows pamięta głośność aplikacji) – prawdziwa stara głośność jest w znaczniku
                var old = pending.LastOrDefault(e => e.Identifier == id && Near(now, e.Set));
                float orig = old?.Old ?? now;
                var entry = new Entry(id, _name, orig, orig * Factor, DateTime.Now);
                AddEntry(_marker, entry); // najpierw znacznik…
                vol.Volume = entry.Set;   // …potem ściszenie
                _managed[inst] = new Managed { Session = s, Entry = entry, Mute = vol.Mute };
            }
            catch { }
        }
    }

    public void Dispose() => Stop();

    // ---------- przywracanie po awarii ----------

    /// <summary>
    /// Start programu / obserwator / RunOnce / deinstalator: wpisy znacznika → stara głośność, gdy sesja aplikacji istnieje i ma
    /// wciąż naszą głośność. Aplikacja nie działa – wpis czeka (Windows pamięta jej głośność, przywrócimy, gdy znowu zagra).
    /// </summary>
    public static string Recover(string markerPath)
    {
        if (!File.Exists(markerPath)) return "brak znacznika";
        var entries = ReadEntries(markerPath);
        if (entries.Count == 0) { TryDelete(markerPath); return "znacznik pusty"; }
        var sessions = AllSessions().ToList();
        var done = new List<Entry>();
        int restored = 0, changed = 0, waiting = 0;
        foreach (var e in entries)
        {
            var match = sessions.Where(s => { try { return s.GetSessionIdentifier == e.Identifier; } catch { return false; } }).ToList();
            if (match.Count == 0)
            {
                if ((DateTime.Now - e.At).TotalDays > 90) done.Add(e); else waiting++;
                continue;
            }
            foreach (var s in match)
            {
                try
                {
                    var v = s.SimpleAudioVolume;
                    if (Near(v.Volume, e.Set)) { v.Volume = e.Old; restored++; } else if (!Near(v.Volume, e.Old)) changed++;
                }
                catch { }
            }
            done.Add(e);
        }
        RemoveEntries(markerPath, done);
        return $"głośność aplikacji: przywrócone {restored}, zmienione przez użytkownika {changed}, czeka na uruchomienie aplikacji {waiting}";
    }

    public static bool HasPending(string markerPath) => File.Exists(markerPath);

    // ---------- pomocnicze ----------

    /// <summary>Sesja żywego procesu (sesje zamkniętych procesów zostają chwilę na liście jako „wygasłe”).</summary>
    internal static bool Live(AudioSessionControl s)
    {
        try
        {
            if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) return false;
            int pid = (int)s.GetProcessID;
            return pid == 0 || AppAudio.IsAlive(pid);
        }
        catch { return false; }
    }

    internal static bool Near(float a, float b) => Math.Abs(a - b) <= Math.Max(1e-7f, Math.Abs(b) * 0.02f);

    private static IEnumerable<AudioSessionControl> AllSessions()
    {
        var list = new List<AudioSessionControl>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var dev in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var mgr = dev.AudioSessionManager;
                    mgr.RefreshSessions();
                    var ss = mgr.Sessions;
                    for (int i = 0; i < ss.Count; i++) if (Live(ss[i])) list.Add(ss[i]);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    internal static List<Entry> ReadEntries(string path)
    {
        lock (FileLock)
        {
            try { return File.Exists(path) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? new() : new(); }
            catch { return new(); }
        }
    }

    private static void WriteEntries(string path, List<Entry> entries)
    {
        lock (FileLock)
        {
            if (entries.Count == 0) { TryDelete(path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(fs, entries);
                fs.Flush(true);
            }
            File.Move(tmp, path, true);
        }
    }

    private static void AddEntry(string path, Entry e)
    {
        lock (FileLock) { var l = ReadEntries(path); l.Add(e); WriteEntries(path, l); }
    }

    private static void RemoveEntries(string path, List<Entry> remove)
    {
        if (remove.Count == 0) return;
        lock (FileLock)
        {
            var l = ReadEntries(path);
            foreach (var r in remove) { int i = l.FindIndex(x => x == r); if (i >= 0) l.RemoveAt(i); }
            WriteEntries(path, l);
        }
    }

    private static void TryDelete(string p) { try { File.Delete(p); } catch { } }

    private static void SetRunOnce(string? command)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunOnceKey, true);
        if (command == null) k.DeleteValue(RunOnceName, false);
        else k.SetValue(RunOnceName, command, RegistryValueKind.String);
    }
}

/// <summary>
/// 2.2.0: wzmocnienie dźwięku aplikacji ściszonej przez <see cref="AppSilencer"/> – bez skoków i bez „wystrzału”:
///  - spadek wzmocnienia od razu, wzrost dopiero po <see cref="HoldMs"/> (dane w drodze są jeszcze sprzed zmiany głośności)
///    i płynnie (<see cref="RampMs"/>),
///  - kawałek, który po wzmocnieniu przekroczyłby pełną skalę dwukrotnie (dźwięk nieściszony: nowa karta, zmiana głośności
///    zanim ją zauważono) – bez wzmocnienia, czyli tak głośno jak w aplikacji; lekko ponad – wzmocnienie zmniejszone do pełnej skali,
///  - na końcu twarde ograniczenie do ±pełnej skali.
/// </summary>
public sealed class SafeGain
{
    public int HoldMs { get; set; } = 300;
    public int RampMs { get; set; } = 40;
    /// <summary>Pełna skala (1 = 0 dBFS). Testy podają mniejszą, zgodną z cichym sygnałem testowym.</summary>
    public double FullScale { get; set; } = 1.0;
    private double _target = 1, _g = 1;
    private long _frame, _holdUntil;
    private readonly object _lock = new();
    public int Fallbacks { get; private set; }
    public double Current { get { lock (_lock) return _g; } }

    public void SetTarget(double t)
    {
        lock (_lock)
        {
            _target = t;
            if (t < _g) _g = t;
            else if (t > _g) _holdUntil = _frame + HoldFrames;
        }
    }

    private int _rate = 48000;
    private long HoldFrames => (long)_rate * HoldMs / 1000;

    public bool Idle { get { lock (_lock) return _target == 1 && _g == 1; } }

    /// <summary>Próbki float przeplatane (channels kanałów) – zmienia w miejscu.</summary>
    public void Process(Span<float> x, int channels, int rate)
    {
        lock (_lock)
        {
            _rate = rate;
            int frames = x.Length / channels;
            if (_target == 1 && _g == 1) { _frame += frames; return; }
            float pk = 0;
            foreach (var v in x) { float a = Math.Abs(v); if (a > pk) pk = a; }
            if (pk * _g > FullScale)
            {
                Fallbacks++;
                _g = pk * _g > 2 * FullScale ? Math.Min(_g, 1) : Math.Max(Math.Min(_g, 1), FullScale / pk);
                _holdUntil = _frame + frames + HoldFrames;
            }
            double rampFrames = Math.Max(1, (double)rate * RampMs / 1000);
            double up = Math.Pow(1e4, 1 / rampFrames); // 80 dB w RampMs
            float lim = (float)FullScale;
            for (int f = 0; f < frames; f++)
            {
                if (_g < _target && _frame + f >= _holdUntil) _g = Math.Min(_target, _g * up);
                float g = (float)_g;
                for (int c = 0; c < channels; c++)
                {
                    ref float s = ref x[f * channels + c];
                    s = Math.Clamp(s * g, -lim, lim);
                }
            }
            _frame += frames;
        }
    }
}

/// <summary>
/// 2.2.0: poziom źródła dźwięku do paska nagrywania – z próbek, które naprawdę trafiają do pliku (po wzmocnieniu).
/// Stany: gra / cisza (zwykła cisza, bez alarmu) / nie nagrywa (aplikacja zamknięta, urządzenie zniknęło, błąd, brak danych).
/// </summary>
public sealed class AudioMeter
{
    public enum State { Playing, Silent, Failed }
    public const double SilentDb = -60;
    private readonly object _lock = new();
    private float _peak;
    private long _lastData = Environment.TickCount64, _lastLoud = Environment.TickCount64;
    private string? _fail;

    public void Feed(float peak)
    {
        lock (_lock)
        {
            long now = Environment.TickCount64;
            _lastData = now;
            if (peak > _peak) _peak = peak;
            if (peak > 0.001f) _lastLoud = now; // −60 dBFS
        }
    }

    public void Fail(string? why) { lock (_lock) _fail = why; }

    /// <summary>Szczyt od ostatniego odczytu (dBFS) i stan.</summary>
    public (double Db, State State, string? Why) Read()
    {
        lock (_lock)
        {
            long now = Environment.TickCount64;
            double db = _peak <= 1e-9 ? -120 : 20 * Math.Log10(_peak);
            _peak = 0;
            if (_fail != null) return (db, State.Failed, _fail);
            if (now - _lastData > 2000) return (db, State.Failed, "brak danych");
            if (now - _lastLoud > 3000) return (db, State.Silent, null);
            return (db, State.Playing, null);
        }
    }

    internal static float Peak(ReadOnlySpan<float> x)
    {
        float pk = 0;
        foreach (var v in x) { float a = Math.Abs(v); if (a > pk) pk = a; }
        return pk;
    }

    internal static float Peak(ReadOnlySpan<short> x)
    {
        int pk = 0;
        foreach (var v in x) { int a = Math.Abs((int)v); if (a > pk) pk = a; }
        return pk / 32768f;
    }
}
