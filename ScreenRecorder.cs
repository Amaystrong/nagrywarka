using System.Diagnostics;
using Vortice.DXGI;

namespace Nagrywarka;

/// <summary>
/// Nagrywa zaznaczony obszar ekranu przez FFmpeg (Desktop Duplication / ddagrab, kodowanie na GPU)
/// oraz dźwięk przez WASAPI. Po zatrzymaniu skleja wszystko w jeden plik MP4 do podglądu i konwersji.
/// </summary>
public sealed class ScreenRecorder : IDisposable
{
    private enum Strategy { DdaNvenc, DdaDownloadNvenc, DdaDownloadAmf, DdaDownloadQsv, DdaDownloadX264, GdiX264,
        // 1.9.0: jedno okno przez Windows Graphics Capture (gfxcapture) – inne okna na nim nie trafiają do nagrania
        GfxNvenc, GfxDownloadNvenc, GfxDownloadAmf, GfxDownloadQsv, GfxDownloadX264 }

    private static Strategy? _lastWorking, _lastWorkingWindow;
    private static bool IsGfx(Strategy s) => s >= Strategy.GfxNvenc;
    private Strategy _strategy;
    private volatile bool _stopping;

    /// <summary>
    /// 1.9.0: nagrywanie skończyło się samo (np. nagrywane okno zostało zamknięte). Wywoływane z wątku tła;
    /// plik jest kompletny – wystarczy normalne StopAsync().
    /// </summary>
    public event Action? CaptureEnded;

    /// <summary>Znacznik zegara (AudioHub.Clock) w chwili zatrzymania obrazu – koniec nagrania (do wyrównania kliknięć i efektów).</summary>
    public double StopClock { get; private set; } = -1;

    /// <summary>Rozmiar klatek nagrania (w trybie okna = obszar klienta na starcie, parzysty).</summary>
    public (int Width, int Height) OutputSize { get; private set; }

    /// <summary>Nazwa kodera obrazu z udanej metody (do ponownego kodowania z efektami w trybie okna).</summary>
    internal string EncoderName => _strategy switch
    {
        Strategy.DdaNvenc or Strategy.DdaDownloadNvenc or Strategy.GfxNvenc or Strategy.GfxDownloadNvenc => "h264_nvenc",
        Strategy.DdaDownloadAmf or Strategy.GfxDownloadAmf => "h264_amf",
        Strategy.DdaDownloadQsv or Strategy.GfxDownloadQsv => "h264_qsv",
        _ => "libx264",
    };

    private readonly CaptureRegion _region;
    private readonly AppSettings _settings;
    private readonly string _sessionDir;
    private readonly List<AudioRecorder> _audio = new();
    private readonly List<string> _log = new();
    private Process? _ffmpeg;
    private readonly Stopwatch _clock = new();

    public string SessionDir => _sessionDir;
    /// <summary>2.2.0: nagrywane źródła dźwięku (wskaźniki na pasku, „bez odsłuchu”).</summary>
    public IReadOnlyList<AudioRecorder> AudioSources => _audio;
    public TimeSpan Elapsed => _clock.Elapsed;
    public IReadOnlyList<string> Log => _log;
    private string RawVideo => Path.Combine(_sessionDir, "obraz.mkv");

    /// <summary>Licznik klatek z FFmpeg (-progress): zapisane, powtórzone (dup) i zgubione (drop) – do pomiarów płynności.</summary>
    internal int Frames, DupFrames, DropFrames;

    public ScreenRecorder(CaptureRegion region, AppSettings settings, string sessionDir)
    {
        _region = region;
        _settings = settings;
        _sessionDir = sessionDir;
        OutputSize = (region.Width, region.Height);
    }

