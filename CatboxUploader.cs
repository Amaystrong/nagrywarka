using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// Udostępnianie linkiem przez catbox.moe (bez konta, do 200 MB). Wysyła tylko po kliknięciu użytkownika.
/// Pliki anonimowe są publiczne (każdy z linkiem może je obejrzeć) i nie da się ich usunąć – stąd ostrzeżenie przed pierwszym razem.
/// API: POST https://catbox.moe/user/api.php, reqtype=fileupload, fileToUpload=plik → odpowiedź to adres pliku.
/// Zasady Catbox (12.2026): niedozwolone .exe/.scr/.cpl/.doc*/.jar, GIF maks. 20 MB.
/// </summary>
public static class CatboxUploader
{
    public const long MaxBytes = 200L * 1024 * 1024;
    public const long MaxGifBytes = 20L * 1024 * 1024;
    /// <summary>Adres API; w testach zastępowany lokalnym serwerem (NAGRYWARKA_CATBOX_URL, tylko Debug).</summary>
    public static string ApiUrl
    {
        get
        {
#if DEBUG
            if (Environment.GetEnvironmentVariable("NAGRYWARKA_CATBOX_URL") is { Length: > 0 } u) return u;
#endif
            return "https://catbox.moe/user/api.php";
        }
    }

    /// <summary>Do log.txt: typ, rozmiar i wymiary wysłanego pliku (bez nazwy i ścieżki).</summary>
    private static async Task<string> DescribeAsync(string file)
    {
        string ext = Path.GetExtension(file).TrimStart('.').ToUpperInvariant();
        string size = File.Exists(file) ? $"{new FileInfo(file).Length / 1e6:0.00} MB" : "?";
        string dim = "";
        try { if (await FFmpeg.GetVideoSizeAsync(file) is { } d) dim = $", {d.W}×{d.H}"; } catch { }
        return $"{ext} {size}{dim}";
    }

    /// <summary>Sprawdza, czy plik można wysłać. null = można, inaczej komunikat po polsku.</summary>
    public static string? CheckFile(string file)
    {
        if (!File.Exists(file)) return "Plik już nie istnieje.";
        long len = new FileInfo(file).Length;
        if (len == 0) return "Plik jest pusty.";
        if (len > MaxBytes)
            return $"Plik ma {len / 1048576.0:0} MB, a Catbox przyjmuje najwyżej 200 MB.\nPrzytnij nagranie albo wybierz kartę Discord / Messenger, żeby było mniejsze.";
        if (Path.GetExtension(file).Equals(".gif", StringComparison.OrdinalIgnoreCase) && len > MaxGifBytes)
            return "Catbox przyjmuje GIF-y najwyżej do 20 MB. Wybierz WebP albo krótszy fragment.";
        return null;
    }

