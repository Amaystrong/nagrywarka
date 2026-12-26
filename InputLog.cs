using System.Runtime.InteropServices;
using System.Text.Json;

namespace Nagrywarka;

/// <summary>
/// 1.9.0: zapis kliknięć (i w trybie okna – ruchu kursora i klawiszy dla efektów) w trakcie nagrywania.
/// Hak myszy działa na OSOBNYM wątku z własną pętlą komunikatów – zawieszenie okna programu nie spowalnia myszy w systemie.
/// Zapisywane są tylko pozycje i czasy kliknięć (żadnych naciśniętych klawiszy), chyba że włączono „Pokazuj klawisze”
/// w trybie okna – wtedy dokładnie to, co i tak pokazałby efekt klawiszy (bez zwykłego pisania).
/// Współrzędne od razu w pikselach nagrania (obszar: względem lewego górnego rogu; okno: obszar klienta, przeskalowany
/// tak jak robi to gfxcapture po zmianie rozmiaru okna – od lewego górnego rogu z zachowaniem proporcji).
/// </summary>
public sealed class InputLog : IDisposable
{
    public sealed record Click(double Clock, double X, double Y, int Button);
    public sealed record CursorSample(double Clock, double X, double Y, bool Visible, double Scale);
    public sealed record KeyPress(double Clock, string Text);
    /// <summary>2.1.1: systemowy kursor w nagraniu okna (Shape = numer w <see cref="Shapes"/>, −1 / Visible=false = nie rysować).</summary>
    public sealed record SysCursor(double Clock, double X, double Y, bool Visible, int Shape, double Scale);

    private readonly CaptureRegion _region;
    private readonly int _outW, _outH;
    private readonly bool _cursor, _keys, _sysCursor;
    private readonly List<SysCursor> _sys = new();
    public CursorShapes Shapes { get; } = new();
    public IReadOnlyList<SysCursor> SystemCursor { get { lock (_lock) return _sys.ToList(); } }
    private readonly AppSettings _settings;
    private readonly object _lock = new();
    private readonly List<Click> _clicks = new();
    private readonly List<CursorSample> _cursorSamples = new();
    private readonly List<KeyPress> _keyPresses = new();
    private readonly HashSet<int> _held = new();
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook, _keyHook;
    private HookProc? _mouseProc, _keyProc;
    private Timer? _cursorTimer;
    private volatile bool _stopped;

    public IReadOnlyList<Click> Clicks { get { lock (_lock) return _clicks.ToList(); } }
    public IReadOnlyList<CursorSample> CursorSamples { get { lock (_lock) return _cursorSamples.ToList(); } }
    public IReadOnlyList<KeyPress> Keys { get { lock (_lock) return _keyPresses.ToList(); } }
    public int OutputWidth => _outW;
    public int OutputHeight => _outH;

    /// <param name="cursorAndKeys">Tryb okna z efektami: zapisuj też kursor (podświetlenie) i klawisze (jak efekt klawiszy).</param>
    public InputLog(CaptureRegion region, int outW, int outH, AppSettings settings, bool cursorAndKeys)
    {
        _region = region;
        _outW = outW; _outH = outH;
        _settings = settings;
        _cursor = cursorAndKeys && settings.EffectCursor;
        _keys = cursorAndKeys && settings.EffectKeys;
        // 2.1.1: nagranie okna jest bez kursora Windows (rysowałby się też nad zasłaniającymi oknami) – kursor dorysowujemy sami
        _sysCursor = region.IsWindow && settings.ShowCursor;
    }

