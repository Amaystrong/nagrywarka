using System.Diagnostics;
using System.Globalization;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Nagrywarka;

/// <summary>
/// „Powtórka” – w tle cały czas nagrywa ostatnie N sekund ekranu (+ dźwięk), żeby jednym skrótem zapisać to,
/// co właśnie się stało.
///  - obraz: FFmpeg ddagrab (cały monitor) → enkoder sprzętowy → segmenty 2 s w pierścieniu na dysku (%TEMP%\Nagrywarka\powtorka),
///  - dźwięk: WASAPI (system + mikrofon wg ustawień) do pierścieniowego bufora w pamięci, zsynchronizowanego zegarem z obrazem,
///  - zapis: segmenty z ostatnich N s → sklejenie i dokładne przycięcie do N s, zmiksowanie dźwięku → plik MP4 do edytora.
/// Nakładki Nagrywarki są wykluczone z przechwytywania (WDA_EXCLUDEFROMCAPTURE), więc nie trafiają do powtórki.
/// </summary>
public sealed class ReplayBuffer : IDisposable
{
    private const double SegmentSeconds = 2;
    public static string Dir => Path.Combine(TempFiles.Root, "powtorka");

    private readonly AppSettings _settings;
    private static Stopwatch _clock => AudioHub.Clock; // wspólny zegar obrazu i dźwięku (1.8.1: jeden dla całego programu)
    private Process? _ffmpeg;
    private double _videoStart;          // czas zegara (s), gdy FFmpeg dostarczył pierwszą klatkę
    private readonly List<IRingHolder> _audio = new(); // 1.8.1: dźwięk komputera ze wspólnego bufora (AudioHub)
    private bool _stopping;
    private int _restarts;
    private string _encoder = "";
    private int _wrap;
    private MonitorInfo? _monitor;

    public bool Running => _ffmpeg is { HasExited: false };
    public string Status { get; private set; } = "wyłączona";
    public event Action? StatusChanged;

    public ReplayBuffer(AppSettings settings)
    {
        _settings = settings;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
    }

    // ---------- start / stop ----------