    /// <summary>Wysyła plik i zwraca link. Nazwa w wysyłce jest losowa (bez nazwy użytkownika / nazwy pliku z dysku).</summary>
    public static async Task<string> UploadAsync(string file, IProgress<double>? progress, CancellationToken ct)
    {
        if (CheckFile(file) is { } problem) throw new InvalidOperationException(problem);
        var url = ApiUrl;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
#if DEBUG
            && !url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
#endif
           ) throw new InvalidOperationException("Wysyłanie tylko przez HTTPS.");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; uploader/1.0)"); // ogólny, bez danych użytkownika
        var name = Guid.NewGuid().ToString("N")[..10] + Path.GetExtension(file).ToLowerInvariant();
        await using var fs = File.OpenRead(file);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("fileupload"), "reqtype");
        var body = new ProgressStreamContent(fs, progress);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(body, "fileToUpload", name);
        HttpResponseMessage resp;
        try { resp = await http.PostAsync(url, form, ct); }
        catch (HttpRequestException ex) { throw new InvalidOperationException("Brak połączenia z catbox.moe – sprawdź internet i spróbuj ponownie.\n" + ex.Message); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("Catbox nie odpowiada (przekroczony czas). Spróbuj później."); }
        using (resp)
        {
            var text = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            if (resp.StatusCode == HttpStatusCode.PreconditionFailed || resp.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                throw new InvalidOperationException("Catbox odrzucił plik (za duży albo niedozwolony typ).");
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Catbox zwrócił błąd {(int)resp.StatusCode}. Spróbuj później.\n{Short(text)}");
            if (!Uri.TryCreate(text, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps
#if DEBUG
                && link.Scheme != Uri.UriSchemeHttp
#endif
               )
                throw new InvalidOperationException("Catbox zwrócił nieoczekiwaną odpowiedź:\n" + Short(text));
            return link.ToString();
        }
    }

    private static string Short(string s) => s.Length > 200 ? s[..200] + "…" : s;

    /// <summary>
    /// Pełne działanie z interfejsu: ostrzeżenie przed pierwszym razem, sprawdzenie plików, okienko postępu z „Anuluj”,
    /// wysyłka (części po kolei), linki do schowka. Zwraca linki albo null (anulowano / błąd – komunikat już pokazany).
    /// </summary>
    public static async Task<List<string>?> ShareAsync(IReadOnlyList<string> files, AppSettings settings, Window? owner)
    {
#if DEBUG
        if (App.TestDryRun is { } dry) { dry.Add("udostepnij"); return null; }
#endif

        if (!settings.CatboxAccepted)
        {
            var ok = await DarkDialog.ShowAsync(owner,
                "Plik trafi na catbox.moe i dostaniesz link do schowka.\n\n" +
                "• Każdy, kto ma link, może obejrzeć nagranie.\n" +
                "• Bez konta pliku nie da się później usunąć (Catbox kasuje go dopiero po 2 latach bez wyświetleń).\n\n" +
                "Wysyłaj tylko to, co może być publiczne.",
                "Udostępnij linkiem", DialogKind.Question, primary: "Rozumiem, wyślij", secondary: "Anuluj");
            if (ok != true) return null;
            settings.CatboxAccepted = true;
            settings.Save();
        }
        foreach (var f in files)
            if (CheckFile(f) is { } problem)
            {
                await DarkDialog.ShowAsync(owner, problem, "Udostępnij linkiem", DialogKind.Warning);
                return null;
            }

        var dlg = DarkDialog.Progress(owner, "Wysyłanie na catbox.moe…", "Udostępnij linkiem");
        using var cts = new CancellationTokenSource();
        dlg.Finished += r => { if (r == false || r == null) cts.Cancel(); };
        var links = new List<string>();
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                int n = i;
                var prefix = files.Count > 1 ? $"Część {n + 1}/{files.Count}: " : "";
                var p = new Progress<double>(v =>
                {
                    double all = (n * 100 + v) / files.Count;
                    dlg.SetProgress(all);
                    dlg.SetMessage($"{prefix}wysyłanie na catbox.moe… {v:0}%");
                });
                links.Add(await UploadAsync(files[i], p, cts.Token));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return null; // anulowane – okienko zamknął użytkownik
        }
        catch (Exception ex)
        {
            dlg.Close();
            Log.Write("catbox: " + ex.Message);
            await DarkDialog.ShowAsync(owner, "Nie udało się udostępnić nagrania.\n\n" + ex.Message, "Udostępnij linkiem", DialogKind.Warning);
            return null;
        }
        dlg.Close();
        var textLinks = string.Join(Environment.NewLine, links);
        for (int attempt = 0; ; attempt++)
        {
            if (App.NoClipboard) { Log.Write("test: schowek pominięty (linki)"); break; }
            try { Clipboard.SetText(textLinks); break; }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 10) { await Task.Delay(50); }
        }
        // 1.7.7: Discord nie pokazuje podglądu GIF-a / WebP z linku do Catboxa – krótka podpowiedź w tym samym dymku
        bool anim = files.Any(f => Path.GetExtension(f).ToLowerInvariant() is ".gif" or ".webp");
        Toast.Show(owner, true, links.Count == 1 ? "Link skopiowany" : $"{links.Count} linki skopiowane",
            anim ? "Discord może nie pokazać podglądu GIF-a z linku – żeby odtwarzał się sam, wklej go jako plik." : links[0]);
        foreach (var f in files) Log.Write($"catbox: wysłano {await DescribeAsync(f)}");
        return links;
    }

    /// <summary>Treść wysyłki z raportem postępu (0–100).</summary>
    private sealed class ProgressStreamContent : HttpContent
    {
        private readonly Stream _src;
        private readonly IProgress<double>? _progress;
        public ProgressStreamContent(Stream src, IProgress<double>? progress) { _src = src; _progress = progress; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var buf = new byte[81920];
            long done = 0, total = _src.Length;
            int read;
            while ((read = await _src.ReadAsync(buf)) > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, read));
                done += read;
                _progress?.Report(total > 0 ? done * 100.0 / total : 0);
            }
        }

        protected override bool TryComputeLength(out long length) { length = _src.Length; return true; }
    }
}