    public async Task StartAsync()
    {
        // 1) Dźwięk startuje pierwszy; nadmiar z początku jest potem obcinany (wyrównanie do końca nagrania).
        if (_settings.RecordSystemAudio) TryStartAudio(() => AudioRecorder.SystemAudioFor(Path.Combine(_sessionDir, "system.wav"), AudioAppFor(_region, _settings), m => Nagrywarka.Log.Write("nagrywanie: " + m)));
        if (_settings.RecordMicrophone) TryStartAudio(() => AudioRecorder.Microphone(Path.Combine(_sessionDir, "mikrofon.wav")));

        // 2) Obraz: próbujemy kolejnych metod, aż któraś zacznie dostarczać klatki.
        bool window = _region.IsWindow;
        var order = window
            ? new List<Strategy> { Strategy.GfxNvenc, Strategy.GfxDownloadNvenc, Strategy.GfxDownloadAmf, Strategy.GfxDownloadQsv, Strategy.GfxDownloadX264 }
            : new List<Strategy>
            {
                Strategy.DdaNvenc, Strategy.DdaDownloadNvenc,     // NVIDIA
                Strategy.DdaDownloadAmf, Strategy.DdaDownloadQsv, // AMD, Intel
                Strategy.DdaDownloadX264, Strategy.GdiX264,       // procesor
            };
        if ((window ? _lastWorkingWindow : _lastWorking) is { } last) { order.Remove(last); order.Insert(0, last); }

        var dxgi = window ? null : FindDxgiOutput(_region.Monitor.Handle);
        foreach (var strategy in order)
        {
            if (!window && strategy != Strategy.GdiX264 && dxgi == null) continue;
            if (window && !Native.IsWindow(_region.Window)) break;
            var args = BuildArgs(strategy, dxgi);
            if (await TryStartFfmpegAsync(args, strategy))
            {
                if (window) _lastWorkingWindow = strategy; else _lastWorking = strategy;
                _strategy = strategy;
                _clock.Start();
                return;
            }
        }

        foreach (var a in _audio) { await a.StopAsync(); a.Dispose(); }
        _audio.Clear();
        if (window)
            throw new InvalidOperationException(WindowFailureMessage(_region) + "\n\nSzczegóły:\n" + string.Join("\n", _log.TakeLast(6)));
        throw new InvalidOperationException("Nie udało się uruchomić nagrywania żadną metodą.\n\n" + string.Join("\n", _log.TakeLast(12)));
    }

