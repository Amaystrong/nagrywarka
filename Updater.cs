using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// Aktualizacje z GitHub Releases: sprawdza najnowsze wydanie, pobiera instalator (NagrywarkaSetup-X.Y.Z.exe)
/// i uruchamia go w trybie /SILENT – instalator zamyka program, podmienia pliki i uruchamia go ponownie.
/// Repozytorium musi być publiczne, inaczej GitHub zwraca 404 i sprawdzanie po cichu nic nie robi.
/// </summary>
public static class Updater
{
    public const string Repo = "Amaystrong/nagrywarka";
    private static bool _busy;

    public static Version Current =>
        Assembly.GetEntryAssembly()?.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    private sealed record Release(Version Version, string Tag, string Notes, string AssetName, string AssetUrl, long AssetSize);

    /// <param name="manual">true = kliknięte „Sprawdź aktualizacje” – pokazuje też „masz najnowszą” i błędy.</param>
    public static async Task CheckAsync(AppSettings settings, bool manual)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            Release? rel;
            try
            {
                rel = await GetLatestAsync();
            }
            catch (Exception ex)
            {
                if (manual) Show($"Nie udało się sprawdzić aktualizacji.\n\n{ex.Message}", MessageBoxImage.Warning);
                return;
            }

            if (rel == null)
            {
                if (manual) Show("Nie znaleziono żadnego wydania na GitHubie (albo repozytorium jest prywatne).", MessageBoxImage.Information);
                return;
            }
            if (rel.Version <= Current)
            {
                if (manual) Show($"Masz najnowszą wersję ({Current}).", MessageBoxImage.Information);
                return;
            }
            if (!manual && settings.SkippedVersion == rel.Tag) return;

            // Nie przerywamy nagrywania ani otwartego edytora – automatyczne sprawdzenie spróbuje później.
            var main = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
            bool busy = (main?.IsBusy ?? false) || Application.Current.Windows.OfType<EditorWindow>().Any();
            if (busy && !manual) return;
            if (busy)
            {
                Show("Najpierw dokończ nagranie i zamknij okno edytora, potem zaktualizuj.", MessageBoxImage.Information);
                return;
            }

            var notes = rel.Notes.Trim();
            if (notes.Length > 700) notes = notes[..700] + "…";
            var answer = Ask(
                $"Jest nowa wersja Nagrywarki: {rel.Version} (masz {Current}).\n\n" +
                (notes.Length > 0 ? notes + "\n\n" : "") +
                "Zaktualizować teraz? Program zamknie się na chwilę i sam uruchomi ponownie.\n" +
                "(„Nie” = nie przypominaj o tej wersji)");
            if (!answer)
            {
                settings.SkippedVersion = rel.Tag;
                settings.Save();
                return;
            }

            (Application.Current as App)?.ShowTrayHint($"Pobieranie aktualizacji {rel.Version}…");
            string file;
            try
            {
                file = await DownloadAsync(rel);
            }
            catch (Exception ex)
            {
                Show($"Nie udało się pobrać aktualizacji.\n\n{ex.Message}", MessageBoxImage.Warning);
                return;
            }

            Process.Start(new ProcessStartInfo(file, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS") { UseShellExecute = true });
            (Application.Current as App)?.ExitApp();
        }
        finally
        {
            _busy = false;
        }
    }

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Nagrywarka-Updater/{Current}");
        return http;
    }

    private static async Task<Release?> GetLatestAsync()
    {
        using var http = NewClient(TimeSpan.FromSeconds(15));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest");
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var ver)) return null;
        ver = new Version(ver.Major, ver.Minor, Math.Max(0, ver.Build));
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";

        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !name.Contains("Setup", StringComparison.OrdinalIgnoreCase)) continue;
            var url = a.GetProperty("browser_download_url").GetString() ?? "";
            if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) continue;
            return new Release(ver, tag, notes, name, url, a.GetProperty("size").GetInt64());
        }
        return null;
    }

    private static async Task<string> DownloadAsync(Release rel)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Nagrywarka-aktualizacja");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, Path.GetFileName(rel.AssetName));
        using var http = NewClient(TimeSpan.FromMinutes(15));
        using (var stream = await http.GetStreamAsync(rel.AssetUrl))
        using (var fs = File.Create(file))
            await stream.CopyToAsync(fs);
        var len = new FileInfo(file).Length;
        if (rel.AssetSize > 0 && len != rel.AssetSize)
            throw new InvalidOperationException($"Pobrany plik ma zły rozmiar ({len} zamiast {rel.AssetSize} bajtów).");
        return file;
    }

    private static void Show(string text, MessageBoxImage icon) =>
        MessageBox.Show(text, "Nagrywarka – aktualizacje", MessageBoxButton.OK, icon, MessageBoxResult.OK, MessageBoxOptions.DefaultDesktopOnly);

    private static bool Ask(string text) =>
        MessageBox.Show(text, "Nagrywarka – aktualizacja", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.Yes, MessageBoxOptions.DefaultDesktopOnly) == MessageBoxResult.Yes;
}
