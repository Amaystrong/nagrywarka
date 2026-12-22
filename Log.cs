namespace Nagrywarka;

/// <summary>
/// Prosty dziennik diagnostyczny: %APPDATA%\Nagrywarka\log.txt (zdarzenia rysowania, wyjątki).
/// Gdy plik przekroczy 1 MB, zaczyna się od nowa. Błędy zapisu są ignorowane.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    public static string FilePath => App.TestDataRoot is { } t ? Path.Combine(t, "log.txt") : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nagrywarka", "log.txt");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 1_000_000) fi.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Updater.Current}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