    public void Start()
    {
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            var hmod = GetModuleHandle(null);
            _mouseProc = MouseHook;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hmod, 0);
            if (_keys) { _keyProc = KeyHook; _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, hmod, 0); }
            ready.Set();
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
        }) { IsBackground = true, Name = "kliknięcia", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        ready.Wait(2000);
        if (_cursor || _sysCursor)
        {
            int period = Math.Max(8, 1000 / Math.Clamp(_settings.RecordFps, 5, 120));
            _cursorTimer = new Timer(_ => SampleCursor(), null, 0, period);
        }
    }

    /// <summary>Punkt ekranu (piksele fizyczne) → piksele nagrania; null = poza nagraniem.</summary>
    private (double X, double Y, double Scale)? Map(int sx, int sy)
    {
        if (!_region.IsWindow)
        {
            if (!TestNoOcclusionCheck && IsOwnWindow(sx, sy)) return null;
            double x = sx - _region.X, y = sy - _region.Y;
            return x < 0 || y < 0 || x >= _region.Width || y >= _region.Height ? null : (x, y, 1);
        }
        var w = WindowTarget.Refresh(_region.Window);
        if (w == null || w.Minimized || w.ClientWidth < 2 || w.ClientHeight < 2) return null;
        double s = Math.Min(_outW / (double)w.ClientWidth, _outH / (double)w.ClientHeight);
        double ox = (sx - w.Client.Left) * s, oy = (sy - w.Client.Top) * s;
        if (ox < 0 || oy < 0 || ox >= w.ClientWidth * s || oy >= w.ClientHeight * s) return null;
        // kliknięcie musi trafić w nagrywane okno (a nie w okno, które je zasłania)
        if (!TestNoOcclusionCheck)
        {
            var top = WindowFromPoint(new POINT { X = sx, Y = sy });
            if (top != IntPtr.Zero && GetAncestor(top, 2 /* GA_ROOT */) != _region.Window) return null;
        }
        return (ox, oy, s);
    }

    /// <summary>Kliknięcie w okno Nagrywarki (np. „Stop” na pasku) nie jest kliknięciem w nagranie.</summary>
    private static bool IsOwnWindow(int sx, int sy)
    {
        var top = WindowFromPoint(new POINT { X = sx, Y = sy });
        if (top == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(top, out var pid);
        return pid == Environment.ProcessId;
    }

    /// <summary>Do testów: okno testowe leży pod innymi oknami – bez sprawdzania, co jest na wierzchu.</summary>
    internal static bool TestNoOcclusionCheck;

    /// <summary>Do testów: prawdziwa mysz i klawiatura (użytkownika przy komputerze) nie trafiają do zapisu – tylko zdarzenia testowe.</summary>
    internal static bool TestIgnoreRealInput;

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_stopped && !TestIgnoreRealInput)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                double clock = AudioHub.Clock.Elapsed.TotalSeconds;
                int button = msg == WM_LBUTTONDOWN ? 0 : msg == WM_RBUTTONDOWN ? 1 : 2;
                int x = m.pt.X, y = m.pt.Y;
                // mapowanie (WindowFromPoint itp.) poza hakiem – hak ma oddać sterowanie natychmiast
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var p = Map(x, y);
                    if (p != null) lock (_lock) _clicks.Add(new Click(clock, p.Value.X, p.Value.Y, button));
                });
            }
        }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_stopped && !TestIgnoreRealInput)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool down = msg is 0x0100 or 0x0104, up = msg is 0x0101 or 0x0105;
            int vk = (int)k.vkCode;
            bool modifier = vk is 0x10 or 0xA0 or 0xA1 or 0x11 or 0xA2 or 0xA3 or 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C;
            // 2.1.1: nagrywanie okna – tylko klawisze wpisywane W TYM oknie (nie w innych programach: prywatność)
            if (!modifier && !KeyGoesToTarget()) { if (up) _held.Remove(vk); }
            else if (!modifier)
            {
                if (up) _held.Remove(vk);
                else if (down && _held.Add(vk))
                {
                    var text = RecordingEffects.DescribeKey(vk, _settings); // te same zasady prywatności co efekt na ekranie
                    if (text != null) lock (_lock) _keyPresses.Add(new KeyPress(AudioHub.Clock.Elapsed.TotalSeconds, text));
                }
            }
        }
        return CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    /// <summary>Do testów: okno „na pierwszym planie” zamiast prawdziwego (null = prawdziwe).</summary>
    internal static Func<IntPtr>? TestForeground;

    private bool KeyGoesToTarget()
    {
        if (!_region.IsWindow) return true;
        var fg = TestForeground?.Invoke() ?? GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (fg == _region.Window) return true;
        // okno potomne nagrywanego okna tak; jego osobne okna dialogowe nie (nie ma ich w nagraniu)
        return GetAncestor(fg, 2 /* GA_ROOT */) == _region.Window;
    }

    internal bool TestKeyHookAccepts() => KeyGoesToTarget();

    private double _lastX = double.NaN, _lastY = double.NaN;
    private bool _lastVisible;

    private void SampleCursor()
    {
        if (_stopped || TestIgnoreRealInput) return;
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci)) return;
        double clock = AudioHub.Clock.Elapsed.TotalSeconds;
        bool shown = (ci.flags & 1) != 0;
        var p = shown ? Map(ci.pt.X, ci.pt.Y) : null;
        bool visible = p != null;
        double x = p?.X ?? _lastX, y = p?.Y ?? _lastY;
        if (_sysCursor)
        {
            int shape = visible ? Shapes.IdFor(ci.hCursor) : -1;
            bool sv = visible && shape >= 0;
            if (sv != _sysLastVisible || shape != _sysLastShape || (sv && (x != _sysLastX || y != _sysLastY)))
            {
                _sysLastVisible = sv; _sysLastShape = shape; _sysLastX = x; _sysLastY = y;
                lock (_lock) _sys.Add(new SysCursor(clock, x, y, sv, shape, p?.Scale ?? 1));
            }
        }
        if (!_cursor) return;
        if (visible == _lastVisible && (!visible || (x == _lastX && y == _lastY))) return;
        _lastVisible = visible; _lastX = x; _lastY = y;
        double scale = (p?.Scale ?? 1) * MonitorScale(ci.pt.X, ci.pt.Y);
        lock (_lock) _cursorSamples.Add(new CursorSample(clock, x, y, visible, scale));
    }

    private double _sysLastX = double.NaN, _sysLastY = double.NaN;
    private bool _sysLastVisible;
    private int _sysLastShape = -2;

    private static double MonitorScale(int x, int y)
    {
        var mon = MonitorFromPoint(new POINT { X = x, Y = y }, 2);
        return GetDpiForMonitor(mon, 0, out var dx, out _) == 0 ? dx / 96.0 : 1;
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _cursorTimer?.Dispose();
        if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(1000);
        Thread.Sleep(30); // ostatnie mapowania kliknięć z puli wątków
    }

    public void Dispose() => Stop();

    // ---------- zapis kliknięć przy nagraniu (do płynnego przybliżenia w edytorze) ----------

    public const string ClicksFile = "klikniecia.json";

    public sealed record SavedClick(double T, double X, double Y, int B);
    public sealed record SavedClicks(int Width, int Height, List<SavedClick> Clicks);

    /// <summary>Czas nagrania = koniec filmu − (zegar na końcu − zegar zdarzenia) – tak samo wyrównany jest dźwięk.</summary>
    public static double VideoTime(double clock, double duration, double stopClock) => duration - (stopClock - clock);

    public void SaveClicks(string sessionDir, double duration, double stopClock)
    {
        var list = Clicks.Select(c => new SavedClick(Math.Round(VideoTime(c.Clock, duration, stopClock), 3), Math.Round(c.X, 1), Math.Round(c.Y, 1), c.Button))
            .Where(c => c.T >= 0 && c.T <= duration).ToList();
        try { File.WriteAllText(Path.Combine(sessionDir, ClicksFile), JsonSerializer.Serialize(new SavedClicks(_outW, _outH, list))); }
        catch (Exception ex) { Log.Write("kliknięcia: nie zapisano – " + ex.Message); }
    }

    public static SavedClicks? LoadClicks(string? sessionDir)
    {
        try
        {
            if (sessionDir == null) return null;
            var f = Path.Combine(sessionDir, ClicksFile);
            return File.Exists(f) ? JsonSerializer.Deserialize<SavedClicks>(File.ReadAllText(f)) : null;
        }
        catch { return null; }
    }

    // ---------- WinAPI ----------
    private const int WH_MOUSE_LL = 14, WH_KEYBOARD_LL = 13;
    private const int WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;
    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dpiX, out uint dpiY);