    private readonly SemaphoreSlim _gate = new(1, 1); // start / stop nigdy równocześnie

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try { await StartCoreAsync(); }
        finally { _gate.Release(); }
    }

    private async Task StartCoreAsync()
    {
        _stopping = false;
        await StopInternalAsync();
        if (!FFmpeg.Available) { SetStatus("brak FFmpeg"); return; }
        try
        {
            if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
        }
        catch { }
        Directory.CreateDirectory(Dir);

        _monitor = MonitorUnderCursor();
        var dxgi = ScreenRecorder.FindDxgiOutput(_monitor.Handle);
        if (dxgi == null) { SetStatus("nie znaleziono monitora"); Log.Write("powtórka: brak wyjścia DXGI"); return; }
        _wrap = (int)Math.Ceiling(Math.Clamp(_settings.ReplaySeconds, 5, 300) / SegmentSeconds) + 4; // długość + zapas

        // kolejne enkodery: NVIDIA → AMD → Intel → procesor
        foreach (var (name, args) in Strategies(dxgi.Value))
        {
            if (await TryStartAsync(args))
            {
                _encoder = name;
                break;
            }
        }
        if (!Running) { SetStatus("nie udało się uruchomić"); Log.Write("powtórka: żaden enkoder nie zadziałał"); return; }

        // dźwięk do bufora w pamięci (system / mikrofon wg ustawień)
        double keep = _settings.ReplaySeconds + 6; // długość + zapas na opóźnienie zapisu
        foreach (var a in AudioFor(_settings, keep)) _audio.Add(a);

        _restarts = 0;
        SetStatus($"aktywna ({_settings.ReplaySeconds} s, {_encoder})");
        Log.Write($"powtórka: start {_monitor.Width}x{_monitor.Height}, {_encoder}, pierścień {_wrap} × {SegmentSeconds} s, dźwięk {_audio.Count}");
    }

    /// <summary>
    /// Źródła dźwięku powtórki: dźwięk komputera ze wspólnego bufora (ten sam, z którego korzysta powtórka dźwięku –
    /// jedno przechwytywanie zamiast dwóch), mikrofon – własny bufor.
    /// </summary>
    internal static List<IRingHolder> AudioFor(AppSettings s, double keep)
    {
        var list = new List<IRingHolder>();
        if (s.RecordSystemAudio)
        {
            try { list.Add(AudioHub.AcquireSystem(s.SystemAudioApp, keep, "powtórka")); }
            catch (Exception ex) { Log.Write("powtórka: dźwięk pominięty – " + ex.Message); }
        }
        if (s.RecordMicrophone)
        {
            AudioRing? a = null;
            try { a = AudioHub.TestMicFactory?.Invoke(_clock, keep) ?? AudioRing.Microphone(_clock, keep); a.Start(); list.Add(new OwnedRing(a)); }
            catch (Exception ex) { a?.Dispose(); Log.Write("powtórka: mikrofon pominięty – " + ex.Message); }
        }
        return list;
    }

    private IEnumerable<(string Name, List<string> Args)> Strategies((int Adapter, int Output) dxgi)
    {
        var grab = $"ddagrab=output_idx={dxgi.Output}:framerate=30:draw_mouse=1";
        List<string> Common(string filter, params string[] enc)
        {
            var a = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1",
                "-init_hw_device", $"d3d11va=dda:{dxgi.Adapter}", "-filter_hw_device", "dda",
                "-filter_complex", filter + "[v]", "-map", "[v]",
            };
            a.AddRange(enc);
            a.AddRange(new[]
            {
                "-g", "60", "-force_key_frames", "expr:gte(t,n_forced*2)",
                "-f", "segment", "-segment_time", SegmentSeconds.ToString(CultureInfo.InvariantCulture),
                "-segment_wrap", _wrap.ToString(), "-reset_timestamps", "1",
                "-segment_list_size", (_wrap * 2).ToString(), // lista nie rośnie bez końca przy wielogodzinnej pracy w tle
                "-segment_list", Path.Combine(Dir, "lista.csv"), "-segment_list_type", "csv",
                "-segment_format", "mpegts", Path.Combine(Dir, "seg_%03d.ts"),
            });
            return a;
        }
        // jakość: CQ 23 z limitem ~20 Mb/s – dla nagrań ekranu zwykle 2–8 Mb/s
        yield return ("NVENC", Common(grab, "-c:v", "h264_nvenc", "-preset", "p4", "-tune", "ll", "-rc", "vbr", "-cq", "23", "-b:v", "0", "-maxrate", "20M", "-bufsize", "40M", "-delay", "0", "-profile:v", "high"));
        // -tune ll: bez kolejki „lookahead” – FFmpeg zużywa ok. 120 MB zamiast ~280 MB pamięci, jakość dla ekranu praktycznie ta sama;
        // -delay 0: bez kolejki klatek w enkoderze → dokładny zegar
        yield return ("AMD", Common(grab + ",hwdownload,format=bgra", "-c:v", "h264_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", "12M", "-maxrate", "20M", "-pix_fmt", "nv12"));
        yield return ("Intel", Common(grab + ",hwdownload,format=bgra", "-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "25", "-pix_fmt", "nv12"));
        yield return ("CPU", Common(grab + ",hwdownload,format=bgra", "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-crf", "26", "-pix_fmt", "yuv420p"));
    }

    private async Task<bool> TryStartAsync(List<string> args)
    {
        foreach (var f in Directory.GetFiles(Dir)) { try { File.Delete(f); } catch { } }
        var p = new Process { StartInfo = FFmpeg.StartInfo(FFmpeg.FfmpegPath!, args, redirectStdin: true), EnableRaisingEvents = true };
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null && e.Data.StartsWith("frame=") && int.TryParse(e.Data.AsSpan(6), out var n) && n > 0 && !first.Task.IsCompleted)
            {
                // pierwsza klatka ≈ chwila startu strumienia (ze zgłoszeniem co ~0,5 s – odejmujemy czas tych klatek)
                // korekta zmierzona testem błysk/pik (NVENC z -tune ll i -delay 0)
                _videoStart = _clock.Elapsed.TotalSeconds - n / 30.0 + 0.05;
                first.TrySetResult(true);
            }
        };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (errors) errors.Add(e.Data); };
        p.Exited += (_, _) => { first.TrySetResult(false); OnFfmpegExited(p); };
        try { p.Start(); } catch (Exception ex) { Log.Write("powtórka: " + ex.Message); return false; }
        KillOnExitJob.Add(p); // FFmpeg nie zostanie w tle, nawet gdy Nagrywarka padnie
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        _ffmpeg = p;
        var done = await Task.WhenAny(first.Task, Task.Delay(8000));
        if (done == first.Task && first.Task.Result && !p.HasExited) return true;
        _ffmpeg = null;
        try { if (!p.HasExited) p.Kill(true); p.WaitForExit(2000); } catch { }
        lock (errors) Log.Write("powtórka: enkoder nie działa – " + string.Join(" | ", errors.TakeLast(2)));
        p.Dispose();
        return false;
    }

    /// <summary>FFmpeg padł (np. zmiana trybu ekranu) – uruchom ponownie (z przerwą, maks. kilka razy pod rząd).</summary>
    private void OnFfmpegExited(Process p)
    {
        if (_stopping || p != _ffmpeg) return;
        _ffmpeg = null;
        SetStatus("wznawianie…");
        if (++_restarts > 5) { SetStatus("zatrzymana (błąd)"); Log.Write("powtórka: za dużo restartów"); return; }
        Log.Write("powtórka: FFmpeg zakończył się – restart");
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(3000);
            if (!_stopping) await StartAsync();
        });
    }

    private System.Windows.Threading.DispatcherTimer? _displayDebounce;

    /// <summary>Zmiana rozdzielczości / podłączenie albo odłączenie monitora → bufor od nowa.</summary>
    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (_stopping || _ffmpeg == null) return;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _displayDebounce?.Stop();
            _displayDebounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _displayDebounce.Tick += async (_, _) => { _displayDebounce!.Stop(); Log.Write("powtórka: zmiana ekranu – restart"); if (!_stopping) await StartAsync(); };
            _displayDebounce.Start();
        });
    }

    public async Task StopAsync()
    {
        _stopping = true;
        await _gate.WaitAsync();
        try { await StopInternalAsync(); }
        finally { _gate.Release(); }
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { }
        SetStatus("wyłączona");
    }

    private async Task StopInternalAsync()
    {
        var p = _ffmpeg;
        _ffmpeg = null;
        if (p != null)
        {
            try
            {
                await p.StandardInput.WriteAsync("q");
                await p.StandardInput.FlushAsync();
                if (!await Task.Run(() => p.WaitForExit(3000))) p.Kill(true);
            }
            catch { try { p.Kill(true); } catch { } }
            p.Dispose();
        }
        foreach (var a in _audio) a.Dispose();
        _audio.Clear();
    }

    private void SetStatus(string s)
    {
        Status = s;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StatusChanged?.Invoke());
    }

    private static MonitorInfo MonitorUnderCursor()
    {
        var all = MonitorInfo.GetAll();
        var p = System.Windows.Forms.Cursor.Position;
        return all.FirstOrDefault(m => p.X >= m.Left && p.X < m.Right && p.Y >= m.Top && p.Y < m.Bottom) ?? all.First();
    }

    // ---------- zapis ostatnich N sekund ----------

    /// <summary>Zapisuje ostatnie <paramref name="seconds"/> s do nowej sesji. Zwraca (plik, sesja). Bufor nagrywa dalej.</summary>
    public async Task<(string File, string Session)> SaveAsync(double seconds)
    {
        // w trakcie zapisu restart bufora (zmiana ekranu, dźwięku, padnięty FFmpeg) czeka – nie wyczyści dźwięku ani plików
        await _gate.WaitAsync();
        string? session = null;
        try { return await SaveCoreAsync(seconds, s => session = s); }
        catch
        {
            if (session != null) TempFiles.DeleteSession(session); // nieudany zapis nie zostawia folderu na dysku
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task<(string File, string Session)> SaveCoreAsync(double seconds, Action<string> sessionCreated)
    {
        if (!Running) throw new InvalidOperationException("Powtórka nie jest włączona.");
        double nowStream = _clock.Elapsed.TotalSeconds - _videoStart;

        // zakończone segmenty z listy + bieżący (częściowo zapisany – też da się go odczytać)
        var entries = new List<(string File, double Start, double End)>();
        var listPath = Path.Combine(Dir, "lista.csv");
        string[] lines;
        try
        {
            using var fs = new FileStream(listPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            lines = sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch { lines = Array.Empty<string>(); }
        foreach (var line in lines)
        {
            var parts = line.Trim().Split(',');
            if (parts.Length >= 3 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var e))
                entries.Add((Path.Combine(Dir, parts[0]), s, e));
        }
        // nazwy w pierścieniu się powtarzają – zostaje tylko najnowsze wystąpienie każdego pliku
        entries = entries.GroupBy(x => x.File).Select(g => g.Last()).OrderBy(x => x.Start).ToList();
        double lastEnd = entries.Count > 0 ? entries[^1].End : 0;
        int lastIdx = entries.Count > 0 ? int.Parse(Path.GetFileNameWithoutExtension(entries[^1].File)[4..]) : -1;
        var current = Path.Combine(Dir, $"seg_{(lastIdx + 1) % _wrap:000}.ts");
        // ten plik w liście to najstarszy wpis z poprzedniego okrążenia – jest już nadpisywany bieżącym segmentem
        entries.RemoveAll(x => x.File == current);
        if (File.Exists(current) && new FileInfo(current).Length > 0)
            entries.Add((current, lastEnd, nowStream));

        double from = nowStream - seconds - 4; // zapas: dokładne przycięcie i tak liczy się od faktycznego końca obrazu
        var use = entries.Where(x => x.End > from && File.Exists(x.File)).ToList();
        if (use.Count == 0) throw new InvalidOperationException("Bufor powtórki jest jeszcze pusty – spróbuj za chwilę.");

        var session = TempFiles.NewSession();
        sessionCreated(session);
        // kopie segmentów (pierścień nadpisuje pliki w trakcie)
        var copies = new List<string>();
        for (int i = 0; i < use.Count; i++)
        {
            var dst = Path.Combine(session, $"p{i:000}.ts");
            using (var src = new FileStream(use[i].File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var outF = File.Create(dst))
                await src.CopyToAsync(outF);
            copies.Add(dst);
        }
        var concat = Path.Combine(session, "lista.txt");
        await File.WriteAllLinesAsync(concat, copies.Select(c => $"file '{c.Replace("\\", "/").Replace("'", "'\\''")}'"));

        // faktyczny koniec obrazu = początek pierwszego segmentu + długość sklejenia (ostatni segment bywa krótszy)
        double s0 = use[0].Start;
        double joined;
        try
        {
            // faktyczne długości kopii (lista CSV bywa przesunięta o ułamek sekundy)
            var durs = await Task.WhenAll(copies.Select(c => FFmpeg.GetDurationAsync(c)));
            joined = durs.Sum();
        }
        catch { joined = nowStream - s0; }
        double end = s0 + joined;
        double start = Math.Max(s0, end - seconds);
        double len = end - start;
        Log.Write($"powtórka: teraz {nowStream:0.00} s strumienia, segmenty {string.Join(" ", use.Select(u => $"{Path.GetFileName(u.File)}[{u.Start:0.0}-{u.End:0.0}]"))}, sklejone {joined:0.00} s → {start:0.00}–{end:0.00}");

        // dźwięk dokładnie z tego samego przedziału (zegar wspólny z obrazem)
        var wavs = new List<string>();
        var kinds = new List<string>();
        for (int i = 0; i < _audio.Count; i++)
        {
            var w = Path.Combine(session, $"dzwiek{i}.wav");
            var ring = _audio[i].Ring;
            if (ring.Export(w, _videoStart + start, _videoStart + end)) { wavs.Add(w); kinds.Add(_audio[i].Kind); }
        }

        var output = Path.Combine(session, "nagranie.mp4");
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error",
            "-f", "concat", "-safe", "0", "-ss", FFmpeg.Inv(start - s0, "0.000"), "-t", FFmpeg.Inv(len, "0.000"), "-i", concat };
        foreach (var w in wavs) args.AddRange(new[] { "-i", w });
        args.AddRange(new[] { "-map", "0:v:0" });
        AudioTracks.AddMux(args, wavs.Select((w, i) => (i + 1, kinds[i])).ToList()); // 1.8.0: mix + osobne ścieżki
        // dokładne cięcie = ponowne kodowanie (krótkie – kilka sekund na NVENC)
        args.AddRange(_encoder switch
        {
            "NVENC" => new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0" },
            "AMD" => new[] { "-c:v", "h264_amf", "-quality", "quality", "-rc", "cqp", "-qp_i", "19", "-qp_p", "19", "-pix_fmt", "nv12" },
            "Intel" => new[] { "-c:v", "h264_qsv", "-global_quality", "20", "-pix_fmt", "nv12" },
            _ => new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p" },
        });
        args.AddRange(new[] { "-t", FFmpeg.Inv(len, "0.000"), "-movflags", "+faststart", output });
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args);
        foreach (var c in copies) { try { File.Delete(c); } catch { } }
        if (r.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException("Nie udało się zapisać powtórki.\n" + r.StdErr.Trim());
        Log.Write($"powtórka: zapisano {len:0.00} s ({use.Count} segm., dźwięk {wavs.Count}) → {output}");
        return (output, session);
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        _stopping = true;
        try { _ffmpeg?.Kill(true); } catch { }
        foreach (var a in _audio) a.Dispose();
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { }
    }
}

/// <summary>
/// Dźwięk WASAPI w pierścieniowym buforze w pamięci: kawałki ze znacznikiem czasu wspólnego zegara.
/// Loopback dostaje w tle odtwarzaną ciszę, żeby strumień był ciągły (jak w AudioRecorder).
/// 1.8.1: dane w jednej stałej tablicy (długość + 4 s zapasu) zamiast tysięcy małych – stałe, przewidywalne zużycie pamięci
/// (1 min ≈ 12 MB, 5 min ≈ 58 MB przy 48 kHz stereo); zapis do WAV strumieniowo, bez kopii całości w pamięci.
/// </summary>
internal sealed class AudioRing : IDisposable
{
    /// <summary>Rodzaj ścieżki w zapisie (AudioTracks.System / Mic).</summary>
    public string Kind { get; init; } = AudioTracks.System;

    private readonly IWaveIn _capture;
    private readonly Stopwatch _clock;
    private double _keep;
    /// <summary>
    /// Odcinki ciągłego strumienia: od położenia Start (bajty od początku, rośnie bez końca) czas zegara T0; dalej czas = T0 + bajty / tempo.
    /// Czas liczony z liczby próbek, nie z chwili nadejścia paczki – paczki przychodzą seriami (system oddaje kilka naraz),
    /// więc znacznik „teraz” każdej z nich pływał o dziesiątki ms. T0 = najwcześniejsza możliwa chwila (dane nie przychodzą przed
    /// zagraniem). Nowy odcinek tylko po prawdziwej przerwie (dane spóźnione o > 0,25 s).
    /// </summary>
    private readonly List<(long Start, double T0)> _segments = new();
    private byte[] _buf = Array.Empty<byte>();
    private long _writePos; // ile bajtów przyszło od startu; dane z [_writePos - _buf.Length, _writePos) są w _buf
    private const double Headroom = 4; // s zapasu: zapis do pliku czyta bez blokady, a nowe dane nie nadpisują czytanego
    private readonly object _lock = new();
    private WasapiOut? _silence;
    /// <summary>Format w buforze: 32-bit float z WASAPI zamieniany na 16-bit PCM (połowa pamięci, jakość jak na płycie CD).</summary>
    public WaveFormat Format { get; }
    private readonly bool _toPcm16;

    internal AudioRing(IWaveIn capture, Stopwatch clock, double keepSeconds)
    {
        _capture = capture;
        _clock = clock;
        _keep = keepSeconds;
        var src = capture.WaveFormat;
        _toPcm16 = src.Encoding == WaveFormatEncoding.IeeeFloat && src.BitsPerSample == 32
            || src is WaveFormatExtensible { SubFormat: var sf } && sf == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT && src.BitsPerSample == 32;
        Format = _toPcm16 ? new WaveFormat(src.SampleRate, 16, src.Channels) : src;
        _capture.RecordingStopped += (_, e) => { if (!_disposed) Stopped?.Invoke(e.Exception); };
        Resize();
        _capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded <= 0) return;
            double now = _clock.Elapsed.TotalSeconds;
            int len = _toPcm16 ? e.BytesRecorded / 2 : e.BytesRecorded;
            len -= len % Format.BlockAlign;
            if (len <= 0) return;
            double dur = len / (double)Format.AverageBytesPerSecond;
            lock (_lock)
            {
                if (len > _buf.Length) return;
                long pos = _writePos;
                int at = (int)(pos % _buf.Length);
                for (int done = 0; done < len;)
                {
                    int n = Math.Min(len - done, _buf.Length - at);
                    if (_toPcm16)
                    {
                        // 32-bit float → 16-bit PCM prosto do bufora (bez tymczasowych tablic)
                        for (int i = 0; i < n / 2; i++)
                        {
                            float f = BitConverter.ToSingle(e.Buffer, (done / 2 + i) * 4);
                            short v = (short)Math.Clamp((int)Math.Round(f * 32767f), short.MinValue, short.MaxValue);
                            _buf[at + i * 2] = (byte)v;
                            _buf[at + i * 2 + 1] = (byte)(v >> 8);
                        }
                    }
                    else Buffer.BlockCopy(e.Buffer, done, _buf, at, n);
                    done += n;
                    at = 0;
                }
                _writePos += len;
                double bps = Format.AverageBytesPerSecond;
                if (_segments.Count == 0) _segments.Add((pos, now - dur));
                else
                {
                    var (st, t0) = _segments[^1];
                    double cand = now - (_writePos - st) / bps;
                    if (cand - t0 > 0.25) _segments.Add((pos, now - dur)); // przerwa w dostawie danych
                    else if (cand < t0) _segments[^1] = (st, cand);
                }
                Prune();
            }
        };
    }

    public static AudioRing SystemAudio(Stopwatch clock, double keep)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var ring = new AudioRing(new WasapiLoopbackCapture(device), clock, keep);
        try
        {
            ring._silence = new WasapiOut(device, AudioClientShareMode.Shared, false, 100);
            ring._silence.Init(new SilenceProvider(device.AudioClient.MixFormat));
        }
        catch { ring._silence?.Dispose(); ring._silence = null; }
        return ring;
    }

    /// <summary>1.8.0: dźwięk jednej aplikacji (bez obsługi w Windows – cały komputer).</summary>
    public static AudioRing SystemAudioFor(Stopwatch clock, double keep, string app)
    {
        if (string.IsNullOrEmpty(app) || !ProcessLoopbackCapture.Supported) return SystemAudio(clock, keep);
        var cap = new ProcessLoopbackCapture(app);
        cap.Status += m => Log.Write("powtórka: " + m);
        return new AudioRing(cap, clock, keep);
    }

    public static AudioRing Microphone(Stopwatch clock, double keep)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        return new AudioRing(new WasapiCapture(device), clock, keep) { Kind = AudioTracks.Mic };
    }

    public void Start()
    {
        _silence?.Play();
        _capture.StartRecording();
    }

    /// <summary>1.8.1: przechwytywanie samo się zatrzymało (np. odłączone urządzenie) – AudioHub tworzy nowe.</summary>
    public event Action<Exception?>? Stopped;
    private volatile bool _disposed;

    /// <summary>1.8.1: ile trzymać (s) – wspólny bufor bierze najdłuższy czas spośród korzystających.</summary>
    internal void SetKeep(double seconds) { lock (_lock) { _keep = seconds; Resize(); } }

    /// <summary>Tablica na długość + zapas; przy zmianie długości przepisuje to, co się mieści (najnowsze).</summary>
    private void Resize()
    {
        int block = Format.BlockAlign;
        long size = (long)Math.Ceiling((_keep + Headroom) * Format.AverageBytesPerSecond / block) * block;
        size = Math.Clamp(size, block * 4800L, int.MaxValue / 2);
        if (size == _buf.Length) return;
        var old = _buf;
        var nb = new byte[size];
        if (old.Length > 0)
        {
            long from = Math.Max(_writePos - Math.Min(old.Length, size), 0);
            for (long p = from; p < _writePos;)
            {
                int src = (int)(p % old.Length), dst = (int)(p % size);
                int n = (int)Math.Min(_writePos - p, Math.Min(old.Length - src, size - dst));
                Buffer.BlockCopy(old, src, nb, dst, n);
                p += n;
            }
        }
        _buf = nb;
        Prune();
    }

    /// <summary>Najstarsze dostępne dane: ostatnie „keep” sekund (zapas w tablicy jest tylko dla bezpiecznego odczytu).</summary>
    private long ValidFrom
    {
        get
        {
            long keepBytes = (long)(_keep * Format.AverageBytesPerSecond) / Format.BlockAlign * Format.BlockAlign;
            long from = Math.Max(0, _writePos - Math.Min(keepBytes, _buf.Length));
            return _segments.Count > 0 ? Math.Max(from, _segments[0].Start) : _writePos;
        }
    }

    private void Prune()
    {
        long keepBytes = (long)(_keep * Format.AverageBytesPerSecond);
        long from = _writePos - Math.Min(keepBytes, _buf.Length);
        while (_segments.Count > 1 && _segments[1].Start <= from) _segments.RemoveAt(0);
    }

    private double TimeAt(long pos)
    {
        var seg = _segments[0];
        foreach (var sg in _segments) { if (sg.Start <= pos) seg = sg; else break; }
        return seg.T0 + (pos - seg.Start) / (double)Format.AverageBytesPerSecond;
    }
    internal double Keep { get { lock (_lock) return _keep; } }

    /// <summary>Początek najstarszego kawałka w buforze (czas zegara) albo null, gdy pusty.</summary>
    public double? FirstStart { get { lock (_lock) return _segments.Count > 0 && _writePos > ValidFrom ? TimeAt(ValidFrom) : null; } }

    /// <summary>Pomiar: bajty danych dźwięku w buforze.</summary>
    internal long BufferedBytes { get { lock (_lock) return _writePos - ValidFrom; } }

    /// <summary>Pomiar: wielkość tablicy bufora (bajty).</summary>
    internal long Capacity { get { lock (_lock) return _buf.Length; } }

    /// <summary>
    /// Zapisuje do WAV dźwięk z przedziału zegara [t0, t1]; brakujące fragmenty wypełnia ciszą.
    /// 1.8.1: kawałki idą jeden za drugim (strumień jest ciągły) – drobne wahania znaczników czasu (do 30 ms) nie dają
    /// mikroprzerw ani nakładek; większa różnica = prawdziwa przerwa (cisza) albo powrót do zegara.
    /// </summary>
    public bool Export(string path, double t0, double t1)
    {
        for (int attempt = 0; attempt < 3; attempt++)
            if (ExportOnce(path, t0, t1, out bool empty) || empty) return !empty && File.Exists(path);
        return false;
    }

    private bool ExportOnce(string path, double t0, double t1, out bool empty)
    {
        empty = false;
        var fmt = Format;
        int block = fmt.BlockAlign;
        double bps = fmt.AverageBytesPerSecond;
        long total = (long)Math.Round((t1 - t0) * bps / block) * block;
        if (total <= 0) { empty = true; return false; }
        (long Start, double T0)[] segs;
        long from, to;
        byte[] buf;
        lock (_lock) { segs = _segments.ToArray(); from = ValidFrom; to = _writePos; buf = _buf; }
        if (segs.Length == 0 || to <= from) { empty = true; return false; }
        long written = 0;
        bool any = false;
        var zeros = new byte[Math.Min(total, 65536)];
        using (var w = new WaveFileWriter(path, fmt))
        {
            void Silence(long n) { while (n > 0) { int k = (int)Math.Min(n, zeros.Length); w.Write(zeros, 0, k); n -= k; } }
            for (int i = 0; i < segs.Length; i++)
            {
                long a = Math.Max(segs[i].Start, from), b = i + 1 < segs.Length ? segs[i + 1].Start : to;
                if (b <= a) continue;
                double ta = segs[i].T0 + (a - segs[i].Start) / bps;
                long dst = (long)Math.Round((ta - t0) * bps / block) * block;
                if (dst >= total) break;
                if (dst > written) { Silence(dst - written); written = dst; }
                long skip = written - dst; // nakładka z poprzednim odcinkiem / dane sprzed t0
                long p = a + skip, end = Math.Min(b, p + (total - written));
                if (end <= p) continue;
                for (; p < end;)
                {
                    int at = (int)(p % buf.Length);
                    int k = (int)Math.Min(end - p, buf.Length - at);
                    w.Write(buf, at, k);
                    p += k;
                    written += k;
                }
                any = true;
            }
            if (any) Silence(total - written);
            else empty = true;
        }
        // czytane bez blokady: czy nowe dane nie nadpisały najstarszego czytanego fragmentu (zapas 4 s)
        lock (_lock)
        {
            if (!ReferenceEquals(buf, _buf) || from < _writePos - _buf.Length)
            {
                Log.Write("bufor dźwięku: odczyt nadpisany (zbyt wolny zapis albo zmiana długości) – ponawiam");
                any = false;
                empty = false;
            }
        }
        if (!any) { try { File.Delete(path); } catch { } }
        return any;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _capture.StopRecording(); } catch { }
        try { _capture.Dispose(); } catch { }
        try { _silence?.Stop(); _silence?.Dispose(); } catch { }
        lock (_lock) { _segments.Clear(); _buf = Array.Empty<byte>(); } // bufor znika od razu
    }
}
