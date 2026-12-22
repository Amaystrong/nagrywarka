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

    private AudioRecorder(IWaveIn capture, string path, string name)
    {
        _capture = capture;
        FilePath = path;
        Name = name;
        _writer = new WaveFileWriter(path, capture.WaveFormat);
        _capture.DataAvailable += (_, e) =>
        {
            lock (_lock) _writer?.Write(e.Buffer, 0, e.BytesRecorded);
        };
        _capture.RecordingStopped += (_, _) =>
        {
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
        return new AudioRecorder(cap, path, $"dźwięk aplikacji {app}");
    }

    public static AudioRecorder Microphone(string path)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        return new AudioRecorder(new WasapiCapture(device), path, "mikrofon") { Kind = AudioTracks.Mic };
    }

    /// <summary>Tylko testy: nagrywanie ze sztucznego źródła.</summary>
    internal static AudioRecorder FromCapture(IWaveIn capture, string path, string name, string kind) => new(capture, path, name) { Kind = kind };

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
