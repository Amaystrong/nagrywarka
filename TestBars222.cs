#if DEBUG
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// --test-paski222 "folder" – 2.2.2: po wybraniu okna pasek wyboru (Obszar | Okno | Lista okien) zakrywał przycisk „Nagraj”.
/// Część 1: czysta geometria – tysiące przypadków (skala 100–200 %, różne monitory, pasek zadań z każdej strony, okno
/// zmaksymalizowane / pełny ekran / przy każdej krawędzi / małe / losowe); układ 2.2.1 musi tu paść.
/// Część 2: prawdziwe nakładki na zmyślonych monitorach poza ekranem (bez fokusu): położenie, trafienia kliknięć w przyciski,
/// wybór kliknięciem i z listy, przełączanie Obszar/Okno, drugi monitor, pasek nagrywania samego dźwięku i pasek nagrywania.
/// Ogólnie: żadne dwa nasze paski / napisy na sobie.
/// </summary>
public partial class App
{
    private bool RunBars222TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-paski222", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Bars222TestAsync(e.Args[i + 1]);
        return true;
    }

    private static List<string> Overlaps(IReadOnlyList<(string Name, Rect R)> rects)
    {
        var bad = new List<string>();
        for (int a = 0; a < rects.Count; a++)
            for (int b = a + 1; b < rects.Count; b++)
            {
                var x = Rect.Intersect(rects[a].R, rects[b].R);
                if (!x.IsEmpty && x.Width > 0.5 && x.Height > 0.5) bad.Add($"{rects[a].Name} × {rects[b].Name} ({x.Width:0}×{x.Height:0})");
            }
        return bad;
    }

    private async Task Bars222TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-paski222.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        var created = new List<Window>();
        try
        {
            // ---------- rozmiary z prawdziwej nakładki ----------
            var dpiNow = VisualTreeHelper.GetDpi(new Window()).DpiScaleX;
            MonitorInfo Mon(string name, int left, int w, int h, string taskbar, int tb = 48)
            {
                int top = -30000;
                int wl = left, wt = top, wr = left + w, wb = top + h;
                switch (taskbar) { case "dół": wb -= tb; break; case "góra": wt += tb; break; case "lewo": wl += tb; break; case "prawo": wr -= tb; break; }
                return new MonitorInfo(IntPtr.Zero, name, left, top, w, h, wl, wt, wr, wb);
            }
            var mons = new List<MonitorInfo> { Mon("M1-dół", -30000, 1920, 1080, "dół"), Mon("M2-góra", -27000, 1920, 1080, "góra"),
                Mon("M3-lewo", -24000, 1600, 900, "lewo"), Mon("M4-prawo", -21000, 1366, 768, "prawo") };
            RegionSelector.TestMonitors = mons;
            var rec = new AppSettings { SelectWindowMode = true, RecordSystemAudio = true, RecordMicrophone = false };
            var sel = RegionSelector.SelectAsync(rec);
            await Task.Delay(500);
            var target = new TestWindow190Host.Target();
            created.Add(target.Win);
            target.Show();
            await Task.Delay(300);
            var real = WindowTarget.Refresh(target.Handle)!;
            Native.RECT R(int l, int t, int w, int h) => new() { Left = l, Top = t, Right = l + w, Bottom = t + h };
            WindowTarget Fake(MonitorInfo m, int l, int t, int w, int h, int caption = 31) =>
                real with { Frame = R(l, t, w, h), Client = R(l + 0, t + caption, w, Math.Max(1, h - caption)) };
            // okno zmaksymalizowane na M1 – rozmiary pasków z nakładki
            RegionSelector.TestPick(Fake(mons[0], mons[0].WorkLeft, mons[0].WorkTop - 0, mons[0].WorkRight - mons[0].WorkLeft, mons[0].WorkBottom - mons[0].WorkTop, 23));
            await Task.Delay(200);
            var hs = RegionSelector.TestHintSize();
            var rects0 = RegionSelector.TestOwnRects();
            var barR = rects0.FirstOrDefault(x => x.Name.StartsWith("pasek Nagraj")).Screen;
            var labR = rects0.FirstOrDefault(x => x.Name.StartsWith("napis")).Screen;
            var barS = new Size(barR.Width / dpiNow, barR.Height / dpiNow);
            var labS = new Size(Math.Max(220, labR.Width / dpiNow), Math.Max(22, labR.Height / dpiNow));
            L($"     skala ekranu {dpiNow:P0}; pasek wyboru {hs.W:0}×{hs.H:0}, „Nagraj” {barS.Width:0}×{barS.Height:0}, napis {labS.Width:0}×{labS.Height:0} (DIP)");
            Check(hs.W > 100 && barS.Width > 100, "rozmiary pasków odczytane z nakładki");

            // ---------- część 1: czysta geometria ----------
            L("--- część 1: geometria (DIP), układ 2.2.1 i 2.2.2 ---");
            var rnd = new Random(222);
            int cases = 0, oldBad = 0, newBad = 0, hidden = 0;
            var firstOld = new List<string>(); var firstNew = new List<string>();
            foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
            foreach (var (mw, mh) in new[] { (1024, 768), (1280, 1024), (1366, 768), (1920, 1080), (2560, 1440), (3840, 2160), (2560, 1080) })
            foreach (var tb in new[] { "dół", "góra", "lewo", "prawo", "brak" })
            {
                double W = mw / scale, H = mh / scale, t = 48 / scale;
                var work = tb switch { "dół" => new Rect(0, 0, W, H - t), "góra" => new Rect(0, t, W, H - t), "lewo" => new Rect(t, 0, W - t, H), "prawo" => new Rect(0, 0, W - t, H), _ => new Rect(0, 0, W, H) };
                var wins = new List<(string, Rect)>
                {
                    ("zmaksymalizowane", new Rect(work.X, work.Y + 23, work.Width, work.Height - 23)),
                    ("pełny ekran", new Rect(0, 0, W, H)),
                };
                foreach (var (ww, wh) in new[] { (800 / scale, 600 / scale), (200 / scale, 150 / scale), (40.0, 40.0) })
                {
                    wins.Add(($"przy górze {ww:0}", new Rect((W - ww) / 2, work.Top, ww, wh)));
                    wins.Add(($"przy dole {ww:0}", new Rect((W - ww) / 2, work.Bottom - wh, ww, wh)));
                    wins.Add(($"przy lewej {ww:0}", new Rect(work.Left, (H - wh) / 2, ww, wh)));
                    wins.Add(($"przy prawej {ww:0}", new Rect(work.Right - ww, (H - wh) / 2, ww, wh)));
                    wins.Add(($"lewy górny róg {ww:0}", new Rect(work.Left, work.Top, ww, wh)));
                    wins.Add(($"prawy górny róg {ww:0}", new Rect(work.Right - ww, work.Top, ww, wh)));
                    wins.Add(($"w połowie poza ekranem {ww:0}", new Rect(W - ww / 2, H / 3, ww, wh)));
                }
                for (int k = 0; k < 60; k++)
                {
                    double ww = 32 + rnd.NextDouble() * W, wh = 32 + rnd.NextDouble() * H;
                    wins.Add(("losowe", new Rect(rnd.NextDouble() * W - ww / 3, rnd.NextDouble() * H - wh / 3, ww, wh)));
                }
                var hint = RegionSelector.OverlayWindow.HintRect(new Size(hs.W, hs.H), W);
                foreach (var (name, win) in wins)
                {
                    cases++;
                    var clipped = Rect.Intersect(win, work);
                    var s = clipped.IsEmpty ? win : clipped;
                    var labelPos = new Point(Math.Clamp(win.X, 0, Math.Max(0, W - 200)), win.Y > 30 ? win.Y - 28 : Math.Max(0, win.Y) + 6);
                    // 2.2.1
                    var op = RegionSelector.BarPosition(s, barS, work);
                    if (new Rect(op, barS).IntersectsWith(hint) && Rect.Intersect(new Rect(op, barS), hint) is { Width: > 0.5, Height: > 0.5 })
                    { oldBad++; if (firstOld.Count < 3) firstOld.Add($"{scale:P0} {mw}×{mh} pasek zadań {tb}, {name}"); }
                    // 2.2.2
                    var lay = RegionSelector.OverlayWindow.LayoutPicked(s, win, barS, labS, labelPos, work, hint, Array.Empty<Rect>());
                    var b = new Rect(lay.Bar, barS);
                    var list = new List<(string, Rect)> { ("Nagraj", b), ("napis", new Rect(new Point(labelPos.X, lay.LabelY), labS)) };
                    if (!lay.HideHint) list.Add(("wybór", hint)); else hidden++;
                    var ov = Overlaps(list);
                    bool inside = b.Left >= work.Left - 0.5 && b.Right <= work.Right + 0.5 && b.Top >= work.Top - 0.5 && b.Bottom <= work.Bottom + 0.5;
                    if (ov.Count > 0 || !inside) { newBad++; if (firstNew.Count < 5) firstNew.Add($"{scale:P0} {mw}×{mh} {tb}, {name}: {string.Join("; ", ov)}{(inside ? "" : " poza obszarem roboczym")}"); }
                }
            }
            L($"     przypadków: {cases}; 2.2.1: „Nagraj” pod paskiem wyboru w {oldBad} (np. {string.Join(" | ", firstOld)})");
            Check(oldBad > 0, "układ 2.2.1 pada (pasek wyboru na przycisku „Nagraj”) – test wykrywa błąd");
            Check(newBad == 0, $"2.2.2: nic na sobie i „Nagraj” w obszarze roboczym we wszystkich przypadkach ({newBad} złych{(firstNew.Count > 0 ? ": " + string.Join(" | ", firstNew) : "")})");
            L($"     pasek wyboru schowany (brak miejsca na oba) w {hidden} z {cases} przypadków");
            Check(hidden * 50 < cases, "pasek wyboru zostaje prawie zawsze (chowany tylko na bardzo małych ekranach)");

            // ---------- część 2: prawdziwe nakładki ----------
            L("--- część 2: nakładki na 4 zmyślonych monitorach (pasek zadań dół / góra / lewo / prawo) ---");
            async Task<bool> Case(string what, WindowTarget? w, bool expectBar = true)
            {
                if (w != null) RegionSelector.TestPick(w);
                await Task.Delay(120);
                var rs = RegionSelector.TestOwnRects();
                var ov = Overlaps(rs);
                var hits = RegionSelector.TestHits();
                var miss = hits.Where(h => !h.Hit).Select(h => h.Name).ToList();
                bool barVisible = rs.Any(r => r.Name.StartsWith("pasek Nagraj"));
                bool inMon = rs.All(r => mons.Any(m => r.Screen.Left >= m.Left - 1 && r.Screen.Right <= m.Right + 1 && r.Screen.Top >= m.Top - 1 && r.Screen.Bottom <= m.Bottom + 1));
                bool good = ov.Count == 0 && miss.Count == 0 && barVisible == expectBar && inMon;
                Check(good, $"{what}: {(ov.Count == 0 ? "nic na sobie" : "NA SOBIE: " + string.Join("; ", ov))}, " +
                    $"{(miss.Count == 0 ? $"wszystkie przyciski klikalne ({hits.Count})" : "NIEKLIKALNE: " + string.Join(", ", miss))}" +
                    $"{(barVisible == expectBar ? "" : $", pasek Nagraj {(barVisible ? "jest" : "brak")}")}{(inMon ? "" : ", poza monitorem")}");
                return good;
            }
            // 2.2.1 – ma paść (jak na zrzucie Marcina)
            RegionSelector.TestOldLayout = true;
            var maxM1 = Fake(mons[0], mons[0].WorkLeft, mons[0].WorkTop, 1920, 1080 - 48, 23);
            RegionSelector.TestPick(maxM1);
            await Task.Delay(150);
            var oldOv = Overlaps(RegionSelector.TestOwnRects());
            var oldMiss = RegionSelector.TestHits().Where(h => !h.Hit).Select(h => h.Name).ToList();
            L($"     2.2.1, okno zmaksymalizowane: {string.Join("; ", oldOv)}; nieklikalne: {string.Join(", ", oldMiss)}");
            Check(oldOv.Any(o => o.Contains("pasek wyboru") && o.Contains("pasek Nagraj")) && oldMiss.Any(m => m.StartsWith("Nagraj")),
                "układ 2.2.1 na prawdziwej nakładce: pasek wyboru na „Nagraj”, przycisk nieklikalny – test wykrywa błąd");
            RegionSelector.TestSnapshot(Path.Combine(dir, "2.2.1-zmaksymalizowane.png"));
            RegionSelector.TestOldLayout = false;
            RegionSelector.TestClearPick();
            await Case("2.2.2, okno zmaksymalizowane (M1)", maxM1);
            RegionSelector.TestSnapshot(Path.Combine(dir, "2.2.2-zmaksymalizowane.png"));
            foreach (var m in mons)
            {
                int ww = m.WorkRight - m.WorkLeft, wh = m.WorkBottom - m.WorkTop;
                await Case($"{m.DeviceName}: zmaksymalizowane", Fake(m, m.WorkLeft, m.WorkTop, ww, wh, 23));
                await Case($"{m.DeviceName}: pełny ekran", Fake(m, m.Left, m.Top, m.Width, m.Height, 0));
                await Case($"{m.DeviceName}: przy górze", Fake(m, m.Left + m.Width / 2 - 400, m.WorkTop, 800, 600));
                await Case($"{m.DeviceName}: przy dole", Fake(m, m.Left + m.Width / 2 - 400, m.WorkBottom - 600, 800, 600));
                await Case($"{m.DeviceName}: przy lewej", Fake(m, m.WorkLeft, m.Top + 150, 700, 500));
                await Case($"{m.DeviceName}: przy prawej", Fake(m, m.WorkRight - 700, m.Top + 150, 700, 500));
                await Case($"{m.DeviceName}: małe przy górze", Fake(m, m.Left + m.Width / 2 - 60, m.WorkTop, 120, 90));
                await Case($"{m.DeviceName}: małe w rogu", Fake(m, m.WorkLeft, m.WorkTop, 120, 90));
                await Case($"{m.DeviceName}: góra okna 100 px pod krawędzią", Fake(m, m.Left + 300, m.WorkTop + 100, 900, 500));
            }
            // drugi monitor: wybór na M2 – na M1 pasek „Nagraj” znika, na M2 jest
            await Case("wybór przeniesiony na drugi monitor", Fake(mons[1], mons[1].WorkLeft, mons[1].WorkTop, 1920, 1080 - 48, 23));
            Check(RegionSelector.TestOwnRects().Count(r => r.Name.StartsWith("pasek Nagraj")) == 1, "„Nagraj” tylko na jednym monitorze");

            // wybór z listy: prawdziwe okno (poza ekranem, zmaksymalizowane na M1)
            Native.SetWindowPos(target.Handle, IntPtr.Zero, mons[0].WorkLeft, mons[0].WorkTop, mons[0].WorkRight - mons[0].WorkLeft, mons[0].WorkBottom - mons[0].WorkTop, Native.SWP_NOACTIVATE);
            await Task.Delay(300);
            WindowTarget.TestIncludeOwn = true;
            var menu = RegionSelector.TestWindowList()!;
            WindowTarget.TestIncludeOwn = false;
            var item = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header?.ToString()?.StartsWith(TestWindow190Host.Title) == true);
            Check(item != null, "okno testowe na „Liście okien”");
            if (item != null)
            {
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                await Task.Delay(500);
                Check(RegionSelector.TestPicked?.Handle == target.Handle, "wybór z listy");
                await Case("wybór z listy, okno zmaksymalizowane", null);
            }

            // przełączanie Obszar / Okno tam i z powrotem
            var (areaBtn, winBtn, _) = RegionSelector.TestModeButtons()!.Value;
            for (int k = 0; k < 3; k++)
            {
                L($"     klik „Obszar”: {RoutedClick(areaBtn)}");
                await Task.Delay(120);
                await Case($"Obszar ({k + 1}), przed zaznaczeniem", null, expectBar: false);
                var dip = dpiNow;
                RegionSelector.TestSetSelection(new Rect(0, 0, 1920 / dip, 1080 / dip)); // cały monitor
                await Task.Delay(120);
                await Case($"Obszar ({k + 1}), zaznaczony cały monitor", null);
                RegionSelector.TestSetSelection(new Rect(20, 10, 600 / dip, 300 / dip));
                await Task.Delay(120);
                await Case($"Obszar ({k + 1}), zaznaczenie przy górze", null);
                // po zaznaczeniu obszaru pasek wyboru znika (jak od 1.9.0; zmiana trybu: W) – wracamy do „bez zaznaczenia”
                RegionSelector.TestSetSelection(new Rect(0, 0, 0, 0));
                await Task.Delay(120);
                L($"     klik „Okno”: {RoutedClick(winBtn)}");
                await Task.Delay(120);
                await Case($"Okno ({k + 1}), przed wyborem", null, expectBar: false);
                await Case($"Okno ({k + 1}), zmaksymalizowane", Fake(mons[0], mons[0].WorkLeft, mons[0].WorkTop, 1920, 1080 - 48, 23));
            }
            Check(RegionSelector.TestWindowMode, "na końcu tryb okna");

            // pasek nagrywania samego dźwięku (M1) – „Nagraj” go omija
            SoundBar.TestMonitor = mons[0];
            var sb = new SoundBar(() => TimeSpan.Zero, "test");
            created.Add(sb);
            sb.Show();
            await Task.Delay(400);
            var sbR = OwnBars.Taken().FirstOrDefault();
            L($"     pasek dźwięku: {sbR}");
            Check(!sbR.IsEmpty && sbR.Top >= mons[0].Top && sbR.Bottom <= mons[0].Bottom, "pasek samego dźwięku na M1 (poza ekranem)");
            RegionSelector.TestPick(Fake(mons[0], mons[0].WorkLeft, mons[0].WorkTop, 1920, 1080 - 48, 23));
            await Task.Delay(150);
            var withSound = RegionSelector.TestOwnRects().Append(("pasek dźwięku", sbR)).ToList();
            var ovS = Overlaps(withSound);
            Check(ovS.Count == 0, $"okno zmaksymalizowane + pasek samego dźwięku: {(ovS.Count == 0 ? "nic na sobie" : string.Join("; ", ovS))}");
            RegionSelector.TestCancel();
            Check(await sel == null, "anulowanie zaznaczania");

            // pasek nagrywania obrazu (zmaksymalizowane okno na M1) i pasek dźwięku – oba naraz
            var tb1 = new RecordingToolbar(new CaptureRegion(mons[0], mons[0].WorkLeft, mons[0].WorkTop + 23, 1920, 1080 - 48 - 23));
            created.Add(tb1);
            tb1.Show();
            await Task.Delay(400);
            var bars = OwnBars.Taken();
            var ovT = Overlaps(bars.Select((r, n) => ($"pasek {n + 1}", r)).ToList());
            L($"     paski: {string.Join(" ", bars)}");
            Check(bars.Count == 2 && ovT.Count == 0 && bars.All(r => r.Top >= mons[0].WorkTop && r.Bottom <= mons[0].WorkBottom),
                $"pasek nagrywania + pasek dźwięku: {(ovT.Count == 0 ? "nic na sobie" : string.Join("; ", ovT))}");
            // odwrotna kolejność: najpierw nagrywanie obrazu, potem dźwięk
            sb.Close(); created.Remove(sb);
            await Task.Delay(200);
            var sb2 = new SoundBar(() => TimeSpan.Zero, "test");
            created.Add(sb2);
            sb2.Show();
            await Task.Delay(400);
            bars = OwnBars.Taken();
            ovT = Overlaps(bars.Select((r, n) => ($"pasek {n + 1}", r)).ToList());
            Check(bars.Count == 2 && ovT.Count == 0, $"najpierw nagrywanie, potem dźwięk: {(ovT.Count == 0 ? "nic na sobie" : string.Join("; ", ovT))}");
            // pasek nagrywania rośnie (np. podpowiedź pod spodem) – dalej nic na sobie
            tb1.SetHint("Zostaw na wierzchu choć skrawek okna – przeglądarka przestaje się rysować, gdy jest całkiem zasłonięta. Druga linijka podpowiedzi.");
            await Task.Delay(400);
            bars = OwnBars.Taken();
            ovT = Overlaps(bars.Select((r, n) => ($"pasek {n + 1}", r)).ToList());
            Check(ovT.Count == 0, $"po powiększeniu paska nagrywania: {(ovT.Count == 0 ? "nic na sobie" : string.Join("; ", ovT))}");
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            RegionSelector.TestOldLayout = false;
            RegionSelector.TestMonitors = null;
            SoundBar.TestMonitor = null;
            foreach (var w in created) try { w.Close(); } catch { }
        }
        L($"WYNIK: {ok} OK, {bad} błędów");
        Environment.Exit(bad == 0 ? 0 : 1);
    }

    /// <summary>Okno testowe poza ekranem (bez fokusu, bez paska zadań).</summary>
    private static class TestWindow190Host
    {
        public const string Title = "Okno testowe 2.2.2";
        public sealed class Target
        {
            public readonly Window Win = new()
            {
                Title = Title, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -30000 + 300, Top = -30000 + 200, Width = 700, Height = 450, Background = Brushes.Green,
            };
            public void Show() => Win.Show();
            public IntPtr Handle => new System.Windows.Interop.WindowInteropHelper(Win).Handle;
        }
    }
}
#endif
