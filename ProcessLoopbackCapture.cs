using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Nagrywarka;

/// <summary>
/// 1.8.0: dźwięk tylko z jednej aplikacji (Windows „process loopback”, od Windows 10 2004 / build 19041).
/// Łapie proces razem z jego procesami potomnymi (przeglądarki grają z osobnego procesu „audio”).
/// Strumień jest ciągły: gdy aplikacja milczy, zamyka się albo jeszcze nie wystartowała – do pliku idzie cisza
/// wg zegara, więc obraz i dźwięk się nie rozjeżdżają. Gdy aplikacja wystartuje ponownie (nowy proces o tej samej
/// nazwie), nagrywanie podłącza się do niej samo.
/// </summary>
public sealed class ProcessLoopbackCapture : IWaveIn
{
    public static readonly int MinBuild = 19041;
    public static bool Supported => Environment.OSVersion.Version.Build >= MinBuild;

    /// <summary>Format stały (process loopback nie ma „formatu urządzenia”): 48 kHz, stereo, 32-bit float.</summary>
    public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    /// <summary>Nazwa programu (np. „chrome”) – po niej szukany jest proces przy starcie i po ponownym uruchomieniu.</summary>
    public string ProcessName { get; }
    /// <summary>Do logu / interfejsu: co się dzieje z aplikacją.</summary>
    public event Action<string>? Status;

    private Thread? _thread;
    private volatile bool _stop;
    private readonly Stopwatch _clock = new();
    private long _framesOut;

    public ProcessLoopbackCapture(string processName) => ProcessName = processName;
    /// <summary>Tylko testy: nagrywaj ten proces (np. własny), a nie szukaj po nazwie.</summary>
    internal int? TestPid { get; init; }

