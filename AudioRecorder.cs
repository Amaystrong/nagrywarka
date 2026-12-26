using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Nagrywarka;

/// <summary>
/// Nagrywa dźwięk przez WASAPI do pliku WAV: dźwięk systemu (loopback) albo mikrofon.
/// </summary>
public sealed class AudioRecorder : IDisposable
{
    private readonly IWaveIn _capture;
    private WaveFileWriter? _writer;
    private readonly object _lock = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Loopback WASAPI nie dostarcza danych, gdy nic nie gra -> w pliku byłyby dziury i rozjechana synchronizacja.
    // Dlatego w tle odtwarzamy ciszę na tym samym urządzeniu (sztuczka znana z OBS/ShareX).
    private WasapiOut? _silence;

    public string FilePath { get; }
    public string Name { get; }
    /// <summary>Rodzaj ścieżki w nagraniu (AudioTracks.System / Mic).</summary>
    public string Kind { get; private init; } = AudioTracks.System;
    /// <summary>2.2.0: aplikacja, z której jest dźwięk (null = cały komputer / mikrofon).</summary>
    public string? App { get; private init; }
    /// <summary>2.2.0: wzmocnienie po ściszeniu aplikacji („bez odsłuchu”).</summary>
    public SafeGain Gain { get; } = new();
    /// <summary>2.2.0: poziom do paska – z próbek zapisywanych do pliku.</summary>
    public AudioMeter Meter { get; } = new();

    private AudioRecorder(IWaveIn capture, string path, string name)
    {
        _capture = capture;
        FilePath = path;
        Name = name;
        _writer = new WaveFileWriter(path, capture.WaveFormat);
        // aplikacja zamknięta / przerwane przechwytywanie → „nie nagrywa”; znowu gra → w porządku
        if (capture is ProcessLoopbackCapture plc)
            plc.Status += m => Meter.Fail(m.Contains("nagrywam") ? null : m.Contains("zamknięty") || m.Contains("nie działa") ? "aplikacja zamknięta" : m.Contains("przerwane") ? "przerwane" : null);
        var wf = capture.WaveFormat;
        bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat ||
            (wf is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        bool is16 = !isFloat && wf.BitsPerSample == 16;
        _capture.DataAvailable += (_, e) =>
        {
            int n = e.BytesRecorded;
            if (isFloat && wf.BitsPerSample == 32)
            {
                var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, n - n % 4));
                if (!Gain.Idle) Gain.Process(f, wf.Channels, wf.SampleRate);
                Meter.Feed(AudioMeter.Peak(f));
            }
            else if (is16) Meter.Feed(AudioMeter.Peak(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, n - n % 2))));
            else Meter.Feed(1);
            lock (_lock) { _writer?.Write(e.Buffer, 0, n); _bytes += n; }
        };
        _capture.RecordingStopped += (_, a) =>
        {
            if (a.Exception != null) Meter.Fail("błąd: " + a.Exception.Message.Split('\n')[0]);
            lock (_lock)
            {
                _writer?.Dispose();
                _writer = null;
            }
            _stopped.TrySetResult();
        };
    }

    public static AudioRecorder SystemAudio(string path)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var rec = new AudioRecorder(new WasapiLoopbackCapture(device), path, "dźwięk systemu");
        try
        {
            rec._silence = new WasapiOut(device, AudioClientShareMode.Shared, false, 100);
            rec._silence.Init(new SilenceProvider(device.AudioClient.MixFormat));
        }
        catch
        {
            rec._silence?.Dispose();
            rec._silence = null;
        }
        return rec;
    }

    /// <summary>1.8.0: dźwięk jednej aplikacji; bez obsługi w Windows (przed 2004) – cały komputer.</summary>
    public static AudioRecorder SystemAudioFor(string path, string app, Action<string>? log = null)
    {
        if (string.IsNullOrEmpty(app)) return SystemAudio(path);
        if (!ProcessLoopbackCapture.Supported)
        {
            log?.Invoke("dźwięk aplikacji: ta wersja Windows tego nie obsługuje – nagrywam cały komputer");
            return SystemAudio(path);
        }
        var cap = new ProcessLoopbackCapture(app);
        if (log != null) cap.Status += log;
        return new AudioRecorder(cap, path, $"dźwięk aplikacji {app}") { App = app };
    }

    public static AudioRecorder Microphone(string path)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        return new AudioRecorder(new WasapiCapture(device), path, "mikrofon") { Kind = AudioTracks.Mic };
    }

    /// <summary>Tylko testy: nagrywanie ze sztucznego źródła.</summary>
    internal static AudioRecorder FromCapture(IWaveIn capture, string path, string name, string kind, string? app = null) => new(capture, path, name) { Kind = kind, App = app };

    public void Start()
    {
        _silence?.Play();
        _capture.StartRecording();
    }

    public async Task StopAsync()
    {
        try { _capture.StopRecording(); } catch { _stopped.TrySetResult(); }
        await Task.WhenAny(_stopped.Task, Task.Delay(3000));
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
        }
        try { _silence?.Stop(); } catch { }
    }

    private long _bytes;
    internal string DebugFormat => $"{_capture.WaveFormat.Encoding} {_capture.WaveFormat.BitsPerSample} bit {_capture.WaveFormat.Channels} kan.";
    /// <summary>Ile sekund już zapisano (w trakcie nagrywania).</summary>
    public double DurationSecondsLive() { lock (_lock) return (double)_bytes / _capture.WaveFormat.AverageBytesPerSecond; }

    /// <summary>Długość zapisanego pliku WAV w sekundach (0, gdy pusty lub nie istnieje).</summary>
    public double DurationSeconds()
    {
        try
        {
            using var reader = new WaveFileReader(FilePath);
            return reader.TotalTime.TotalSeconds;
        }
        catch { return 0; }
    }

    public void Dispose()
    {
        try { _capture.Dispose(); } catch { }
        try { _silence?.Dispose(); } catch { }
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
