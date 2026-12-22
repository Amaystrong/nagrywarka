using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>
/// Okno zawsze mieści się w monitorze, na którym jest jego środek – np. po przeniesieniu z monitora 4K na Full HD,
/// po zmianie rozdzielczości / skalowania, po przywróceniu z zasobnika i przy starcie.
/// Dopasowanie dzieje się dopiero po puszczeniu okna (WM_EXITSIZEMOVE), żeby nie było skoków w trakcie przeciągania.
/// Za duże okno jest zmniejszane do ~95% obszaru roboczego i przesuwane w jego granice.
/// </summary>
public static class WindowFit
{
    private const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232, WM_DPICHANGED = 0x02E0, WM_DISPLAYCHANGE = 0x007E;

    /// <summary>Prostokąt w pikselach fizycznych (pulpit wirtualny).</summary>
    public readonly record struct Box(int X, int Y, int W, int H)
    {
        public int Right => X + W;
        public int Bottom => Y + H;
        public override string ToString() => $"{X},{Y} {W}×{H}";
    }

    /// <summary>
    /// Czysta logika (testowalna): okno <paramref name="win"/> + obszary robocze monitorów → nowe położenie i rozmiar.
    /// Monitor = ten, na którym jest środek okna (a gdy środek jest poza wszystkimi – najbliższy).
    /// </summary>
    public static Box Fit(Box win, IReadOnlyList<Box> works, double shrink = 0.95, bool canResize = true) =>
        FitOn(win, works, shrink, canResize).Window;

    public static (Box Window, Box Work) FitOn(Box win, IReadOnlyList<Box> works, double shrink = 0.95, bool canResize = true)
    {
        if (works.Count == 0) return (win, win);
        int cx = win.X + win.W / 2, cy = win.Y + win.H / 2;
        var work = works.FirstOrDefault(m => cx >= m.X && cx < m.Right && cy >= m.Y && cy < m.Bottom);
        if (work == default)
            work = works.OrderBy(m => Dist2(cx, cy, m)).First();

        int w = win.W, h = win.H;
        if (canResize)
        {
            if (w > work.W) w = (int)(work.W * shrink);
            if (h > work.H) h = (int)(work.H * shrink);
        }
        // w granice obszaru roboczego (gdy okno i tak większe – lewy górny róg widoczny)
        int x = Math.Max(work.X, Math.Min(win.X, work.Right - w));
        int y = Math.Max(work.Y, Math.Min(win.Y, work.Bottom - h));
        return (new Box(x, y, w, h), work);
    }

    private static long Dist2(int x, int y, Box m)
    {
        long dx = x < m.X ? m.X - x : x >= m.Right ? x - m.Right + 1 : 0;
        long dy = y < m.Y ? m.Y - y : y >= m.Bottom ? y - m.Bottom + 1 : 0;
        return dx * dx + dy * dy;
    }

    /// <summary>Podpina dopasowanie do okna (wołane w DarkWindow.Apply – dotyczy wszystkich okien programu).</summary>
    public static void Attach(Window window)
    {
        bool moving = false;
        window.SourceInitialized += (_, _) =>
        {
            var src = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            src?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                switch (msg)
                {
                    case WM_ENTERSIZEMOVE: moving = true; break;
                    case WM_EXITSIZEMOVE: moving = false; Later(window); break;
                    case WM_DPICHANGED: if (!moving) Later(window); break;
                    case WM_DISPLAYCHANGE: Later(window); break;
                }
                return IntPtr.Zero;
            });
        };
        window.Loaded += (_, _) => Later(window);
        window.IsVisibleChanged += (_, e) => { if (e.NewValue is true) Later(window); };
        window.StateChanged += (_, _) => { if (window.WindowState == WindowState.Normal) Later(window); };
    }

    /// <summary>Po przeliczeniu układu (WPF najpierw sam przeskalowuje okno przy zmianie DPI).</summary>
    private static void Later(Window w) =>
        w.Dispatcher.BeginInvoke(() => Apply(w), System.Windows.Threading.DispatcherPriority.Background);

    /// <summary>Dopasowuje okno teraz (pomija zminimalizowane i zmaksymalizowane – te obsługuje Windows).</summary>
    public static void Apply(Window window)
    {
        if (!window.IsVisible || window.WindowState != WindowState.Normal) return;
        if (App.TestMode && window.Left < -10000) return; // okna testowe celowo poza ekranem
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return;
        var win = new Box(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        var works = MonitorInfo.GetAll().Select(m => new Box(m.WorkLeft, m.WorkTop, m.WorkRight - m.WorkLeft, m.WorkBottom - m.WorkTop)).ToList();
        bool sizeToContent = window.SizeToContent != SizeToContent.Manual;
        var (fit, target) = FitOn(win, works, canResize: !sizeToContent);
        var dpi = VisualTreeHelper.GetDpi(window);

        // okno dopasowujące się do treści: limit wysokości/szerokości = obszar roboczy tego monitora (treść się przewinie)
        double maxW = target.W * 0.95 / dpi.DpiScaleX, maxH = target.H * 0.95 / dpi.DpiScaleY;
        if (sizeToContent)
        {
            bool changed = false;
            if (Math.Abs(window.MaxHeight - maxH) > 1) { window.MaxHeight = maxH; changed = true; }
            if (Math.Abs(window.MaxWidth - maxW) > 1) { window.MaxWidth = maxW; changed = true; }
            if (changed) { Later(window); return; } // po zmianie limitu okno zmieni rozmiar – dopasuj pozycję jeszcze raz
        }
        else
        {
            // minimalny rozmiar nie może być większy niż mały monitor
            if (window.MinWidth > maxW) window.MinWidth = maxW;
            if (window.MinHeight > maxH) window.MinHeight = maxH;
        }
        if (fit == win) return;
        Log.Write($"okno „{window.Title}”: dopasowane do monitora {win} → {fit}");
        const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOSIZE = 0x0001;
        SetWindowPos(hwnd, IntPtr.Zero, fit.X, fit.Y, fit.W, fit.H,
            SWP_NOZORDER | SWP_NOACTIVATE | (fit.W == win.W && fit.H == win.H ? SWP_NOSIZE : 0));
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
}
