#if DEBUG
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// --test-klik "folder" "film.mp4": kliknięcia nowych przycisków 1.7.x tak, jak trasuje je WPF dla prawdziwej myszy:
/// trafienie (hit test) w środek elementu → PreviewMouseDown/MouseDown na trafionym elemencie → PreviewMouseUp/MouseUp
/// na elemencie, który przejął mysz (Mouse.Captured), a gdy nikt – na trafionym. Bez ruszania kursora; okna poza ekranem,
/// bez aktywowania. Akcje ze skutkami poza programem (schowek, wysyłka, okna dialogowe) w trybie „na sucho”.
/// </summary>
public partial class App
{
    /// <summary>Do testów: przyciski z efektami zewnętrznymi tylko zapisują, że zadziałały.</summary>
    internal static List<string>? TestDryRun;

    private bool RunClickTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-klik", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 2 >= e.Args.Length) return false;
        _ = ClickTestAsync(e.Args[i + 1], e.Args[i + 2]);
        return true;
    }

    /// <summary>
    /// Kliknięcie tak, jak trasuje je WPF dla prawdziwej myszy. Trafienie (hit test) w środek elementu, PreviewMouseDown/MouseDown
    /// na trafionym elemencie, a potem: jeśli trafiony element albo jego przodek to przycisk (ButtonBase), to ON przejmuje mysz
    /// i dostaje puszczenie – kliknięcie trafia do niego (wywołujemy go przez automatyzację, bo w nieaktywnym oknie poza ekranem
    /// przejęcie myszy się nie udaje). Inaczej puszczenie trafia do trafionego elementu. Tak wychodzi błąd z 1.7.3–1.7.4:
    /// przełącznik WebP leżał wewnątrz karty-przycisku, więc puszczenie dostawała karta, a nie przełącznik.
    /// </summary>
    internal static string RoutedClick(FrameworkElement target)
    {
        var win = Window.GetWindow(target)!;
        var root = (UIElement)win.Content;
        var center = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), root);
        DependencyObject? hit = root.InputHitTest(center) as DependencyObject;
        while (hit != null && hit is not UIElement) hit = VisualTreeHelper.GetParent(hit);
        if (hit is not UIElement hitEl) return "nic nie trafione";
        int ts = Environment.TickCount;
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, ts, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent, Source = hitEl };
        hitEl.RaiseEvent(down);
        string Name(DependencyObject el) => (el as FrameworkElement)?.Name is { Length: > 0 } n ? n : el.GetType().Name;
        if (down.Handled) return $"trafiony {Name(hitEl)}, wciśnięcie obsłużone wcześniej (PreviewMouseDown)";
        hitEl.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, ts, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent, Source = hitEl });
        // kto przejąłby mysz: najbliższy przycisk w górę drzewa
        DependencyObject? d = hitEl;
        while (d != null && d is not ButtonBase) d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d);
        if (d is ButtonBase capturer)
        {
            // puszczenie na przycisku, który przejął mysz = jego OnClick (to samo, co robi ButtonBase przy prawdziwym puszczeniu)
            if (capturer.IsEnabled)
                typeof(ButtonBase).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(capturer, null);
            return $"trafiony {Name(hitEl)}, mysz przejmuje {Name(capturer)}{(capturer.IsEnabled ? "" : " (wyłączony)")}";
        }
        hitEl.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, ts, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseUpEvent, Source = hitEl });
        hitEl.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, ts, MouseButton.Left) { RoutedEvent = Mouse.MouseUpEvent, Source = hitEl });
        return $"trafiony {Name(hitEl)}, puszczenie na nim";
    }

    private async Task ClickTestAsync(string dir, string video)
    {
        var L = TestLog(dir, "test-klik.txt");
        TestDryRun = new List<string>();
        try
        {
            var settingsFile = AppSettings.FilePath;
            var backup = File.Exists(settingsFile) ? File.ReadAllText(settingsFile) : null;
            var settings = AppSettings.Load();
            settings.Target = TargetPlatform.Gif;
            settings.AnimationFormat = "gif";
            var session = TempFiles.NewSession();
            var copy = Path.Combine(session, "nagranie.mp4");
            File.Copy(video, copy, true);
            var ed = new EditorWindow(copy, session, settings)
            {
                ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000,
            };
            ed.Show();
            await Task.Delay(3500);

            var webp = (FrameworkElement)ed.FindName("AnimWebpButton");
            var gif = (FrameworkElement)ed.FindName("AnimGifButton");
            L($"WebP: {RoutedClick(webp)} → ustawienie „{settings.AnimationFormat}” {(settings.AnimationFormat == "webp" ? "OK" : "ŹLE")}, podświetlony WebP: {ed.TestAnimHighlighted("webp")}");
            L($"GIF: {RoutedClick(gif)} → ustawienie „{settings.AnimationFormat}” {(settings.AnimationFormat == "gif" ? "OK" : "ŹLE")}, podświetlony GIF: {ed.TestAnimHighlighted("gif")}");
            RoutedClick(webp);
            // wybór innej karty i powrót – format zostaje
            var discord = (FrameworkElement)ed.FindName("DiscordCard");
            var gifCard = (FrameworkElement)ed.FindName("GifCard");
            RoutedClick(discord); await Task.Delay(200);
            RoutedClick(gifCard); await Task.Delay(200);
            L($"po zmianie karty i powrocie: format „{settings.AnimationFormat}”, przełącznik widoczny {((FrameworkElement)ed.FindName("AnimFormatPanel")).IsVisible} → {(settings.AnimationFormat == "webp" ? "OK" : "ŹLE")}");
            // klawiatura: Tab do przycisku formatu i spacja
            // klawiatura: przycisk formatu przyjmuje fokus, a spacja / Enter go klika (przyciski WPF)
            L($"klawiatura: przyciski formatu to przyciski z fokusem: {gif is Button { Focusable: true } && webp is Button { Focusable: true }}");
            var saved = AppSettings.Load();
            L($"zapisane w settings.json: „{saved.AnimationFormat}”");

            // inne nowe przyciski
            L($"kopiuj ostatnie: {RoutedClick((FrameworkElement)ed.FindName("CopyLastButton"))} → {(TestDryRun.Remove("kopiuj-ostatnie") ? "zadziałał OK" : (((Button)ed.FindName("CopyLastButton")).IsEnabled ? "NIE zadziałał" : "wyłączony (brak ostatnich)"))}");
            var crop = ed.TestCropToggle();
            bool before = ed.TestCropActive;
            L($"kadruj: {RoutedClick(crop)} → tryb kadrowania {before} → {ed.TestCropActive} {(ed.TestCropActive != before ? "OK" : "ŹLE")}");
            RoutedClick(crop);
            var share = ed.TestShareMenuItem();
            share.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, share));
            L($"menu „Udostępnij linkiem”: {(TestDryRun.Remove("udostepnij") ? "zadziałało OK" : "NIE zadziałało")}");

            // „Podziel na części” w edytorze: na krótkim klipie ukryte; na 5 min widoczne, a kliknięcie zmienia szacunek
            {
                var longClip = Path.Combine(dir, "dlugi_5min.mp4");
                if (!File.Exists(longClip))
                    await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-stream_loop", "10", "-i", video, "-t", "300", "-c", "copy", longClip });
                var panel = (FrameworkElement)ed.FindName("SplitPanel");
                settings.Target = TargetPlatform.Discord; ed.TestSelectTarget(TargetPlatform.Discord);
                await Task.Delay(300);
                L($"podział, klip 30 s: przełącznik ukryty {!panel.IsVisible} → {(!panel.IsVisible ? "OK" : "ŹLE")}; „{ed.TestRangeText}”");
                var s3 = AppSettings.Load(); s3.Target = TargetPlatform.Discord; s3.Codec = VideoCodec.H264;
                var sess3 = TempFiles.NewSession(); var c3 = Path.Combine(sess3, "nagranie.mp4"); File.Copy(longClip, c3, true);
                var ed3 = new EditorWindow(c3, sess3, s3) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
                ed3.Show();
                await Task.Delay(3000);
                ed3.Width = ed3.MinWidth; ed3.Height = ed3.MinHeight; // najwęższe okno
                await Task.Delay(800);
                var panel3 = (FrameworkElement)ed3.FindName("SplitPanel");
                var box3 = (CheckBox)ed3.FindName("SplitBox");
                L($"podział, klip 5 min (najwęższe okno): przełącznik widoczny {panel3.IsVisible}, zaznaczony {box3.IsChecked}; „{ed3.TestRangeText}”");
                L($"   pola opcji wypełnione: kodek „{((ComboBox)ed3.FindName("CodecBox")).Text}”, FPS „{((ComboBox)ed3.FindName("FpsBox")).Text}”, rozdzielczość „{((ComboBox)ed3.FindName("HeightBox")).Text}”");
                L($"   klik: {RoutedClick(box3)} → zaznaczony {box3.IsChecked}; „{ed3.TestRangeText}”");
                L($"   klik: {RoutedClick(box3)} → zaznaczony {box3.IsChecked}; „{ed3.TestRangeText}”");
                ed3.TestSnapshot(Path.Combine(dir, "edytor-podzial-waski.png"));
                typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed3, true);
                ed3.Close();
                settings.Target = TargetPlatform.Gif; ed.TestSelectTarget(TargetPlatform.Gif);
            }

            // konwersja z wybranym WebP → plik .webp
            ed.TestSetTrim(0, 3);
            var path = await ed.TestConvertAsync();
            L($"konwersja z WebP: {Path.GetFileName(path)} → {(path?.EndsWith(".webp") == true ? "OK" : "ŹLE")}");
            typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed, true);
            ed.Close();

            // ponowne otwarcie edytora (jak po restarcie: ustawienia z pliku)
            var s2 = AppSettings.Load();
            var ed2 = new EditorWindow(copy, session, s2) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
            ed2.Show();
            await Task.Delay(2500);
            L($"nowy edytor po wczytaniu ustawień: format „{s2.AnimationFormat}”, podświetlony WebP: {ed2.TestAnimHighlighted("webp")}");
            typeof(EditorWindow).GetField("_saved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(ed2, true);
            ed2.Close();

            // okno główne: przyciski w „Ostatnich nagraniach” i „Długie filmy dziel na części”
            var main = _main!;
            main.ShowActivated = false; main.WindowStartupLocation = WindowStartupLocation.Manual; main.Left = -30000; main.Top = -30000;
            main.Show();
            await Task.Delay(1500);
            main.RefreshRecent();
            await Task.Delay(300);
            var rows = main.TestRecentButtons();
            foreach (var (tip, b) in rows.Take(4))
            {
                RoutedClick(b);
                L($"ostatnie – „{tip.Split(' ')[0]}”: {(TestDryRun.Count > 0 ? "zadziałał OK (" + string.Join(",", TestDryRun) + ")" : "NIE zadziałał")}");
                TestDryRun.Clear();
            }
            var split = (CheckBox)main.FindName("SplitBox");
            split.BringIntoView(); // jak przewinięcie okna przez użytkownika
            await Task.Delay(400);
            bool was = split.IsChecked == true;
            var how = RoutedClick(split);
            bool now = AppSettings.Load().SplitLongVideos;
            L($"„Długie filmy dziel na części”: {how} → {was} → {split.IsChecked} (zapisane {now}) {(now != was ? "OK" : "ŹLE")}");
            RoutedClick(split);
            main.Hide();
            if (backup != null) File.WriteAllText(settingsFile, backup); // ustawienia Marcina bez zmian
            L($"ustawienia przywrócone: {File.ReadAllText(settingsFile) == backup}");
        }
        catch (Exception ex) { L("BŁĄD: " + ex); }
        L("koniec testu");
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
