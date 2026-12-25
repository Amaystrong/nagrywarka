using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nagrywarka;

/// <summary>Wywołania Win32 potrzebne do skrótów, okien nakładki i monitorów.</summary>
internal static class Native
{
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_NOREPEAT = 0x4000;

    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>Pełna ścieżka do Eksploratora (bez szukania explorer.exe w folderze programu / bieżącym).</summary>
    public static string ExplorerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    public static void AddExStyle(IntPtr hwnd, int flags)
    {
        var style = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style | (long)(uint)flags));
    }

    /// <summary>Okno nie trafia do nagrania (Windows 10 2004+). Na starszych systemach po prostu nic nie robi.</summary>
    public static void ExcludeFromCapture(IntPtr hwnd)
    {
        try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
    }
}

/// <summary>Monitor w pikselach fizycznych (współrzędne pulpitu wirtualnego).</summary>
/// <summary>Work* = obszar roboczy monitora (bez paska zadań).</summary>
public sealed record MonitorInfo(IntPtr Handle, string DeviceName, int Left, int Top, int Width, int Height,
    int WorkLeft, int WorkTop, int WorkRight, int WorkBottom)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;

    public static List<MonitorInfo> GetAll()
    {
        var list = new List<MonitorInfo>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            var info = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>(), szDevice = "" };
            if (Native.GetMonitorInfo(h, ref info))
            {
                var r = info.rcMonitor;
                var wa = info.rcWork;
                list.Add(new MonitorInfo(h, info.szDevice, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                    wa.Left, wa.Top, wa.Right, wa.Bottom));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
}

/// <summary>Zaznaczony obszar nagrywania w pikselach fizycznych (pulpit wirtualny).</summary>
public sealed record CaptureRegion(MonitorInfo Monitor, int X, int Y, int Width, int Height)
{
    /// <summary>Przesunięcie względem lewego górnego rogu monitora.</summary>
    public int MonitorOffsetX => X - Monitor.Left;
    public int MonitorOffsetY => Y - Monitor.Top;
    public int Right => X + Width;
    public int Bottom => Y + Height;
    /// <summary>1.9.0: nagrywanie jednego okna (Windows Graphics Capture) – uchwyt okna; Zero = obszar ekranu (ddagrab).</summary>
    public IntPtr Window { get; init; }
    public string WindowTitle { get; init; } = "";
    public bool IsWindow => Window != IntPtr.Zero;
}

/// <summary>Obiekt zadania Windows: procesy w nim giną razem z Nagrywarką (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE).</summary>
internal static class KillOnExitJob
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, int size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; // IO_COUNTERS
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    private static readonly Lazy<IntPtr> Job = new(() =>
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var info = new ExtendedLimits { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ };
        SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, ref info, System.Runtime.InteropServices.Marshal.SizeOf<ExtendedLimits>());
        return job;
    });

    public static void Add(Process p)
    {
        try { AssignProcessToJobObject(Job.Value, p.Handle); } catch { }
    }
}