    /// <summary>
    /// 2.1.1: skąd dźwięk komputera. Nagrywanie okna – domyślnie tylko aplikacja tego okna (z procesami potomnymi, np. kartami
    /// przeglądarki), „Cały komputer” do wyboru na pasku (S). Obszar / ekran – jak w ustawieniach (cały komputer albo wybrana aplikacja).
    /// </summary>
    internal static string AudioAppFor(CaptureRegion r, AppSettings s)
    {
        if (!r.IsWindow) return s.SystemAudioApp;
        if (s.WindowAudioWholeComputer) return "";
        var proc = WindowTarget.Refresh(r.Window)?.ProcessName ?? "";
        // okna aplikacji ze Sklepu mają proces-ramkę – jej dźwięk to nie dźwięk aplikacji; wtedy cały komputer
        if (proc.Length == 0 || proc.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) || !ProcessLoopbackCapture.Supported)
        {
            Nagrywarka.Log.Write($"nagrywanie okna: dźwięku aplikacji „{(proc.Length == 0 ? "?" : proc)}” nie da się nagrać osobno – nagrywam cały komputer");
            return "";
        }
        return proc;
    }

    /// <summary>Zrozumiały komunikat, gdy okna nie da się nagrać.</summary>
    internal static string WindowFailureMessage(CaptureRegion r)
    {
        var name = r.WindowTitle.Length > 0 ? $"„{r.WindowTitle}”" : "tego okna";
        if (!Native.IsWindow(r.Window)) return $"Okno {name} zostało zamknięte, zanim nagrywanie się zaczęło.";
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
            return "Nagrywanie jednego okna wymaga Windows 10 w wersji 1903 lub nowszej. Nagraj obszar albo cały ekran.";
        return $"Nie udało się nagrać okna {name}.\n\n" +
               "Tak bywa z grami w trybie „pełny ekran” (na wyłączność), oknami chronionymi przed nagrywaniem (np. filmy z DRM) " +
               "i programami uruchomionymi jako administrator. Przełącz grę na „okno bez ramki” albo nagraj obszar lub cały ekran.";
    }

    private void TryStartAudio(Func<AudioRecorder> create)
    {
        AudioRecorder? rec = null;
        try
        {
            rec = create();
            rec.Start();
            _audio.Add(rec);
        }
        catch (Exception ex)
        {
            rec?.Dispose();
            _log.Add("Dźwięk pominięty: " + ex.Message);
        }
    }

    // 2.0.0: NVENC z „-delay 0” – koder oddaje klatkę od razu zamiast trzymać kolejkę powierzchni: ten sam plik bit w bit
    // i ta sama szybkość (sprawdzone), a FFmpeg zajmuje ~165 MB RAM mniej przy 2560×1440 (powtórka używa tego od 1.6)
    private List<string> BuildArgs(Strategy s, (int Adapter, int Output)? dxgi)
    {
        var fps = Math.Clamp(_settings.RecordFps, 5, 120).ToString();
        var gop = (Math.Clamp(_settings.RecordFps, 5, 120) * 2).ToString();
        var mouse = _settings.ShowCursor ? "1" : "0";
        var r = _region;
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1" };

        if (IsGfx(s))
        {
            // Obszar klienta okna (bez ramki i paska tytułu). Rozmiar wyjścia stały (rozmiar okna na starcie, parzysty);
            // po zmianie rozmiaru okna obraz jest skalowany z zachowaniem proporcji (czarne pasy), bez przerywania nagrania.
            // Zminimalizowane okno: powtarzana ostatnia klatka (dup_frames). Zamknięte okno: koniec strumienia → CaptureEnded.
            // nieparzysty wymiar (yuv420p) – odcinamy 1 piksel z prawej / z dołu zamiast skalować cały obraz
            var now = WindowTarget.Refresh(r.Window);
            int cw = now?.ClientWidth ?? r.Width, ch = now?.ClientHeight ?? r.Height;
            OutputSize = (Math.Max(2, cw & ~1), Math.Max(2, ch & ~1));
            // 2.1.1: bez kursora Windows – rysowałby się także nad oknami, które zasłaniają nagrywane okno. Kursor dorysowuje
            // EffectsBurner po zatrzymaniu, tylko tam, gdzie był nad widoczną częścią okna (InputLog.SystemCursor).
            var grab = $"gfxcapture=hwnd={(ulong)r.Window.ToInt64()}:max_framerate={fps}:capture_cursor=0:capture_border=0" +
                       $":crop_right={cw & 1}:crop_bottom={ch & 1}:resize_mode=scale_aspect:scale_mode=bicubic";
            switch (s)
            {
                case Strategy.GfxNvenc:
                    args.AddRange(new[] { "-filter_complex", grab + "[v]", "-map", "[v]",
                        "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0", "-delay", "0", "-profile:v", "high", "-g", gop });
                    break;
                case Strategy.GfxDownloadNvenc:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0", "-delay", "0", "-pix_fmt", "yuv420p", "-g", gop });
                    break;
                case Strategy.GfxDownloadAmf:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "h264_amf", "-quality", "speed", "-rc", "cqp", "-qp_i", "19", "-qp_p", "19", "-qp_b", "19", "-pix_fmt", "nv12", "-g", gop });
                    break;
                case Strategy.GfxDownloadQsv:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "19", "-pix_fmt", "nv12", "-g", gop });
                    break;
                default:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-pix_fmt", "yuv420p", "-g", gop });
                    break;
            }
            args.Add(RawVideo);
            return args;
        }

        if (s == Strategy.GdiX264)
        {
            args.AddRange(new[]
            {
                "-f", "gdigrab", "-framerate", fps, "-draw_mouse", mouse,
                "-offset_x", r.X.ToString(), "-offset_y", r.Y.ToString(),
                "-video_size", $"{r.Width}x{r.Height}", "-i", "desktop",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-pix_fmt", "yuv420p", "-g", gop,
            });
        }
        else
        {
            var (adapter, output) = dxgi!.Value;
            var grab = $"ddagrab=output_idx={output}:framerate={fps}:draw_mouse={mouse}" +
                       $":video_size={r.Width}x{r.Height}:offset_x={r.MonitorOffsetX}:offset_y={r.MonitorOffsetY}";
            args.AddRange(new[] { "-init_hw_device", $"d3d11va=dda:{adapter}", "-filter_hw_device", "dda" });
            switch (s)
            {
                case Strategy.DdaNvenc:
                    args.AddRange(new[] { "-filter_complex", grab + "[v]", "-map", "[v]",
                        "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0", "-delay", "0", "-profile:v", "high", "-g", gop }); // high = zawsze 4:2:0 (zgodne z telefonami)
                    break;
                case Strategy.DdaDownloadNvenc:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0", "-delay", "0", "-pix_fmt", "yuv420p", "-g", gop });
                    break;
                case Strategy.DdaDownloadAmf:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "h264_amf", "-quality", "speed", "-rc", "cqp", "-qp_i", "19", "-qp_p", "19", "-qp_b", "19",
                        "-pix_fmt", "nv12", "-g", gop });
                    break;
                case Strategy.DdaDownloadQsv:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "19", "-pix_fmt", "nv12", "-g", gop });
                    break;
                default:
                    args.AddRange(new[] { "-filter_complex", grab + ",hwdownload,format=bgra[v]", "-map", "[v]",
                        "-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-pix_fmt", "yuv420p", "-g", gop });
                    break;
            }
        }
        args.Add(RawVideo);
        return args;
    }

    private async Task<bool> TryStartFfmpegAsync(List<string> args, Strategy strategy)
    {
        TryDelete(RawVideo);
        var p = new Process { StartInfo = FFmpeg.StartInfo(FFmpeg.FfmpegPath!, args, redirectStdin: true), EnableRaisingEvents = true };
        var firstFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        p.OutputDataReceived += (_, e) =>
        {
            // -progress pipe:1 wypisuje m.in. "frame=123"
            if (e.Data != null && e.Data.StartsWith("frame=") && int.TryParse(e.Data.AsSpan(6), out var n) && n > 0)
                firstFrame.TrySetResult(true);
            if (e.Data == null) return;
            if (e.Data.StartsWith("dup_frames=") && int.TryParse(e.Data.AsSpan(11), out var d)) DupFrames = d;
            else if (e.Data.StartsWith("drop_frames=") && int.TryParse(e.Data.AsSpan(12), out var dr)) DropFrames = dr;
            else if (e.Data.StartsWith("frame=") && int.TryParse(e.Data.AsSpan(6), out var fr)) Frames = fr;
        };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (errors) errors.Add(e.Data); };
        p.Exited += (_, _) => firstFrame.TrySetResult(false);

        try
        {
            p.Start();
            KillOnExitJob.Add(p); // FFmpeg ginie razem z Nagrywarką (także przy ubiciu programu)
        }
        catch (Exception ex)
        {
            _log.Add($"[{strategy}] nie wystartował: {ex.Message}");
            p.Dispose();
            return false;
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        var done = await Task.WhenAny(firstFrame.Task, Task.Delay(8000));
        if (done == firstFrame.Task && firstFrame.Task.Result && !p.HasExited)
        {
            _ffmpeg = p;
            // koniec bez „Stop” (np. zamknięte okno) – plik jest domknięty przez FFmpeg, nagranie kończymy normalnie
            p.Exited += (_, _) =>
            {
                if (_stopping) return;
                lock (errors) _log.Add($"[{strategy}] obraz skończył się sam: " + string.Join(" | ", errors.TakeLast(2)));
                StopClock = AudioHub.Clock.Elapsed.TotalSeconds;
                CaptureEnded?.Invoke();
            };
            _log.Add($"Nagrywanie metodą {strategy}");
            return true;
        }

        try { if (!p.HasExited) p.Kill(true); } catch { }
        try { p.WaitForExit(2000); } catch { }
        lock (errors) _log.Add($"[{strategy}] nie działa: " + string.Join(" | ", errors.TakeLast(3)));
        p.Dispose();
        return false;
    }

    /// <summary>Zatrzymuje nagrywanie i zwraca ścieżkę do gotowego MP4 (obraz + zmiksowany dźwięk).</summary>
    public async Task<string> StopAsync()
    {
        _stopping = true;
        _clock.Stop();
        if (_ffmpeg is { HasExited: false } || StopClock < 0) StopClock = AudioHub.Clock.Elapsed.TotalSeconds;
        var stopTasks = _audio.Select(a => a.StopAsync()).ToList();
        if (_ffmpeg != null)
        {
            try
            {
                await _ffmpeg.StandardInput.WriteAsync("q");
                await _ffmpeg.StandardInput.FlushAsync();
            }
            catch { }
            var exited = _ffmpeg.HasExited || await Task.Run(() => _ffmpeg.WaitForExit(15000));
            if (!exited) { try { _ffmpeg.Kill(true); } catch { } }
        }
        await Task.WhenAll(stopTasks);

        if (!File.Exists(RawVideo) || new FileInfo(RawVideo).Length == 0)
            throw new InvalidOperationException("Nagranie jest puste.\n\n" + string.Join("\n", _log.TakeLast(8)));

        return await MuxAsync();
    }

    private async Task<string> MuxAsync()
    {
        var output = Path.Combine(_sessionDir, "nagranie.mp4");
        var videoDuration = await FFmpeg.GetDurationAsync(RawVideo);

        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", RawVideo };
        var tracks = new List<(int Input, string Kind)>();
        foreach (var a in _audio)
        {
            var d = a.DurationSeconds();
            if (d < 0.2) continue;
            // Dźwięk wystartował wcześniej niż obraz, a oba zatrzymały się razem -> nadmiar jest na początku.
            var offset = Math.Max(0, d - videoDuration);
            args.AddRange(new[] { "-ss", FFmpeg.Inv(offset, "0.000"), "-i", a.FilePath });
            tracks.Add((tracks.Count + 1, a.Kind));
        }

        args.AddRange(new[] { "-map", "0:v:0" });
        AudioTracks.AddMux(args, tracks); // 1.8.0: mix (domyślny) + osobne ścieżki
        args.AddRange(new[] { "-c:v", "copy" });
        if (tracks.Count > 0) args.Add("-shortest");
        args.AddRange(new[] { "-movflags", "+faststart", output });

        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args);
        if (r.ExitCode != 0)
        {
            // Awaryjnie: sam obraz.
            _log.Add("Nie udało się dołączyć dźwięku: " + r.StdErr.Trim());
            r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[]
                { "-y", "-hide_banner", "-loglevel", "error", "-i", RawVideo, "-c", "copy", "-movflags", "+faststart", output });
            if (r.ExitCode != 0) throw new InvalidOperationException("Nie udało się zapisać nagrania.\n" + r.StdErr);
        }

        TryDelete(RawVideo);
        foreach (var a in _audio) { a.Dispose(); TryDelete(a.FilePath); }
        _audio.Clear();
        return output;
    }

    /// <summary>Szuka wyjścia DXGI (karta, numer wyjścia) dla danego monitora – potrzebne dla ddagrab.</summary>
    internal static (int Adapter, int Output)? FindDxgiOutput(IntPtr hmonitor)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    {
                        using (output)
                        {
                            if (output.Description.Monitor == hmonitor) return ((int)a, (int)o);
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        try { if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(true); } catch { }
        _ffmpeg?.Dispose();
        foreach (var a in _audio) a.Dispose();
    }
}
