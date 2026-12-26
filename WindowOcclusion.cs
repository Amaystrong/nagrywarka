using System.Runtime.InteropServices;

namespace Nagrywarka;

/// <summary>
/// 2.1.1: czy nagrywane okno jest widoczne. Windows nagrywa okno także zasłonięte, ale część programów
/// (Firefox, Chrome, Edge, Discord i inne na Chromium / Electronie) przestaje się rysować, gdy ich okno jest CAŁKIEM
/// zasłonięte – w nagraniu obraz wtedy stoi. Liczymy to podobnie jak one: obszar okna minus prostokąty widocznych,
/// nieprzezroczystych okien nad nim (bez okien ukrytych, zminimalizowanych, „schowanych” przez Windows i półprzezroczystych).
/// </summary>
internal static class WindowOcclusion
{
    public enum State { Visible, PartlyCovered, FullyCovered, Minimized, Gone }

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Native.RECT r);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr h, out uint key, out byte alpha, out uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Native.RECT r, int size);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr dst, IntPtr a, IntPtr b, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);

    private const uint GW_HWNDPREV = 3;
    private const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14;
    private const int RGN_DIFF = 4, NULLREGION = 1;
    private const uint LWA_ALPHA = 2;

    /// <summary>Do testów: okna, których nie liczymy (np. okna samego testu poza tym, które ma zasłaniać).</summary>
    internal static Func<IntPtr, bool>? TestIgnore;

    public static State Check(IntPtr target)
    {
        if (!Native.IsWindow(target)) return State.Gone;
        if (IsIconic(target)) return State.Minimized;
        var w = WindowTarget.Refresh(target);
        if (w == null) return State.Gone;
        if (w.Minimized) return State.Minimized;
        var c = w.Client;
        if (c.Right - c.Left < 1 || c.Bottom - c.Top < 1) return State.Visible;
        var rgn = CreateRectRgn(c.Left, c.Top, c.Right, c.Bottom);
        bool any = false;
        try
        {
            int guard = 0;
            for (var h = GetWindow(target, GW_HWNDPREV); h != IntPtr.Zero && guard++ < 2000; h = GetWindow(h, GW_HWNDPREV))
            {
                if (!CanOcclude(h, out var r)) continue;
                var o = CreateRectRgn(r.Left, r.Top, r.Right, r.Bottom);
                int res = CombineRgn(rgn, rgn, o, RGN_DIFF);
                DeleteObject(o);
                if (res == NULLREGION) return State.FullyCovered;
                // przecięcie z oknem? (zmiana kształtu = część zasłonięta)
                if (r.Left < c.Right && r.Right > c.Left && r.Top < c.Bottom && r.Bottom > c.Top) any = true;
            }
        }
        finally { DeleteObject(rgn); }
        return any ? State.PartlyCovered : State.Visible;
    }

    private static bool CanOcclude(IntPtr h, out Native.RECT r)
    {
        r = default;
        if (TestIgnore?.Invoke(h) == true) return false;
        if (!IsWindowVisible(h) || IsIconic(h)) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return false; // np. okna innych pulpitów
        int ex = GetWindowLong(h, GWL_EXSTYLE);
        if ((ex & WS_EX_TRANSPARENT) != 0) return false;
        if ((ex & WS_EX_LAYERED) != 0)
        {
            // półprzezroczyste / z kanałem alfa (np. nakładki) – nie zasłaniają w całości
            if (!GetLayeredWindowAttributes(h, out _, out byte alpha, out uint flags) || (flags & LWA_ALPHA) == 0 || alpha != 255) return false;
        }
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf<Native.RECT>()) != 0 && !GetWindowRect(h, out r)) return false;
        return r.Right > r.Left && r.Bottom > r.Top;
    }

    /// <summary>Komunikat na pasku nagrywania (null = nic nie pokazujemy).</summary>
    public static string? Hint(State s) => s switch
    {
        State.FullyCovered => "Okno jest całkiem zasłonięte – przeglądarki (np. Firefox) i część programów przestają się wtedy rysować i obraz stoi. Zostaw na wierzchu choć skrawek okna.",
        State.Minimized => "Okno jest zminimalizowane – nagrywa się ostatni obraz. Przywróć okno, żeby nagrywać dalej.",
        _ => null,
    };
}
