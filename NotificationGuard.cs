using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace Nagrywarka;

/// <summary>
/// 2.1.0: miejsce, gdzie Windows trzyma przełącznik „Powiadomienia” (HKCU, bez uprawnień administratora),
/// plus wpis RunOnce (przywrócenie przy następnym logowaniu, gdyby program nie zdążył). W testach – udawane.
/// </summary>
public interface INotificationStore
{
    /// <summary>Wartość NOC_GLOBAL_SETTING_TOASTS_ENABLED; null = nie ma jej (domyślnie powiadomienia włączone).</summary>
    int? ReadToasts();
    void WriteToasts(int value);
    void DeleteToasts();
    /// <summary>Polecenie RunOnce (null = usuń wpis).</summary>
    void SetRunOnce(string? command);
}

public sealed class RegistryNotificationStore : INotificationStore
{
    private readonly string Key, RunOnceKey;
    private const string Value = "NOC_GLOBAL_SETTING_TOASTS_ENABLED";
    private const string RunOnceName = "NagrywarkaPowiadomienia";

    /// <summary>Domyślnie prawdziwe klucze Windows; test podaje własny, osobny klucz (prawdziwego nie dotyka).</summary>
    public RegistryNotificationStore(string key = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings",
        string runOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce")
    {
        Key = key; RunOnceKey = runOnceKey;
    }

    public int? ReadToasts()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(Value) is int v ? v : null;
    }

    public void WriteToasts(int value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key, true);
        k.SetValue(Value, value, RegistryValueKind.DWord);
        k.Flush();
    }

    public void DeleteToasts()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key, true);
        k?.DeleteValue(Value, false);
        k?.Flush();
    }

    public void SetRunOnce(string? command)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunOnceKey, true);
        if (command == null) k.DeleteValue(RunOnceName, false);
        else k.SetValue(RunOnceName, command, RegistryValueKind.String);
        k.Flush();
    }
}

/// <summary>Udawany rejestr do testów (prawdziwy klucz użytkownika nigdy nie jest ruszany w trybie testowym).</summary>
public sealed class FakeNotificationStore : INotificationStore
{
    public int? Toasts;
    public string? RunOnce;
    public int Writes, Deletes;
    public bool FailWrite;
    public int? ReadToasts() => Toasts;
    public void WriteToasts(int value) { if (FailWrite) throw new UnauthorizedAccessException("udawany błąd zapisu"); Toasts = value; Writes++; }
    public void DeleteToasts() { Toasts = null; Deletes++; }
    public void SetRunOnce(string? command) => RunOnce = command;
}

/// <summary>
/// 2.1.0: ukrywanie powiadomień Windows na czas nagrywania (przełącznik w oknie głównym, domyślnie wyłączony).
///  - przed zmianą zapisuje znacznik (stara wartość albo „nie było jej”) i wpis RunOnce; dopiero potem ustawia 0,
///  - po nagraniu przywraca dokładnie to, co było (nie było wartości → usuwa ją, nie wpisuje 1) i kasuje znacznik,
///  - gdy w trakcie użytkownik sam włączy powiadomienia – zostawia jego wybór (nic nie przywraca),
///  - powiadomienia już wyłączone przez użytkownika (0) – nic nie rusza; trybu „Nie przeszkadzać” nie zmienia nigdy,
///  - awaria / brak prądu / wylogowanie / aktualizacja / odinstalowanie: znacznik zostaje, a przywraca start programu
///    (przed wszystkim innym), RunOnce przy następnym logowaniu albo deinstalator (--przywroc-powiadomienia).
/// </summary>
public sealed class NotificationGuard
{
    public sealed record Marker(bool HadValue, int? OldValue, int Pid, DateTime ProcessStart, DateTime SetAt);

    private readonly INotificationStore _store;
    private readonly string _markerPath;
    private readonly string? _runOnceCommand;
    private readonly object _lock = new();
    private Timer? _watch;
    private bool _active;
    private int _refs; // nagranie obrazu i nagranie dźwięku naraz – przywracamy po ostatnim

    public NotificationGuard(INotificationStore store, string markerPath, string? runOnceCommand)
    {
        _store = store; _markerPath = markerPath; _runOnceCommand = runOnceCommand;
    }

    public static NotificationGuard? Current { get; set; }

    internal INotificationStore Store => _store;

    public static string DefaultMarkerPath => Path.Combine(Path.GetDirectoryName(AppSettings.FilePath)!, "powiadomienia-przywroc.json");

    public bool Active { get { lock (_lock) return _active; } }

    /// <summary>Co się stało przy ostatniej operacji (do logu i testów).</summary>
    public string LastAction { get; private set; } = "";