    public void StartRecording()
    {
        if (!Supported) throw new PlatformNotSupportedException("Dźwięk z jednej aplikacji wymaga Windows 10 w wersji 2004 lub nowszej.");
        _stop = false;
        _clock.Restart();
        _thread = new Thread(Run) { IsBackground = true, Name = "Dźwięk aplikacji", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void StopRecording() => _stop = true;

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(2000);
    }

    private void Run()
    {
        Exception? error = null;
        try
        {
            while (!_stop)
            {
                int? pid = TestPid is { } tp ? (AppAudio.IsAlive(tp) ? tp : null) : AppAudio.FindRootProcess(ProcessName);
                if (pid == null)
                {
                    Status?.Invoke($"{ProcessName}: nie działa – cisza, czekam na uruchomienie");
                    WaitWithSilence(() => TestPid is { } t2 ? AppAudio.IsAlive(t2) : AppAudio.FindRootProcess(ProcessName) != null, 1000);
                    continue;
                }
                Status?.Invoke($"{ProcessName}: nagrywam (proces {pid})");
                try { CaptureProcess(pid.Value); }
                catch (Exception ex) when (!_stop)
                {
                    Status?.Invoke($"{ProcessName}: przerwane ({ex.Message.Split('\n')[0]}) – ponawiam");
                    WaitWithSilence(() => false, 500);
                }
            }
        }
        catch (Exception ex) { error = ex; }
        RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
    }

    /// <summary>Dopisuje ciszę tak, by liczba ramek nadążała za zegarem (zostawia 20 ms zapasu na właściwe dane).</summary>
    private void PadSilence(int keepMs = 20)
    {
        long expected = (long)(_clock.Elapsed.TotalSeconds * WaveFormat.SampleRate) - WaveFormat.SampleRate * keepMs / 1000;
        long missing = expected - _framesOut;
        if (missing <= 0) return;
        int bytesPerFrame = WaveFormat.BlockAlign;
        while (missing > 0)
        {
            int frames = (int)Math.Min(missing, WaveFormat.SampleRate / 10);
            var buf = Zeros(frames * bytesPerFrame);
            _framesOut += frames;
            missing -= frames;
            DataAvailable?.Invoke(this, new WaveInEventArgs(buf, frames * bytesPerFrame));
        }
    }

    private byte[] _packet = Array.Empty<byte>();
    private byte[] _zeros = Array.Empty<byte>();
    /// <summary>Tablica zer o długości co najmniej n (nikt do niej nie pisze – ta sama dla kolejnych kawałków ciszy).</summary>
    private byte[] Zeros(int n) => _zeros.Length >= n ? _zeros : _zeros = new byte[Math.Max(n, 48000 * 8 / 10)];

    private void WaitWithSilence(Func<bool> until, int checkMs)
    {
        var sw = Stopwatch.StartNew();
        while (!_stop)
        {
            PadSilence(0);
            if (sw.ElapsedMilliseconds >= checkMs) { sw.Restart(); if (until()) return; }
            Thread.Sleep(10);
        }
    }

    private void CaptureProcess(int pid)
    {
        var client = Activate(pid);
        using var audioClient = new AudioClient(client);
        // pętla zwrotna procesu: tylko tryb współdzielony, z powiadamianiem zdarzeniem, format podany przez nas
        audioClient.Initialize(AudioClientShareMode.Shared,
            AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
            200_000, 0, WaveFormat, Guid.Empty);
        using var ev = new AutoResetEvent(false);
        audioClient.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
        var capture = audioClient.AudioCaptureClient;
        audioClient.Start();
        int bpf = WaveFormat.BlockAlign;
        var deadCheck = Stopwatch.StartNew();
        var sinceData = Stopwatch.StartNew();
        try
        {
            while (!_stop)
            {
                ev.WaitOne(50);
                int packet;
                while ((packet = capture.GetNextPacketSize()) > 0)
                {
                    IntPtr data = capture.GetBuffer(out int frames, out AudioClientBufferFlags flags);
                    // 1.8.1: jedna tablica na kolejne pakiety (odbiorcy kopiują dane od razu) – mniej śmieci w pamięci
                    int bytes = frames * bpf;
                    byte[] buf;
                    if ((flags & AudioClientBufferFlags.Silent) == 0)
                    {
                        if (_packet.Length < bytes) _packet = new byte[bytes];
                        buf = _packet;
                        Marshal.Copy(data, buf, 0, bytes);
                    }
                    else buf = Zeros(bytes);
                    capture.ReleaseBuffer(frames);
                    // po przerwie (aplikacja milczała) – najpierw brakująca cisza; przy ciągłym graniu bez dopełniania
                    // (inaczej różnica zegarów karty i komputera dawałaby co jakiś czas krótkie trzaski)
                    if (sinceData.ElapsedMilliseconds > 100) PadSilence(frames * 1000 / WaveFormat.SampleRate + 20);
                    sinceData.Restart();
                    _framesOut += frames;
                    DataAvailable?.Invoke(this, new WaveInEventArgs(buf, bytes));
                }
                if (sinceData.ElapsedMilliseconds > 100) PadSilence(); // aplikacja milczy – Windows wtedy nic nie przysyła
                if (deadCheck.ElapsedMilliseconds > 1000)
                {
                    deadCheck.Restart();
                    if (!AppAudio.IsAlive(pid)) { Status?.Invoke($"{ProcessName}: zamknięty – cisza, czekam na ponowne uruchomienie"); return; }
                }
            }
        }
        finally { try { audioClient.Stop(); } catch { } }
    }

    // ---- aktywacja „VAD\Process_Loopback” ----
    private const string VirtualDevice = "VAD\\Process_Loopback";
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams { public int ActivationType; public uint TargetProcessId; public int LoopbackMode; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob { public ushort vt; public ushort r1, r2, r3; public uint cbSize; public IntPtr pBlobData; }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateOperation { void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface); }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateCompletion { void ActivateCompleted(IActivateOperation op); }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class Completion : IActivateCompletion, IAgileObject
    {
        public readonly TaskCompletionSource<IAudioClient> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ActivateCompleted(IActivateOperation op)
        {
            try
            {
                op.GetActivateResult(out int hr, out object iface);
                if (hr < 0) Result.TrySetException(Marshal.GetExceptionForHR(hr) ?? new COMException("Aktywacja nie powiodła się", hr));
                else Result.TrySetResult((IAudioClient)iface);
            }
            catch (Exception ex) { Result.TrySetException(ex); }
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid, IntPtr activationParams, IActivateCompletion handler, out IActivateOperation op);

    private static IAudioClient Activate(int pid)
    {
        var p = new ActivationParams { ActivationType = 1 /* PROCESS_LOOPBACK */, TargetProcessId = (uint)pid, LoopbackMode = 0 /* z potomnymi */ };
        IntPtr pParams = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParams>());
        IntPtr pVar = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(p, pParams, false);
            Marshal.StructureToPtr(new PropVariantBlob { vt = 65 /* VT_BLOB */, cbSize = (uint)Marshal.SizeOf<ActivationParams>(), pBlobData = pParams }, pVar, false);
            var done = new Completion();
            ActivateAudioInterfaceAsync(VirtualDevice, IID_IAudioClient, pVar, done, out var op);
            if (!done.Result.Task.Wait(5000)) throw new TimeoutException("Windows nie odpowiedział na prośbę o dźwięk aplikacji.");
            GC.KeepAlive(op);
            return done.Result.Task.Result;
        }
        finally
        {
            Marshal.FreeHGlobal(pVar);
            Marshal.FreeHGlobal(pParams);
        }
    }
}

