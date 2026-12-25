using System.Runtime.InteropServices;
using System.Text;

namespace Nagrywarka;

/// <summary>
/// 1.9.0: okna do nagrania „tylko okna” (Windows Graphics Capture przez filtr gfxcapture w FFmpeg).
/// Wszystkie prostokąty w pikselach fizycznych pulpitu wirtualnego (program jest PerMonitorV2).
/// </summary>
internal sealed record WindowTarget(IntPtr Handle, string Title, string ProcessName, Native.RECT Frame, Native.RECT Client, bool Minimized)
{
    public int ClientWidth => Client.Right - Client.Left;
    public int ClientHeight => Client.Bottom - Client.Top;

    // ---------- WinAPI ----------
    private delegate bool EnumProc(IntPtr h, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out Native.RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Native.RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr h, out uint affinity);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out Native.RECT r, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14;
    private const uint GW_OWNER = 4;
    private const int WS_EX_APPWINDOW = 0x00040000;

    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow",
    };

    /// <summary>Okna, które da się nagrać, w kolejności „od wierzchu” (z-order). Bez okien Nagrywarki.</summary>
    public static List<WindowTarget> List(bool includeMinimized = false)
    {
        var list = new List<WindowTarget>();
        int self = TestIncludeOwn ? -1 : Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            var w = TryGet(h, self, includeMinimized);
            if (w != null) list.Add(w);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Najwyższe okno pod punktem (piksele fizyczne) – do podświetlania przy wyborze.</summary>
    public static WindowTarget? At(int x, int y, IEnumerable<WindowTarget>? snapshot = null)
    {
        foreach (var w in snapshot ?? List())
            if (!w.Minimized && x >= w.Frame.Left && x < w.Frame.Right && y >= w.Frame.Top && y < w.Frame.Bottom)
                return w;
        return null;
    }

    /// <summary>Do testów: okna testowe są w tym samym procesie – pokaż je na liście.</summary>
    internal static bool TestIncludeOwn;

    /// <summary>Aktualne dane okna (null = zamknięte).</summary>
    public static WindowTarget? Refresh(IntPtr h) => Native.IsWindow(h) ? TryGet(h, -1, includeMinimized: true, filter: false) : null;

    private static WindowTarget? TryGet(IntPtr h, int self, bool includeMinimized, bool filter = true)
    {
        if (filter)
        {
            if (!IsWindowVisible(h)) return null;
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == self) return null;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return null; // ukryte (np. inne pulpity, aplikacje UWP w tle)
            var cls = new StringBuilder(256);
            GetClassName(h, cls, cls.Capacity);
            if (ShellClasses.Contains(cls.ToString())) return null;
            long ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
            bool tool = (ex & Native.WS_EX_TOOLWINDOW) != 0, app = (ex & WS_EX_APPWINDOW) != 0;
            if (tool && !app) return null; // podpowiedzi, menu, paski narzędzi
        }
        bool min = IsIconic(h);
        if (min && !includeMinimized) return null;
        var title = new StringBuilder(512);
        GetWindowText(h, title, title.Capacity);
        if (!GetClientRect(h, out var cr)) return null;
        var p = new POINT();
        ClientToScreen(h, ref p);
        var client = new Native.RECT { Left = p.X, Top = p.Y, Right = p.X + cr.Right, Bottom = p.Y + cr.Bottom };
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT frame, Marshal.SizeOf<Native.RECT>()) != 0)
            GetWindowRect(h, out frame);
        if (filter && !min)
        {
            if (frame.Right - frame.Left < 80 || frame.Bottom - frame.Top < 40) return null;
            if (cr.Right < 32 || cr.Bottom < 32) return null;
            if (title.Length == 0 && GetWindow(h, GW_OWNER) != IntPtr.Zero) return null; // okna pomocnicze bez tytułu
        }
        string proc = "";
        try
        {
            Native.GetWindowThreadProcessId(h, out var pid2);
            using var pr = System.Diagnostics.Process.GetProcessById((int)pid2);
            proc = pr.ProcessName;
        }
        catch { }
        return new WindowTarget(h, title.ToString(), proc, frame, client, min);
    }

    /// <summary>Okno zablokowało nagrywanie (SetWindowDisplayAffinity – np. odtwarzacze z DRM, menedżery haseł).</summary>
    public bool Protected => GetWindowDisplayAffinity(Handle, out var a) && a != 0;

    /// <summary>Przywraca zminimalizowane okno bez zabierania fokusu.</summary>
    public void RestoreIfMinimized()
    {
        if (IsIconic(Handle)) ShowWindowAsync(Handle, 4 /* SW_SHOWNOACTIVATE */);
    }

    /// <summary>Nazwa do listy i komunikatów: tytuł (skrócony) albo nazwa programu.</summary>
    public string Label
    {
        get
        {
            var t = Title.Trim();
            if (t.Length == 0) t = ProcessName;
            if (t.Length > 60) t = t[..57] + "…";
            return t;
        }
    }

    /// <summary>Region nagrywania = obszar klienta okna (bez paska tytułu i ramki), wymiary parzyste.</summary>
    public CaptureRegion ToRegion()
    {
        var mons = MonitorInfo.GetAll();
        int cx = (Client.Left + Client.Right) / 2, cy = (Client.Top + Client.Bottom) / 2;
        var mon = mons.FirstOrDefault(m => cx >= m.Left && cx < m.Right && cy >= m.Top && cy < m.Bottom) ?? mons[0];
        return new CaptureRegion(mon, Client.Left, Client.Top, Math.Max(2, ClientWidth & ~1), Math.Max(2, ClientHeight & ~1))
        {
            Window = Handle,
            WindowTitle = Label,
        };
    }
}
