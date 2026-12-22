using System.Text.Json;

namespace Nagrywarka;

/// <summary>
/// Ostatnie gotowe pliki (po konwersji) – 5 najnowszych, zostają po ponownym uruchomieniu.
/// Trzymane w %TEMP%\Nagrywarka\ostatnie – tam, gdzie w 1.6.5 był „schowek”. W 1.7.0–1.7.1 były w %LOCALAPPDATA%\Nagrywarka,
/// ale wklejone stamtąd pliki Discord i Messenger przyjmowały jako puste (przeglądarki Chromium nie czytają plików z AppData\Local
/// poza folderem Temp). Nasze sprzątanie czyści tylko sesje\ i schowek\, więc ostatnie\ zostaje.
/// Każdy wpis to osobny folder z plikiem (albo kilkoma częściami) i opisem wpis.json.
/// </summary>
public static class RecentFiles
{
    public const int Keep = 5;
    // testy (tylko Debug) mają własny folder – nigdy nie wypychają prawdziwych „Ostatnich nagrań” użytkownika
    public static string Root => Path.Combine(TempFiles.Root, "ostatnie"); // w testach TempFiles.Root to osobny folder testów
    private static string OldRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nagrywarka", "ostatnie");

    /// <summary>Przenosi wpisy z 1.7.0–1.7.1 (%LOCALAPPDATA%) do %TEMP%. Wołane przy starcie.</summary>
    public static void MigrateFromOldLocation()
    {
        try
        {
            if (!Directory.Exists(OldRoot)) return;
            Directory.CreateDirectory(Root);
            foreach (var dir in Directory.GetDirectories(OldRoot))
            {
                var dest = Path.Combine(Root, Path.GetFileName(dir));
                if (Directory.Exists(dest)) continue;
                try { Directory.Move(dir, dest); } // ten sam dysk – szybkie przeniesienie
                catch
                {
                    Directory.CreateDirectory(dest);
                    foreach (var f in Directory.GetFiles(dir)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
                    Directory.Delete(dir, true);
                }
            }
            if (!Directory.EnumerateFileSystemEntries(OldRoot).Any()) Directory.Delete(OldRoot);
            Log.Write("ostatnie: przeniesione do " + Root);
        }
        catch (Exception ex) { Log.Write("ostatnie: przenoszenie nie powiodło się – " + ex.Message); }
    }
    private const string Meta = "wpis.json";

    public sealed record Entry(string Dir, DateTime Created, string[] Files, string Summary)
    {
        public string Name => Files.Length == 1 ? Path.GetFileName(Files[0]) : $"{Path.GetFileNameWithoutExtension(Files[0]).Replace("_cz1", "")} ({Files.Length} części)";
        public long Bytes => Files.Sum(f => File.Exists(f) ? new FileInfo(f).Length : 0);
        public bool Exists => Files.Length > 0 && Files.All(File.Exists);
        /// <summary>1.8.1: sam dźwięk (MP3).</summary>
        public bool IsAudio => Files.Length > 0 && Files[0].EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Stored(DateTime Created, string[] Files, string Summary);

    /// <summary>Wywoływane na wątku UI po dodaniu / usunięciu wpisu.</summary>
    public static event Action? Changed;

    /// <summary>Nowy folder na wynik konwersji (do niego trafia też plik roboczy).</summary>
    public static string NewEntryDir()
    {
        var dir = Path.Combine(Root, DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Zapisuje gotowy wpis i usuwa najstarsze ponad limit.</summary>
    public static void Register(IReadOnlyList<string> files, string summary)
    {
        if (files.Count == 0) return;
        var dir = Path.GetDirectoryName(files[0])!;
        try
        {
            // tylko nazwy plików – folder może się przenieść razem z profilem użytkownika
            var stored = new Stored(DateTime.Now, files.Select(Path.GetFileName).ToArray()!, summary);
            File.WriteAllText(Path.Combine(dir, Meta), JsonSerializer.Serialize(stored));
        }
        catch (Exception ex) { Log.Write("ostatnie: nie zapisano wpisu – " + ex.Message); }
        Prune();
        RaiseChanged();
    }

    public static List<Entry> All()
    {
        var list = new List<Entry>();
        if (!Directory.Exists(Root)) return list;
        foreach (var dir in Directory.GetDirectories(Root))
        {
            try
            {
                var meta = Path.Combine(dir, Meta);
                if (!File.Exists(meta)) continue;
                var s = JsonSerializer.Deserialize<Stored>(File.ReadAllText(meta));
                if (s == null || s.Files.Length == 0) continue;
                var e = new Entry(dir, s.Created, s.Files.Select(f => Path.Combine(dir, Path.GetFileName(f))).ToArray(), s.Summary);
                if (e.Exists) list.Add(e);
            }
            catch { }
        }
        return list.OrderByDescending(e => e.Created).ToList();
    }

    public static Entry? Latest => All().FirstOrDefault();

    /// <summary>Zostaje 5 najnowszych; foldery bez opisu (przerwana konwersja) starsze niż dzień też znikają.</summary>
    public static void Prune()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            var keep = All().Take(Keep).Select(e => Path.GetFullPath(e.Dir)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Directory.GetDirectories(Root))
            {
                if (keep.Contains(Path.GetFullPath(dir))) continue;
                bool described = File.Exists(Path.Combine(dir, Meta));
                if (described || DateTime.Now - Directory.GetLastWriteTime(dir) > TimeSpan.FromDays(1))
                    try { Directory.Delete(dir, true); } catch { }
            }
        }
        catch { }
    }

    private static void RaiseChanged() =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());

    // ---------- działania (okno główne, zasobnik) ----------

    public static void Copy(Entry e)
    {
#if DEBUG
        if (App.TestDryRun is { } dry) { dry.Add("kopiuj"); return; }
#endif
        ClipboardHelper.CopyFiles(e.Files);
    }

    public static void ShowInFolder(Entry e)
    {
#if DEBUG
        if (App.TestDryRun is { } dry) { dry.Add("pokaz"); return; }
#endif

        if (e.Exists) System.Diagnostics.Process.Start(Native.ExplorerPath, $"/select,\"{e.Files[0]}\"");
    }

    /// <summary>Zapisz jako… – jeden plik: wybór nazwy; kilka części: wybór folderu.</summary>
    public static bool SaveAs(Entry e, System.Windows.Window? owner, string initialFolder)
    {
#if DEBUG
        if (App.TestDryRun is { } dry) { dry.Add("zapisz"); return false; }
#endif

        string startDir = Directory.Exists(initialFolder) ? initialFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        try
        {
            if (e.Files.Length == 1)
            {
                var ext = Path.GetExtension(e.Files[0]);
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = Path.GetFileName(e.Files[0]),
                    Filter = ext.ToLowerInvariant() switch { ".gif" => "Animacja GIF|*.gif", ".webp" => "Animacja WebP|*.webp", ".mp3" => "Dźwięk MP3|*.mp3", _ => "Wideo MP4|*.mp4" },
                    InitialDirectory = startDir,
                };
                if (dlg.ShowDialog(owner) != true) return false;
                File.Copy(e.Files[0], dlg.FileName, true);
                return true;
            }
            var fd = new Microsoft.Win32.OpenFolderDialog { Title = "Folder na części nagrania", InitialDirectory = startDir };
            if (fd.ShowDialog(owner) != true) return false;
            foreach (var f in e.Files) File.Copy(f, Path.Combine(fd.FolderName, Path.GetFileName(f)), true);
            return true;
        }
        catch (Exception ex)
        {
            DarkDialog.ShowModal(owner, "Nie udało się zapisać:\n" + ex.Message, "Nagrywarka", DialogKind.Error);
            return false;
        }
    }
}