#if DEBUG
    /// <summary>Do testów: zdarzenia bez prawdziwej myszy i klawiatury (współrzędne ekranu).</summary>
    internal void TestClick(int sx, int sy, int button = 0)
    {
        var p = Map(sx, sy);
        if (p != null) lock (_lock) _clicks.Add(new Click(AudioHub.Clock.Elapsed.TotalSeconds, p.Value.X, p.Value.Y, button));
    }
    internal void TestCursor(int sx, int sy)
    {
        var p = Map(sx, sy);
        lock (_lock) _cursorSamples.Add(new CursorSample(AudioHub.Clock.Elapsed.TotalSeconds, p?.X ?? 0, p?.Y ?? 0, p != null, p?.Scale ?? 1));
    }
    /// <summary>Do testów: pozycja kursora systemowego (współrzędne ekranu) z kształtem z <see cref="Shapes"/>.</summary>
    internal void TestSysCursor(int sx, int sy, int shape)
    {
        var p = Map(sx, sy);
        lock (_lock) _sys.Add(new SysCursor(AudioHub.Clock.Elapsed.TotalSeconds, p?.X ?? 0, p?.Y ?? 0, p != null, shape, p?.Scale ?? 1));
    }
    internal void TestKey(string text) { lock (_lock) _keyPresses.Add(new KeyPress(AudioHub.Clock.Elapsed.TotalSeconds, text)); }
#endif
}