    /// <summary>Początek nagrywania: wyłącza wyskakujące powiadomienia (o ile są włączone). true = wyłączone przez nas.</summary>
    public bool Begin()
    {
        lock (_lock)
        {
            if (_active) { _refs++; LastAction = "już aktywne (kolejne nagranie)"; return true; }
            int? now;
            try { now = _store.ReadToasts(); }
            catch (Exception ex) { LastAction = "odczyt nie wyszedł: " + ex.Message; return false; }
            if (now == 0) { LastAction = "powiadomienia już wyłączone przez użytkownika – nic nie zmieniam"; return false; }
            var me = Process.GetCurrentProcess();
            var marker = new Marker(now != null, now, me.Id, SafeStart(me), DateTime.Now);
            try
            {
                WriteMarker(marker); // najpierw znacznik (na dysk, bez bufora)…
                if (_runOnceCommand != null) _store.SetRunOnce(_runOnceCommand); // …i przywrócenie przy następnym logowaniu…
                _store.WriteToasts(0); // …dopiero potem zmiana
            }
            catch (Exception ex)
            {
                // nie wyszło – sprzątamy, żeby nic nie zostało w połowie
                try { RestoreCore(marker, "po nieudanym wyłączeniu"); } catch { }
                LastAction = "wyłączenie nie wyszło: " + ex.Message;
                return false;
            }
            _active = true;
            _refs = 1;
            LastAction = now == null ? "wyłączone (wartości wcześniej nie było)" : $"wyłączone (było {now})";
            // użytkownik może w trakcie sam włączyć powiadomienia – wtedy zostawiamy jego wybór
            _watch = new Timer(_ => Watch(), null, 2000, 2000);
            return true;
        }
    }

    private void Watch()
    {
        lock (_lock)
        {
            if (!_active) return;
            int? v;
            try { v = _store.ReadToasts(); } catch { return; }
            if (v == 0) return;
            // ktoś (użytkownik w Ustawieniach) zmienił – to już jego wybór, nie przywracamy
            _active = false;
            _refs = 0;
            _watch?.Dispose(); _watch = null;
            try { if (_runOnceCommand != null) _store.SetRunOnce(null); } catch { }
            DeleteMarker();
            LastAction = $"użytkownik sam zmienił ustawienie w trakcie (teraz {(v?.ToString() ?? "brak wartości")}) – zostawiam";
        }
    }

    /// <summary>Koniec nagrywania (także przy błędzie / wyjściu / wylogowaniu): przywraca to, co było.</summary>
    public void End()
    {
        lock (_lock)
        {
            if (!_active) return;
            if (--_refs > 0) { LastAction = "inne nagranie jeszcze trwa"; return; }
            _watch?.Dispose(); _watch = null;
            _active = false;
            var m = ReadMarker();
            RestoreCore(m, "po nagraniu");
        }
    }

    /// <summary>Do testów: sprawdzenie zmiany „od razu”, bez czekania na zegar.</summary>
    internal void TestWatchNow() => Watch();

    /// <summary>
    /// Start programu (przed wszystkim innym) / deinstalator / RunOnce: znacznik po nagraniu, które nie skończyło się normalnie.
    /// Gdy proces, który go zapisał, nadal działa (nagrywa) – nic nie robimy.
    /// </summary>
    public string RecoverIfNeeded()
    {
        lock (_lock)
        {
            if (_active) return LastAction = "nagrywanie trwa w tym procesie";
            if (!File.Exists(_markerPath)) return LastAction = "brak znacznika";
            var m = ReadMarker();
            if (m != null && m.Pid != Environment.ProcessId && IsAlive(m)) return LastAction = $"nagrywanie trwa w procesie {m.Pid} – nie ruszam";
            RestoreCore(m, "po przerwanym nagraniu");
            return LastAction;
        }
    }

    private void RestoreCore(Marker? m, string when)
    {
        int? now = null;
        try { now = _store.ReadToasts(); } catch { }
        if (now == 0)
        {
            // nasza wartość – przywracamy. Znacznik nieczytelny: najbezpieczniej „jak domyślnie” (bez wartości = włączone)
            if (m is { HadValue: true, OldValue: { } old }) _store.WriteToasts(old);
            else _store.DeleteToasts();
            LastAction = $"przywrócone {when} ({(m is { HadValue: true } ? $"wartość {m.OldValue}" : "wartość usunięta, jak było")})";
        }
        else LastAction = $"{when}: ustawienie zmienione przez użytkownika (teraz {(now?.ToString() ?? "brak wartości")}) – zostawiam";
        try { if (_runOnceCommand != null) _store.SetRunOnce(null); } catch { }
        DeleteMarker();
    }

    private static DateTime SafeStart(Process p) { try { return p.StartTime; } catch { return DateTime.MinValue; } }

    private static bool IsAlive(Marker m)
    {
        try
        {
            using var p = Process.GetProcessById(m.Pid);
            if (p.HasExited) return false;
            // ten sam numer może dostać inny proces – liczy się też czas startu i nazwa
            return Math.Abs((SafeStart(p) - m.ProcessStart).TotalSeconds) < 2 && p.ProcessName.StartsWith("Nagrywarka", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void WriteMarker(Marker m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_markerPath)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(m);
        using var fs = new FileStream(_markerPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        fs.Write(bytes);
        fs.Flush(true);
    }

    private Marker? ReadMarker()
    {
        try { return JsonSerializer.Deserialize<Marker>(File.ReadAllBytes(_markerPath)); }
        catch { return null; }
    }

    private void DeleteMarker() { try { File.Delete(_markerPath); } catch { } }
}