/// <summary>Aplikacje grające teraz dźwięk (sesje audio Windows) i drzewo procesów.</summary>
public static class AppAudio
{
    public sealed record App(string ProcessName, string Title, string? ExePath, int RootPid);

    /// <summary>Aplikacje z aktywną sesją dźwięku na domyślnym urządzeniu (bez „dźwięków systemowych” i bez Nagrywarki).</summary>
    public static List<App> Playing(bool activeOnly = true)
    {
        var list = new List<App>();
        try
        {
            using var en = new MMDeviceEnumerator();
            using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = dev.AudioSessionManager.Sessions;
            var tree = Snapshot();
            int self = Environment.ProcessId;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (s.IsSystemSoundsSession) continue;
                if (activeOnly && s.State != AudioSessionState.AudioSessionStateActive) continue;
                int pid = (int)s.GetProcessID;
                if (pid == 0 || pid == self) continue;
                int root = RootOf(pid, tree);
                if (!tree.TryGetValue(root, out var info)) continue;
                var name = Path.GetFileNameWithoutExtension(info.Exe);
                if (list.Any(a => a.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                string? path = null, title = null;
                try
                {
                    using var pr = Process.GetProcessById(root);
                    path = pr.MainModule?.FileName;
                    title = pr.MainModule?.FileVersionInfo.FileDescription;
                }
                catch { }
                list.Add(new App(name, string.IsNullOrWhiteSpace(title) ? name : title!, path, root));
            }
        }
        catch { }
        return list.OrderBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Najstarszy przodek o tej samej nazwie (przeglądarka: główny chrome.exe, nie proces „audio”).</summary>
    public static int? FindRootProcess(string processName)
    {
        var tree = Snapshot();
        var candidates = tree.Where(kv => Path.GetFileNameWithoutExtension(kv.Value.Exe).Equals(processName, StringComparison.OrdinalIgnoreCase))
            .Select(kv => RootOf(kv.Key, tree)).Distinct().ToList();
        return candidates.Count == 0 ? null : candidates.Min();
    }

    public static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; }
    }

    internal static int RootOf(int pid, Dictionary<int, (int Parent, string Exe)> tree)
    {
        int cur = pid;
        for (int guard = 0; guard < 64 && tree.TryGetValue(cur, out var me); guard++)
        {
            if (!tree.TryGetValue(me.Parent, out var parent) || me.Parent == cur ||
                !parent.Exe.Equals(me.Exe, StringComparison.OrdinalIgnoreCase)) break;
            cur = me.Parent;
        }
        return cur;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    internal static Dictionary<int, (int Parent, string Exe)> Snapshot()
    {
        var d = new Dictionary<int, (int, string)>();
        IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return d;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref e))
                do d[(int)e.th32ProcessID] = ((int)e.th32ParentProcessID, e.szExeFile); while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }
        return d;
    }
}
