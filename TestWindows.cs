#if DEBUG
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using B = Nagrywarka.WindowFit.Box;

namespace Nagrywarka;

/// <summary>--test-okna "folder" "plik.mp4" – dopasowanie okien do monitorów (logika na symulowanych monitorach + prawdziwe okna).</summary>
public partial class App
{
    private bool RunWindowsTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-okna", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 2 < e.Args.Length) { _ = TestWindowsAsync(e.Args[i + 1], e.Args[i + 2]); return true; }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECTT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECTT r);

    private async Task TestWindowsAsync(string dir, string video)
    {
        var L = TestLog(dir, "test-okna.txt");
        try
        {
            // 1) logika na zestawach monitorów (piksele fizyczne, obszary robocze bez paska zadań)
            var k4 = new B(0, 0, 3840, 2100);                 // 4K (pasek zadań 60 px)
            var fhdRight = new B(3840, 0, 1920, 1040);         // Full HD po prawej
            var fhdLeft = new B(-1920, 300, 1920, 1040);       // Full HD po lewej, niżej (ujemne X)
            var fhdAbove = new B(960, -1080, 1920, 1040);      // Full HD nad 4K (ujemne Y)
            var hd = new B(0, 2160, 1366, 728);                // mały monitor pod 4K
            void Check(string name, B win, B[] mons, bool resize = true)
            {
                var (fit, work) = WindowFit.FitOn(win, mons, canResize: resize);
                bool inside = fit.X >= work.X && fit.Y >= work.Y && fit.Right <= work.Right && fit.Bottom <= work.Bottom;
                L($"{name}: okno {win} → {fit} na monitorze {work} → {(inside ? "mieści się (OK)" : "NIE mieści się")}");
            }
            // edytor 2400×1500 px (4K przy 100%) przeniesiony na Full HD po prawej
            Check("4K 100% → FHD (prawy)", new B(3900, 100, 2400, 1500), new[] { k4, fhdRight });
            // edytor 1470×1170 px (980×780 DIP przy 150%) na 4K, przeniesiony tak, że środek jest na FHD po lewej
            Check("4K 150% → FHD (lewy, ujemne X)", new B(-1500, 200, 1470, 1170), new[] { k4, fhdLeft });
            Check("4K → FHD nad (ujemne Y)", new B(1000, -1200, 2000, 1300), new[] { k4, fhdAbove });
            Check("4K → mały 1366×768 pod", new B(100, 2200, 1470, 1170), new[] { k4, hd });
            Check("okno poza wszystkimi ekranami", new B(9000, 5000, 800, 600), new[] { k4, fhdRight });
            Check("mieści się – bez zmian", new B(200, 200, 980, 780), new[] { k4, fhdRight });
            Check("okno główne (dopasowuje się do treści) wystaje w dół", new B(100, 600, 520, 900), new[] { fhdRight with { X = 0 } }, resize: false);

            // 2) prawdziwe okna na tym komputerze
            var mon = MonitorInfo.GetAll().First();
            var work0 = new B(mon.WorkLeft, mon.WorkTop, mon.WorkRight - mon.WorkLeft, mon.WorkBottom - mon.WorkTop);
            L($"ten komputer: monitor {mon.Width}×{mon.Height}, obszar roboczy {work0}");
            var session = TempFiles.NewSession();
            var copy = Path.Combine(session, "nagranie.mp4");
            File.Copy(video, copy, true);
            var ed = new EditorWindow(copy, session, _main!.Settings);
            ed.Show();
            await Task.Delay(2500);
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(ed);
            // za duże i częściowo poza ekranem – jak po przeniesieniu z większego monitora
            ed.Left = -200; ed.Top = 100;
            ed.Width = work0.W / dpi.DpiScaleX * 1.3; ed.Height = work0.H / dpi.DpiScaleY * 1.2;
            await Task.Delay(600);
            B Rect(Window w) { GetWindowRect(new WindowInteropHelper(w).Handle, out var r); return new B(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top); }
            var before = Rect(ed);
            WindowFit.Apply(ed);
            await Task.Delay(800);
            var after = Rect(ed);
            bool ok = after.X >= work0.X && after.Y >= work0.Y && after.Right <= work0.Right && after.Bottom <= work0.Bottom;
            L($"edytor: {before} → {after} ({(ok ? "mieści się – OK" : "NIE mieści się")})");

            // najmniejszy rozmiar edytora – zrzut do obejrzenia (nic nie ucieka poza okno)
            ed.Width = ed.MinWidth; ed.Height = ed.MinHeight;
            await Task.Delay(1200);
            ed.TestSnapshot(Path.Combine(dir, "edytor-minimalny.png"));
            L($"edytor najmniejszy: {ed.ActualWidth:0}×{ed.ActualHeight:0} DIP (Min {ed.MinWidth:0}×{ed.MinHeight:0})");
            ed.Hide(); // Close() pyta o usunięcie nagrania

            // okno główne: wysokość ograniczona do obszaru roboczego, treść się przewija
            _main.Show();
            _main.Top = work0.Y / dpi.DpiScaleY + work0.H / dpi.DpiScaleY * 0.6;
            await Task.Delay(500);
            WindowFit.Apply(_main);
            await Task.Delay(800);
            var m = Rect(_main);
            bool okM = m.Y >= work0.Y && m.Bottom <= work0.Bottom;
            L($"okno główne: {m}, MaxHeight {_main.MaxHeight:0} DIP → {(okM ? "mieści się – OK" : "NIE mieści się")}");
        }
        catch (Exception ex) { L(ex.ToString()); }
        L("koniec testu");
        _tray?.Dispose();
        Environment.Exit(0);
    }
}
#endif
