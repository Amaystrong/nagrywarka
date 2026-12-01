using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Nagrywarka;

/// <summary>
/// Okna nakładek (zaznaczanie, paski, efekty) NIE zabierają fokusu – gra pod spodem nie „widzi” utraty fokusu
/// (wiele gier reaguje na nią jak na Esc i otwiera menu pauzy).
/// </summary>
public static class FocusGuard
{
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public POINT pt; }
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT r);
    [DllImport("user32.dll")] private static extern bool ClipCursor(IntPtr rect);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);

    /// <summary>
    /// Czy aktywna gra „trzyma” mysz: kursor ograniczony (ClipCursor) do mniejszego obszaru niż cały pulpit
    /// albo ukryty. Wtedy nakładka bez fokusu nie dostanie normalnego przeciągania.
    /// </summary>
    public static bool GameHoldsMouse(out string why)
    {
        why = "";
        if (GetClipCursor(out var r))
        {
            int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
            if (r.L > vx || r.T > vy || r.R < vx + vw || r.B < vy + vh) why = $"kursor ograniczony do {r.L},{r.T}–{r.R},{r.B}";
        }
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (GetCursorInfo(ref ci) && (ci.flags & 1) == 0) why += (why.Length > 0 ? ", " : "") + "kursor ukryty";
        return why.Length > 0;
    }

    /// <summary>Zdejmuje ograniczenie kursora (gra może je potem założyć z powrotem, gdy odzyska fokus).</summary>
    public static void ReleaseCursorClip() => ClipCursor(IntPtr.Zero);

    /// <summary>Wymusza aktywację naszego okna (gdy gra trzyma mysz): zwykle + obejście z ALT i AttachThreadInput.</summary>
    public static void ForceForeground(IntPtr target)
    {
        if (target == IntPtr.Zero || GetForegroundWindow() == target) return;
        // 1) zwykle wystarczy – skrót (WM_HOTKEY) daje naszemu procesowi prawo do zmiany aktywnego okna
        if (SetForegroundWindow(target) && GetForegroundWindow() == target) { BringWindowToTop(target); return; }
        // 2) dołączenie do kolejki wejścia aktywnego okna
        var fg = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(fg, out _);
        uint me = GetCurrentThreadId();
        if (fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true))
        {
            SetForegroundWindow(target);
            BringWindowToTop(target);
            AttachThreadInput(me, fgThread, false);
        }
        if (GetForegroundWindow() == target) return;
        // 3) ostateczność: ALT „odblokowuje” zmianę (gra może zobaczyć naciśnięcie ALT)
        keybd_event(0x12, 0, 0, IntPtr.Zero);
        keybd_event(0x12, 0, 2 /* KEYUP */, IntPtr.Zero);
        SetForegroundWindow(target);
        BringWindowToTop(target);
    }

    /// <summary>Okno nie aktywuje się ani przy pokazaniu, ani przy kliknięciu (mysz nadal działa normalnie).</summary>
    public static void NoActivate(Window w)
    {
        w.ShowActivated = false;
        w.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(w).Handle;
            Native.AddExStyle(h, Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
            HwndSource.FromHwnd(h)?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (msg == WM_MOUSEACTIVATE) { handled = true; return new IntPtr(MA_NOACTIVATE); }
                return IntPtr.Zero;
            });
        };
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    /// <summary>Monitor, na którym jest okno (np. gra), a bez okna – monitor pod kursorem.</summary>
    public static MonitorInfo MonitorOf(IntPtr hwnd)
    {
        var all = MonitorInfo.GetAll();
        IntPtr mon;
        if (hwnd != IntPtr.Zero) mon = MonitorFromWindow(hwnd, 2);
        else { GetCursorPos(out var p); mon = MonitorFromPoint(p, 2); }
        return all.FirstOrDefault(m => m.Handle == mon) ?? all.First();
    }

    /// <summary>Aktywne okno innego programu (np. gry) albo Zero, jeśli aktywne jest nasze.</summary>
    public static IntPtr ForeignForeground()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return IntPtr.Zero;
        GetWindowThreadProcessId(h, out var pid);
        return pid == (uint)Environment.ProcessId ? IntPtr.Zero : h;
    }

    /// <summary>Jeśli fokus jednak się zmienił – oddaj go zapamiętanemu oknu (np. grze).</summary>
    public static void Restore(IntPtr target)
    {
        if (target == IntPtr.Zero || !IsWindow(target) || GetForegroundWindow() == target) return;
        if (SetForegroundWindow(target)) return;
        // „sztuczka” z dołączeniem kolejki wejścia, gdy system nie pozwala zwyczajnie
        var fg = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(fg, out _);
        uint me = GetCurrentThreadId();
        if (fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true))
        {
            SetForegroundWindow(target);
            AttachThreadInput(me, fgThread, false);
        }
    }
}

/// <summary>
/// Klawisze w czasie zaznaczania / odliczania bez fokusu: tymczasowy hak klawiatury obsługuje tylko wybrane klawisze
/// (np. Enter, Esc, S, M) i „połyka” je, żeby gra ich nie dostała. Pozostałe klawisze idą normalnie. Dispose zdejmuje hak.
/// </summary>
public sealed class KeyGrabber : IDisposable
{
    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);

    private readonly HookProc _proc;
    private readonly Dictionary<int, Action> _keys;
    private IntPtr _hook;

    /// <param name="keys">Kod klawisza (VK) → akcja. Obsługiwane tylko bez Ctrl/Alt/Win.</param>
    public KeyGrabber(Dictionary<int, Action> keys)
    {
        _keys = keys;
        _proc = Proc;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)k.vkCode;
            if (_keys.TryGetValue(vk, out var action) && !Down(0x11) && !Down(0x12) && !Down(0x5B) && !Down(0x5C))
            {
                int msg = wParam.ToInt32();
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                    Application.Current.Dispatcher.BeginInvoke(action);
                return new IntPtr(1); // połknij (także puszczenie klawisza) – gra go nie dostanie
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }
}
