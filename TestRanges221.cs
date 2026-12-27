#if DEBUG
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// --test-zakresy221 "folder" – 2.2.1: wyjątek „min cannot be greater than max” przy przesuwaniu uchwytu przycinania.
/// Najpierw dokładne liczby z błędu (stara formuła musi rzucić), potem setki tysięcy losowych przypadków na czystych funkcjach
/// i tysiące prawdziwych przesunięć uchwytów, wycięć i rysunków na brzegach w edytorze (okno poza ekranem, bez dźwięku).
/// </summary>
public partial class App
{
    private bool RunRanges221TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-zakresy221", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < e.Args.Length) { _ = Ranges221TestAsync(e.Args[i + 1]); return true; }
        int u = Array.FindIndex(e.Args, a => a.Equals("--test-ustawienia176", StringComparison.OrdinalIgnoreCase));
        if (u >= 0 && u + 2 < e.Args.Length) { Settings176Test(e.Args[u + 1], e.Args[u + 2]); return true; }
        return false;
    }

    /// <summary>--test-ustawienia176 "folder" "settings.json z 1.7.6" – kopia pliku do testowego folderu danych, wczytanie przez 2.2.1,
    /// każda stara wartość musi zostać ta sama, także po zapisie.</summary>
    private void Settings176Test(string dir, string oldFile)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-ustawienia176.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        try
        {
            File.Copy(oldFile, AppSettings.FilePath, true);
            L("     plik testowy: " + AppSettings.FilePath);
            var old = System.Text.Json.JsonDocument.Parse(File.ReadAllText(oldFile)).RootElement;
            var loaded = AppSettings.Load();
            var now = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(loaded)).RootElement;
            var diff = new List<string>();
            foreach (var pr in old.EnumerateObject())
            {
                if (!now.TryGetProperty(pr.Name, out var v)) { diff.Add(pr.Name + " (brak)"); continue; }
                if (v.GetRawText() != pr.Value.GetRawText()) diff.Add($"{pr.Name}: {pr.Value.GetRawText()} → {v.GetRawText()}");
            }
            Check(diff.Count == 0, $"ustawienia 1.7.6 wczytane bez zmian ({old.EnumerateObject().Count()} wartości)" + (diff.Count > 0 ? ": " + string.Join("; ", diff) : ""));
            loaded.Save();
            var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppSettings.FilePath)).RootElement;
            int same = old.EnumerateObject().Count(pr => saved.TryGetProperty(pr.Name, out var v) && v.GetRawText() == pr.Value.GetRawText());
            Check(same == old.EnumerateObject().Count(), $"po zapisie przez 2.2.1 stare wartości zostają ({same}/{old.EnumerateObject().Count()})");
            var fresh = new AppSettings();
            Check(loaded.HideNotificationsWhileRecording == fresh.HideNotificationsWhileRecording, $"nowe opcje mają wartości domyślne (ukrywanie powiadomień: {loaded.HideNotificationsWhileRecording})");
            File.Delete(AppSettings.FilePath);
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        L($"WYNIK: {ok} OK, {bad} błędów");
        Shutdown(bad == 0 ? 0 : 1);
    }

    private async Task Ranges221TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-zakresy221.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        const double eps = 1e-9;
        try
        {
            // ---------- 1) dokładne liczby z błędu ----------
            double rs0 = 0.03566799363057325, re0 = 29.9;
            bool oldThrew = false;
            try { EditorWindow.OldFit(0, 29.9, rs0, re0); } catch (ArgumentException ex) { oldThrew = true; L("     stara formuła: " + ex.Message); }
            Check(oldThrew, "2.2.0: rysunek 0–29,9 s, uchwyt na 0,03566799363057325 → wyjątek jak u użytkownika (odtworzony)");
            var (s0, e0) = Ranges.FitToRange(0, 29.9, rs0, re0);
            Check(s0 >= rs0 - eps && e0 <= re0 + eps && e0 > s0, $"2.2.1: te same liczby → {s0:R} – {e0:R}, bez wyjątku");

            // ---------- 2) losowo: czyste funkcje ----------
            var rnd = new Random(221);
            double Pick(double dur, double rs, double re)
            {
                switch (rnd.Next(10))
                {
                    case 0: return 0;
                    case 1: return dur;
                    case 2: return rs;
                    case 3: return re;
                    case 4: return rs + rnd.NextDouble() * 1e-12;
                    case 5: return re - rnd.NextDouble() * 1e-12;
                    case 6: return Math.Floor(rnd.NextDouble() * dur * 30) / 30;
                    case 7: return rs + 0.2 * rnd.NextDouble();
                    default: return rnd.NextDouble() * dur;
                }
            }
            int oldThrows = 0, newThrows = 0, viol = 0, moved = 0, n = 300_000;
            string? firstViol = null;
            for (int k = 0; k < n; k++)
            {
                double dur = rnd.Next(4) switch { 0 => 0.05 + rnd.NextDouble() * 0.4, 1 => 29.9, 2 => rnd.Next(1, 3600) / 30.0, _ => rnd.NextDouble() * 600 };
                // uchwyty jak z myszy: suma wielu drobnych przesunięć (stąd zaokrąglenia)
                double rs = 0, re = dur;
                int steps = rnd.Next(1, 12);
                for (int q = 0; q < steps; q++) rs = Math.Clamp(rs + (rnd.NextDouble() - 0.3) * dur / 7, 0, Math.Max(0, re - 0.3));
                if (rnd.Next(3) == 0) for (int q = 0; q < steps; q++) re = Math.Clamp(re - rnd.NextDouble() * dur / 9, Math.Min(dur, rs + 0.3), dur);
                if (rnd.Next(5) == 0) rs = Pick(dur, rs, re);
                if (rs > re) rs = re;
                double a = Pick(dur, rs, re), b = rnd.Next(4) == 0 ? dur : Pick(dur, rs, re);
                if (b < a) (a, b) = (b, a);
                try { EditorWindow.OldFit(a, b, rs, re); } catch (ArgumentException) { oldThrows++; }
                try
                {
                    var (s, e) = Ranges.FitToRange(a, b, rs, re);
                    bool inside = a >= rs && b <= re && b - a >= 0.2;
                    bool okk = s >= rs - eps && e <= re + eps && s <= e + eps && e - s >= Math.Min(0.2, re - rs) - eps && (!inside || (Math.Abs(s - a) < eps && Math.Abs(e - b) < eps));
                    if (Math.Abs(s - a) > 1e-4 || Math.Abs(e - b) > 1e-4) moved++;
                    if (!okk) { viol++; firstViol ??= $"rysunek {a:R}–{b:R}, zakres {rs:R}–{re:R} → {s:R}–{e:R}"; }
                }
                catch (Exception) { newThrows++; }
            }
            L($"     {n} losowych przypadków (rysunek × przycięcie, brzegi, okruchy 1e-12, krótkie filmy): stara formuła rzuciła {oldThrows}×, nowa {newThrows}×, przesunięte {moved}");
            Check(oldThrows > 0, "losowe przypadki odtwarzają błąd 2.2.0");
            Check(newThrows == 0, "2.2.1: żadnego wyjątku");
            Check(viol == 0, "2.2.1: zawsze w zakresie, najkrótszy 0,2 s (albo cały zakres), rysunek w środku bez zmian" + (firstViol != null ? $" – np. {firstViol}" : ""));

            // ClampLow / ClampHigh i wycięcia
            int hv = 0, ct = 0;
            for (int k = 0; k < 200_000; k++)
            {
                double lo = (rnd.NextDouble() - 0.5) * 100, hi = lo + (rnd.NextDouble() - 0.3) * 10 + (rnd.Next(4) == 0 ? -1e-14 : 0), v = (rnd.NextDouble() - 0.5) * 200;
                double x1 = Ranges.ClampLow(v, lo, hi), x2 = Ranges.ClampHigh(v, lo, hi);
                if (hi >= lo ? (x1 < lo || x1 > hi || x1 != x2 || x1 != Math.Clamp(v, lo, hi)) : (x1 != lo || x2 != hi)) hv++;
                double dur = rnd.NextDouble() * 100 + 0.01;
                var cuts = Enumerable.Range(0, rnd.Next(6)).Select(_ => { double a = Pick(dur, 0, dur), b = Pick(dur, 0, dur); return new TimeRange(Math.Min(a, b), Math.Max(a, b)); }).ToList();
                try
                {
                    double lo2 = Pick(dur, 0, dur), hi2 = Pick(dur, lo2, dur);
                    if (hi2 < lo2) (lo2, hi2) = (hi2, lo2);
                    var loc = Cuts.Local(cuts, lo2, hi2);
                    double rem = Cuts.Removed(loc);
                    if (rem < -eps || rem > hi2 - lo2 + eps || loc.Any(c => c.Start < -eps || c.End > hi2 - lo2 + eps || c.End < c.Start)) ct++;
                }
                catch { ct++; }
            }
            Check(hv == 0, "ClampLow / ClampHigh: jak Math.Clamp, a przy pustym zakresie bez wyjątku (200 000 przypadków)");
            Check(ct == 0, "wycięcia (scalanie, przycięty zakres): bez wyjątku i w zakresie (200 000 przypadków)");

            // ---------- 3) prawdziwy edytor: uchwyty, wycięcia i rysunki na brzegach ----------
            var src = Path.Combine(dir, "29_9s.mp4");
            if (!File.Exists(src))
                await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=29.9", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "30", src);
            async Task<EditorWindow> Open()
            {
                var settings = AppSettings.Load(); settings.ConvertImmediately = false;
                var session = TempFiles.NewSession();
                var copy = Path.Combine(session, "nagranie.mp4"); File.Copy(src, copy, true);
                var ed = new EditorWindow(copy, session, settings) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1100, Height = 800 };
                ed.Show();
                await ed.TestWaitMediaReadyAsync(System.Diagnostics.Stopwatch.StartNew(), 8000);
                ed.TestSetVolume(0);
                return ed;
            }
            async Task<(int Throws, int Viol, string? First, int Ops)> Fuzz(EditorWindow ed, int ops, int seed)
            {
                var r = new Random(seed);
                int th = 0, vi = 0; string? first = null;
                double dur = ed.TestTrim.E; // na starcie zakres = cały film
                for (int k = 0; k < ops; k++)
                {
                    int op = -1;
                    try
                    {
                        var (ts, te) = ed.TestTrim;
                        op = r.Next(9);
                        switch (op)
                        {
                            case 0: ed.TestClearAnnotations(); ed.TestAddSpan(0, dur); break;              // rysunek na cały film (jak u użytkownika)
                            case 1: ed.TestAddSpan(ts, te); break;                                         // dokładnie na zakres
                            case 2: { double a = r.NextDouble() * dur; ed.TestAddSpan(a, Math.Min(dur, a + r.NextDouble() * 3)); break; }
                            case 3: ed.TestSetTrim(r.Next(3) == 0 ? 0.03566799363057325 : r.NextDouble() * dur, dur); break;
                            case 4: ed.TestDragTrimStart(r.Next(4) == 0 ? te : r.NextDouble() * dur); break;
                            case 5: ed.TestDragTrimEnd(r.Next(4) == 0 ? ts : r.NextDouble() * dur); break;
                            case 6: { ed.TestSeek(r.NextDouble() * dur); ed.TestMarkCut(); ed.TestSeek(r.Next(3) == 0 ? te : r.NextDouble() * dur); ed.TestMarkCut(); break; }
                            case 7: ed.TestSetTrim(0, dur); break;
                            default: ed.TestDragTrimStart(ts + (r.NextDouble() - 0.5) * 1e-3); break;   // drobne ruchy przy brzegu
                        }
                    }
                    catch (ArgumentException ex) { th++; first ??= ex.Message; }
                    var (s2, e2) = ed.TestTrim;
                    // rysunki dopasowuje zmiana przycięcia (dodane przez test hakiem mogą leżeć poza nim do następnej zmiany)
                    if (op is 3 or 4 or 5 or 7 or 8)
                    foreach (var (a, b) in ed.TestAnnTimes)
                        if (a < s2 - 1.01e-4 || b > e2 + 1.01e-4 || b < a) // edytor poprawia dopiero od 0,1 ms { vi++; first ??= $"rysunek {a:R}–{b:R} poza zakresem {s2:R}–{e2:R}"; break; }
                    if (s2 < -eps || e2 > dur + eps || e2 - s2 < 0.3 - 1e-6) { vi++; first ??= $"przycięcie {s2:R}–{e2:R}"; }
                    if (k % 200 == 0) await Task.Delay(1);
                }
                return (th, vi, first, ops);
            }
            EditorWindow.TestOldClamp = true;
            var ed1 = await Open();
            ed1.TestAddSpan(0, 29.9);
            bool exact = false;
            try { ed1.TestSetTrim(0.03566799363057325, 29.9); } catch (ArgumentException) { exact = true; }
            var old = await Fuzz(ed1, 3000, 7);
            ed1.TestCloseQuietly();
            EditorWindow.TestOldClamp = false;
            L($"     edytor ze starą formułą: dokładne liczby → wyjątek {exact}; {old.Ops} losowych działań → wyjątków {old.Throws}");
            Check(exact && old.Throws > 0, "edytor 2.2.0: błąd odtworzony na prawdziwym uchwycie przycinania");
            var ed2 = await Open();
            ed2.TestAddSpan(0, 29.9);
            bool exact2 = false;
            try { ed2.TestSetTrim(0.03566799363057325, 29.9); } catch (ArgumentException) { exact2 = true; }
            Check(!exact2 && ed2.TestAnnTimes.All(t => t.S >= 0.03566799363057325 - 1e-12), $"edytor 2.2.1: te same liczby – bez wyjątku, rysunek od {ed2.TestAnnTimes[0].S:R}");
            int th2 = 0, vi2 = 0, ops2 = 0; string? f2 = null;
            for (int seed = 1; seed <= 4; seed++) { var res = await Fuzz(ed2, 3000, seed * 31); th2 += res.Throws; vi2 += res.Viol; ops2 += res.Ops; f2 ??= res.First; }
            L($"     edytor 2.2.1: {ops2} losowych działań (uchwyty, wycięcia, rysunki na brzegach) → wyjątków {th2}, poza zakresem {vi2}{(f2 != null ? " – " + f2 : "")}");
            Check(th2 == 0, "edytor 2.2.1: żadnego wyjątku");
            Check(vi2 == 0, "edytor 2.2.1: przycięcie i rysunki zawsze w zakresie");
            var req = ed2.TestBuildRequest();
            Check(req.TrimStart <= req.TrimEnd && req.TrimStart >= 0, $"zlecenie konwersji po wszystkim poprawne ({req.TrimStart:0.000}–{req.TrimEnd:0.000} s)");
            ed2.TestCloseQuietly();
            try { File.Delete(src); } catch { }
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            EditorWindow.TestOldClamp = false;
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }
}
#endif
