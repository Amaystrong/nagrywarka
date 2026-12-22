namespace Nagrywarka;

/// <summary>
/// Pliki tymczasowe w %TEMP%\Nagrywarka.
///  - sesje\…   surowe nagranie, dźwięk, podgląd (kasowane po zamknięciu edytora),
///  - schowek\… gotowe pliki wrzucone do schowka (kasowane automatycznie po kilku godzinach).
/// </summary>
public static class TempFiles
{
    public static string Root => App.TestDataRoot is { } t ? Path.Combine(t, "temp") : Path.Combine(Path.GetTempPath(), "Nagrywarka");
    public static string SessionsDir => Path.Combine(Root, "sesje");
    public static string ClipboardDir => Path.Combine(Root, "schowek");

    private static readonly TimeSpan ClipboardKeep = TimeSpan.FromHours(6);

    public static string NewSession()
    {
        var dir = Path.Combine(SessionsDir, DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Ścieżka na gotowy plik do schowka, z czytelną nazwą (widać ją po wklejeniu w Discordzie).
    /// Od 1.7.0 w folderze „ostatnie” (RecentFiles) – zostaje 5 ostatnich, także po ponownym uruchomieniu.
    /// </summary>
    public static string NewClipboardFile(string suffix, string ext = ".mp4", string baseName = "Nagranie", DateTime? when = null)
    {
        var dir = RecentFiles.NewEntryDir();
        return Path.Combine(dir, $"{baseName}_{when ?? DateTime.Now:yyyy-MM-dd_HH-mm-ss}{suffix}{ext}");
    }

    public static void DeleteSession(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    /// <summary>Sprząta stare pliki. Wywoływane przy starcie i po każdej konwersji.</summary>
    public static void Cleanup(string? keepFile = null)
    {
        var keepDir = keepFile != null ? Path.GetDirectoryName(keepFile) : null;
        CleanDir(ClipboardDir, ClipboardKeep, keepDir); // stary folder (do 1.6.5)
        RecentFiles.Prune();
        CleanDir(SessionsDir, TimeSpan.FromHours(24), null);
        Updater.CleanupDownloads(); // stare instalatory aktualizacji (~140 MB każdy)
    }

    private static void CleanDir(string root, TimeSpan maxAge, string? keepDir)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (keepDir != null && string.Equals(Path.GetFullPath(dir), Path.GetFullPath(keepDir), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (DateTime.Now - Directory.GetLastWriteTime(dir) > maxAge)
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            }
        }
        catch { }
    }
}
