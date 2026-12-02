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

    private sealed record Release(Version Version, string Tag, string Notes, string AssetName, string AssetUrl, long AssetSize, string Digest);

    /// <summary>Instalator wolno pobrać tylko z wydań tego repozytorium.</summary>
    private static readonly string DownloadPrefix = $"https://github.com/{Repo}/releases/download/";

    /// <summary>Folder na pobrane instalatory – czyszczony przy starcie (instalator ma ~140 MB).</summary>
    public static string DownloadDir => Path.Combine(Path.GetTempPath(), "Nagrywarka-aktualizacja");

    public static void CleanupDownloads()
    {
        try { if (Directory.Exists(DownloadDir)) Directory.Delete(DownloadDir, true); } catch { }
    }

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
                if (manual) await Show($"Nie udało się sprawdzić aktualizacji.\n\n{ex.Message}", DialogKind.Warning);
                return;
            }

            if (rel == null)
            {
                if (manual) await Show("Nie znaleziono żadnego wydania na GitHubie.", DialogKind.Info);
                return;
            }
            if (rel.Version <= Current)
            {
                if (manual) await Show($"Masz najnowszą wersję ({Current}).", DialogKind.Success);
                return;
            }
            if (!manual && settings.SkippedVersion == rel.Tag) return;

            // Nie przerywamy nagrywania ani otwartego edytora – automatyczne sprawdzenie spróbuje później.
            var main = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
            bool busy = (main?.IsBusy ?? false) || Application.Current.Windows.OfType<EditorWindow>().Any();
            if (busy && !manual) return;
            if (busy)
            {
                await Show("Najpierw dokończ nagranie i zamknij okno edytora, potem zaktualizuj.", DialogKind.Info);
                return;
            }

            var notes = rel.Notes.Trim();
            if (notes.Length > 700) notes = notes[..700] + "…";
            var answer = await Ask(
                $"Jest nowa wersja Nagrywarki: {rel.Version} (masz {Current}).\n\n" +
                (notes.Length > 0 ? notes + "\n\n" : "") +
                "Zaktualizować teraz? Program zamknie się na chwilę i sam uruchomi ponownie.");
            if (answer == null) return; // zamknięte X – zapytamy przy następnym sprawdzeniu
            if (answer == false)
            {
                settings.SkippedVersion = rel.Tag;
                settings.Save();
                return;
            }

            string file;
            var dlg = DarkDialog.Progress(DarkDialog.ActiveOwner(), $"Pobieranie Nagrywarki {rel.Version}…", "Nagrywarka – aktualizacja");
            using var cts = new CancellationTokenSource();
            dlg.Finished += r => { if (r == false || r == null) cts.Cancel(); };
            try
            {
                file = await DownloadAsync(rel, new Progress<double>(p =>
                {
                    dlg.SetProgress(p);
                    dlg.SetMessage($"Pobieranie Nagrywarki {rel.Version}…  {p:0}%");
                }), cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                CleanupDownloads(); // anulowane przez użytkownika – okienko już zamknięte
                return;
            }
            catch (Exception ex)
            {
                // także przekroczony czas (TaskCanceledException z HttpClient) i zła suma kontrolna
                dlg.Close();
                CleanupDownloads();
                var msg = ex is OperationCanceledException ? "Przekroczono czas pobierania – sprawdź połączenie z internetem." : ex.Message;
                await Show($"Nie udało się pobrać aktualizacji.\n\n{msg}", DialogKind.Warning);
                return;
            }
            dlg.SetMessage("Instalowanie – program za chwilę uruchomi się ponownie…");

            try
            {
                Process.Start(new ProcessStartInfo(file, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                // np. anulowane okno SmartScreen / UAC
                dlg.Close();
                await Show($"Nie uruchomiono instalatora.\n\n{ex.Message}", DialogKind.Warning);
                return;
            }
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
        using var http = NewClient(TimeSpan.FromSeconds(10));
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
            if (!url.StartsWith(DownloadPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
            return new Release(ver, tag, notes, name, url, a.GetProperty("size").GetInt64(), digest);
        }
        return null;
    }

    private static async Task<string> DownloadAsync(Release rel, IProgress<double> progress, CancellationToken ct)
    {
        CleanupDownloads(); // stare instalatory
        var dir = DownloadDir;
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, Path.GetFileName(rel.AssetName));
        using var http = NewClient(TimeSpan.FromMinutes(15));
        using (var resp = await http.GetAsync(rel.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? rel.AssetSize;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            await using var fs = File.Create(file);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) progress.Report(done * 100.0 / total);
            }
        }
        var len = new FileInfo(file).Length;
        if (rel.AssetSize > 0 && len != rel.AssetSize)
            throw new InvalidOperationException($"Pobrany plik ma zły rozmiar ({len} zamiast {rel.AssetSize} bajtów).");
        VerifyDigest(file, rel.Digest);
        return file;
    }

    /// <summary>
    /// Sprawdza SHA-256 pobranego instalatora z polem „digest” z API GitHuba („sha256:…”).
    /// Brak sumy albo niezgodność = wyjątek – taki plik jest usuwany i nigdy nie jest uruchamiany.
    /// </summary>
    internal static void VerifyDigest(string file, string digest)
    {
        const string prefix = "sha256:";
        if (string.IsNullOrWhiteSpace(digest) || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(file);
            throw new InvalidOperationException("GitHub nie podał sumy kontrolnej instalatora, więc nie da się sprawdzić, czy plik jest prawdziwy.\n" +
                $"Pobierz aktualizację ręcznie: https://github.com/{Repo}/releases");
        }
        string actual;
        using (var fs = File.OpenRead(file))
            actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
        if (!actual.Equals(digest[prefix.Length..].Trim(), StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(file);
            throw new InvalidOperationException("Suma kontrolna pobranego instalatora się nie zgadza – plik usunięto i nie uruchomiono go.");
        }
    }

    private static void TryDelete(string f) { try { File.Delete(f); } catch { } }

    // Ciemne okienka programu, niemodalne (await) – UI nigdy nie jest zablokowane.
    // Wcześniej był tu MessageBox z MessageBoxOptions.DefaultDesktopOnly: taki komunikat wyświetla system
    // (MB_SERVICE_NOTIFICATION), a wątek okna czeka na niego BEZ obsługi wiadomości – stąd „(brak odpowiedzi)”.
    private static Task<bool?> Show(string text, DialogKind kind) =>
        DarkDialog.ShowAsync(DarkDialog.ActiveOwner(), text, "Nagrywarka – aktualizacje", kind);

    private static Task<bool?> Ask(string text) =>
        DarkDialog.ShowAsync(DarkDialog.ActiveOwner(), text, "Nagrywarka – aktualizacja", DialogKind.Question,
            primary: "Zaktualizuj", secondary: "Nie, pomiń tę wersję");
}