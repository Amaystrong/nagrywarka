#if DEBUG
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// --test-pamiec "folder" "film.mp4" – kolejne stany jak u użytkownika (zasobnik, edytor otwarty / zamknięty, po konwersji,
/// po kilku edytorach). Przy każdym stanie zapisuje „STAN nazwa” do stany.txt i czeka – zewnętrzny skrypt mierzy wtedy
/// prywatny zestaw roboczy (to, co pokazuje Menedżer zadań). Okna edytora poza ekranem i bez aktywowania (nie zabierają fokusu).
/// Ten sam plik kompiluje się w 1.6.5 i w 1.7.x – do porównania.
/// </summary>
public partial class App
{
    private bool RunMemoryTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-pamiec", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 2 >= e.Args.Length) return false;
        _ = MemoryTestAsync(e.Args[i + 1], e.Args[i + 2]);
        return true;
    }

    /// <summary>--test-wyglad "folder" "film.mp4": zrzuty edytora (karta GIF / WebP, przyciski) poza ekranem, bez fokusu i bez zapisu ustawień.</summary>
    private bool RunLookTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-wyglad", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 2 >= e.Args.Length) return false;
        _ = LookTestAsync(e.Args[i + 1], e.Args[i + 2]);
        return true;
    }

    private async Task LookTestAsync(string dir, string video)
    {
        Directory.CreateDirectory(dir);
        try
        {
            var settings = AppSettings.Load(); // kopia w pamięci – nic nie zapisujemy
            settings.Target = TargetPlatform.Gif;
            var session = TempFiles.NewSession();
            var copy = Path.Combine(session, "nagranie.mp4");
            File.Copy(video, copy, true);
            var ed = new EditorWindow(copy, session, settings)
            {
                ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000,
            };
            ed.Show();
            await Task.Delay(3500);
            ed.TestSnapshot(Path.Combine(dir, "edytor-gif.png"));
            settings.AnimationFormat = "webp";
            ed.TestRefreshCards();
            await Task.Delay(500);
            ed.TestSnapshot(Path.Combine(dir, "edytor-webp.png"));
            ed.Width = ed.MinWidth; ed.Height = ed.MinHeight;
            await Task.Delay(1200);
            ed.TestSnapshot(Path.Combine(dir, "edytor-min.png"));
            typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed, true);
            ed.Close();
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "blad.txt"), ex.ToString()); }
        _tray?.Dispose();
        Environment.Exit(0);
    }

    private async Task MemoryTestAsync(string dir, string video)
    {
        Directory.CreateDirectory(dir);
        var states = Path.Combine(dir, "stany.txt");
        File.WriteAllText(states, "");
        var weak = new List<WeakReference>();
        async Task State(string name, int waitMs = 9000)
        {
            File.AppendAllText(states, $"STAN {name}{Environment.NewLine}");
            await Task.Delay(waitMs);
        }
        try
        {
            await Task.Delay(20000); // jak po starcie: MemoryTrim po 15 s
            await State("zasobnik-po-starcie");

            async Task EditorCycle(bool measure)
            {
                var session = TempFiles.NewSession();
                var copy = Path.Combine(session, "nagranie.mp4");
                File.Copy(video, copy, true);
                var ed = new EditorWindow(copy, session, _main!.Settings)
                {
                    ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000,
                };
                ed.Show();
                await Task.Delay(4000);
                if (measure) await State("edytor-otwarty");
                // zamknięcie bez pytania „usunąć?” (nagranie testowe)
                typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed, true);
                weak.Add(new WeakReference(ed));
                ed.Close();
            }

            await EditorCycle(true);
            await Task.Delay(5000); // MemoryTrim po 3 s od zamknięcia edytora
            await State("po-zamknieciu-edytora");

            var outDir = TempFiles.NewSession();
            var s = _main!.Settings;
            var req = new ConvertRequest(video, Path.Combine(outDir, "wynik.mp4"), 0, Math.Min(20, await FFmpeg.GetDurationAsync(video)),
                TargetPlatform.Discord, VideoCodec.AV1, true, "auto", 0, 1.0, s.Window(TargetPlatform.Discord));
            await VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(), CancellationToken.None);
            MemoryTrim.Later(100);
            await Task.Delay(3000);
            await State("po-konwersji");
            TempFiles.DeleteSession(outDir);

            for (int k = 0; k < 5; k++) await EditorCycle(false);
            await Task.Delay(6000);
            await State("po-5-edytorach");

            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            File.AppendAllText(states, $"INFO edytory nadal w pamięci: {weak.Count(w => w.IsAlive)} z {weak.Count}{Environment.NewLine}");
            await State("po-gc", 5000);
        }
        catch (Exception ex) { File.AppendAllText(states, "BŁĄD " + ex + Environment.NewLine); }
        File.AppendAllText(states, "KONIEC" + Environment.NewLine);
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
