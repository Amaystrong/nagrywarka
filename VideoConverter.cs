using System.Globalization;

namespace Nagrywarka;

public sealed record ConvertRequest(
    string Input,
    string Output,
    double TrimStart,
    double TrimEnd,
    TargetPlatform Target,
    VideoCodec Codec,
    bool IncludeAudio,
    string Fps,
    int MaxHeight,
    double Speed,
    /// <summary>Zakres rozmiaru (null = bez limitu).</summary>
    SizeWindow? Window,
    /// <summary>Rysunki do wtopienia (PNG w rozdzielczości źródła + czasy na osi źródła).</summary>
    IReadOnlyList<OverlayImage>? Overlays = null,
    /// <summary>Kadr w pikselach obrazu źródła (po obrocie) – null = cały obraz.</summary>
    CropRect? Crop = null,
    /// <summary>1.8.0: głośność osobnych ścieżek (null albo 100 %/100 % = ścieżka 0 bez zmian, jak w 1.7.6).</summary>
    AudioMix? Mix = null,
    /// <summary>Mnożnik progu ostrości z próbki ruchu (1.7.7); null = jeszcze nie zmierzony (konwersja zmierzy sama).</summary>
    double? ContentFactor = null,
    /// <summary>1.9.0: rozmyte fragmenty (piksele źródła, czasy na osi źródła).</summary>
    IReadOnlyList<BlurArea>? Blurs = null,
    /// <summary>1.9.0: płynne przybliżenie (null / puste = wyłączone).</summary>
    ZoomRequest? Zoom = null,
    /// <summary>2.1.0: wycięte fragmenty ze środka (oś źródła); null / puste = bez wycinania, wynik jak w 2.0.1.</summary>
    IReadOnlyList<TimeRange>? Cuts = null)
{
    /// <summary>Wycięcia w przyciętym zakresie, względem jego początku (scalone).</summary>
    public IReadOnlyList<TimeRange> LocalCuts => Nagrywarka.Cuts.Local(Cuts, TrimStart, TrimEnd);
    public bool HasCuts => LocalCuts.Count > 0;
    /// <summary>Długość wyniku przed przyspieszeniem: przycięty zakres bez wyciętych fragmentów.</summary>
    public double Length => Math.Max(0, TrimEnd - TrimStart - Nagrywarka.Cuts.Removed(LocalCuts));
    /// <summary>Miejsce na osi źródła dla czasu „po wycięciu” (od początku przycięcia).</summary>
    public double KeptToSource(double kept) => TrimStart + Nagrywarka.Cuts.KeptToLocal(LocalCuts, kept);
}

/// <summary>1.9.0: bloki przybliżenia + rozmiar źródła i jego klatki na sekundę (filtr liczy czas z numeru klatki).</summary>
public sealed record ZoomRequest(IReadOnlyList<ZoomBlock> Blocks, int SourceWidth, int SourceHeight, double Fps)
{
    public bool Active => Blocks.Count > 0;
}

/// <summary>1.9.0: rozmycie prostokąta w pikselach źródła (przed kadrem) – pikseloza blokami Block, potem rozmycie σ.</summary>
public sealed record BlurArea(int X, int Y, int W, int H, int Block, double Sigma, double Start, double End)
{
    public static BlurArea From(Annotation a, System.Windows.Size video)
    {
        var s = BlurSpec.For(a, video);
        return new BlurArea(s.X, s.Y, s.W, s.H, s.Block, s.Sigma, a.Start, a.End);
    }
}

/// <summary>Prostokąt kadru w pikselach źródła.</summary>
public sealed record CropRect(int X, int Y, int W, int H)
{
    /// <summary>Parzyste wymiary i w granicach obrazu (yuv420p).</summary>
    public CropRect Normalized(int srcW, int srcH)
    {
        int x = Math.Clamp(X, 0, Math.Max(0, srcW - 2)) & ~1, y = Math.Clamp(Y, 0, Math.Max(0, srcH - 2)) & ~1;
        int w = Math.Clamp(W, 2, Math.Max(2, srcW - x)) & ~1, h = Math.Clamp(H, 2, Math.Max(2, srcH - y)) & ~1;
        return new CropRect(x, y, w, h);
    }
    public string Filter => $"crop={W}:{H}:{X}:{Y}";
}

public sealed record OverlayImage(string Png, double Start, double End);

public sealed record ConvertProgress(string Message, double? Percent = null, bool IsLogLine = false);

public sealed record ConvertResult(string Path, long Bytes, string Summary);

/// <summary>
/// Port logiki "Discord Video Converter v54" (.bat) – bez pytań, ustawienia biorą się z AppSettings.
///  - NVENC z iteracyjną pętlą CQ + bitrate; bez NVIDII: AMD AMF, Intel Quick Sync, a na końcu CPU (SVT-AV1/x264/x265),
///  - dźwięk Opus 48 kb/s, przyspieszenie przez setpts/atempo,
///  - zakres rozmiaru z AppSettings.Window (Discord 20,60–20,88 MB, Messenger 24,70–24,98 MB – sprawdzone testami),
///  - przycinanie (początek/koniec) w tym samym przebiegu FFmpeg.
/// </summary>
public static class VideoConverter
{
    private const int MinRate = 120;
    private const int MaxRate = 30000;
    private const int MinCq = 16;
    private const int StartCq = 20;
    private const int MaxCq = 34;
    private const int MaxIterations = 12;
    private const int AudioK = 48;


    private enum EncKind { Nvenc, Amf, Qsv, Cpu }

    private sealed class Plan
    {
        public required string Encoder;
        public required EncKind Kind;
        /// <summary>Kolejne enkodery do wypróbowania, gdyby obecny padł w trakcie kodowania.</summary>
        public required Queue<(string Name, EncKind Kind)> Fallbacks;
        /// <summary>NVENC i CPU łączą CQ/CRF z limitem bitrate; AMF/QSV kodują po samym bitrate.</summary>
        public bool UsesCq => Kind is EncKind.Nvenc or EncKind.Cpu;
        public required string FpsText;
        public required int Gop;
        public required int? Height;
        public required double EffectiveDuration;
        public required bool Audio;
    }

    /// <summary>
    /// Konwersja z automatycznym podziałem: gdy jeden plik musiałby być mocno skompresowany, film dzielony jest
    /// na równe części (każda w limicie) – nazwy *_cz1, *_cz2…; wszystkie trafiają razem do schowka.
    /// </summary>
    public static async Task<List<ConvertResult>> ConvertSplitAsync(ConvertRequest req, IProgress<ConvertProgress> progress, CancellationToken ct, bool allowSplit = true)
        => await ConvertSplitAsync(req, progress, ct, allowSplit ? SplitMode.Auto : SplitMode.Off);

    /// <summary>Ile części kodować naraz (1 = po kolei, jak w 1.7.6).</summary>
    internal static int ParallelParts = 1;

    /// <summary>Czy w tle nagrywa powtórka / nagranie (wtedy mniej równoległych sesji kodera). Ustawiane przez okno główne.</summary>
    public static Func<bool>? IsCaptureActive;

    public static async Task<List<ConvertResult>> ConvertSplitAsync(ConvertRequest req, IProgress<ConvertProgress> progress, CancellationToken ct, SplitMode mode)
    {
        int parts = 1;
        try
        {
            if (req.Window != null)
            {
                var info = await MediaInfo.ProbeAsync(req.Input, ct);
                // próbka ruchu raz dla całego klipu (części dziedziczą wynik); krótkie klipy – bez próbki, reguły jak w 1.7.6
                if (req.ContentFactor == null)
                {
                    progress.Report(new ConvertProgress("Próbka ruchu…"));
                    var f = await MotionSampler.FactorAsync(req, ct);
                    req = req with { ContentFactor = f ?? 1 };
                    progress.Report(new ConvertProgress(f is { } ff
                        ? $"Próbka ruchu: {MotionSampler.Describe(ff)} (mnożnik progu ostrości {ff.ToString("0.00", CultureInfo.InvariantCulture)})."
                        : "Próbka ruchu pominięta (krótki klip) – reguły jak dotąd.", null, true));
                }
                if (mode != SplitMode.Off)
                    parts = PartsFor(req.Crop?.W ?? info.Width, req.Crop?.H ?? info.Height, req.Length, req.Speed, req.Fps,
                        req.MaxHeight, req.Codec, req.Window, req.IncludeAudio && info.HasAudio, mode, req.ContentFactor ?? 1);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        if (parts <= 1) return new List<ConvertResult> { await ConvertAsync(req, progress, ct) };

        // Części po kolei. Równoległe kodowanie (1.7.7, wersja robocza) zmierzone na NVENC: 3 naraz 5,7 s kontra po kolei 6,1 s –
        // koder karty jest już w pełni zajęty jedną sesją, więc zysku brak, a rośnie zużycie pamięci karty i ryzyko błędów.
        // Furtka zostaje (ParallelParts) na sprzęt z kilkoma koderami.
        int parallel = Math.Clamp(ParallelParts, 1, parts);
        if (IsCaptureActive?.Invoke() == true) parallel = Math.Max(1, parallel - 1);
        progress.Report(new ConvertProgress($"Film jest za długi na jeden plik w dobrej jakości – dzielę go na {parts} części (każda w limicie)" +
            (parallel > 1 ? $", kodowanie po {parallel} naraz." : "."), null, true));

        var reqs = SplitRequests(req, parts);
        var results = new ConvertResult?[parts];
        var pct = new double[parts];
        var gate = new object();
        IProgress<ConvertProgress> PartProgress(int n) => new SyncProgress<ConvertProgress>(p =>
        {
            double overall;
            lock (gate) { if (p.Percent is { } pc) pct[n] = pc; overall = pct.Sum() / parts; }
            progress.Report(p with
            {
                Message = p.IsLogLine ? (p.Message.StartsWith("[Próba ") ? $"[Część {n + 1}] " + p.Message : p.Message) : $"Część {n + 1}/{parts}: {p.Message}",
                Percent = p.Percent != null ? overall : null,
            });
        });

        async Task RunAsync(int i)
        {
            progress.Report(new ConvertProgress($"--- Część {i + 1}/{parts}: {FFmpeg.Inv(reqs[i].TrimStart, "0.0")}–{FFmpeg.Inv(reqs[i].TrimEnd, "0.0")} s", null, true));
            results[i] = await ConvertAsync(reqs[i], PartProgress(i), ct);
        }

        var failed = new List<int>();
        using (var sem = new SemaphoreSlim(parallel))
        {
            var tasks = Enumerable.Range(0, parts).Select(async i =>
            {
                await sem.WaitAsync(ct);
                try { await RunAsync(i); }
                catch (Exception ex) when (ex is not OperationCanceledException && parallel > 1)
                {
                    // np. brak wolnej sesji kodera / pamięci karty – ta część pójdzie jeszcze raz, już sama
                    lock (failed) failed.Add(i);
                    progress.Report(new ConvertProgress($"    Część {i + 1}: równoległe kodowanie nie wyszło ({ex.Message.Split('\n')[0]}) – powtórzę ją osobno.", null, true));
                }
                finally { sem.Release(); }
            }).ToArray();
            await Task.WhenAll(tasks);
        }
        foreach (var i in failed.OrderBy(x => x)) await RunAsync(i);
        return results.Select(r => r!).ToList();
    }

    /// <summary>Żądania kolejnych części: równe na osi po wycięciu (2.1.0), każda z tą samą listą wycięć; nazwy *_cz1, *_cz2…</summary>
    internal static ConvertRequest[] SplitRequests(ConvertRequest req, int parts)
    {
        double len = req.Length / parts;
        var dir = Path.GetDirectoryName(req.Output) ?? "";
        var name = Path.GetFileNameWithoutExtension(req.Output);
        var ext = Path.GetExtension(req.Output);
        return Enumerable.Range(0, parts).Select(i => req with
        {
            TrimStart = req.KeptToSource(i * len),
            TrimEnd = i == parts - 1 ? req.TrimEnd : req.KeptToSource((i + 1) * len),
            Output = Path.Combine(dir, $"{name}_cz{i + 1}{ext}"),
        }).ToArray();
    }

    /// <summary>Progress bez przechodzenia przez wątek UI (raport z równoległych części trafia od razu do nadrzędnego).</summary>
    internal sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _a;
        public SyncProgress(Action<T> a) => _a = a;
        public void Report(T value) => _a(value);
    }

    public static async Task<ConvertResult> ConvertAsync(ConvertRequest req, IProgress<ConvertProgress> progress, CancellationToken ct)
    {
        var plan = await PrepareAsync(req, progress, ct);
        var window = req.Window;
        // osobny plik roboczy dla każdego wyniku (części mogą się kodować równolegle)
        var work = Path.Combine(Path.GetDirectoryName(req.Output)!, Path.GetFileNameWithoutExtension(req.Output) + ".praca.mp4");

        if (window == null)
        {
            // Bez limitu: jedno kodowanie w stałej jakości (CQ/CRF 20, bez ograniczania bitrate).
            progress.Report(new ConvertProgress($"Kodowanie {req.Codec} ({plan.Encoder}), CQ/CRF {StartCq}…", 0, true));
            await EncodeWithFallbackAsync(req, plan, StartCq, null, work, progress, 1, ct);
            return Finish(work, req, plan, StartCq);
        }

        long target = window.Target, low = window.Low, safe = window.Safe, limit = window.Limit;

        int cq = StartCq;
        int rate = StartRate(target, plan);
        int? prevRate = null;
        long? prevSize = null;
        long size = 0;
        int? bigRate = null; long? bigSize = null; // poprzednia za duża próba (wykrywanie „bitrate w dół, a plik prawie ten sam”)
        // 1.7.7: przedział bitrate przy obecnym CQ – za duży (hi) / za mały (lo); kolejna próba w połowie zamiast skakania
        // tam i z powrotem (koder zaokrągla, w 1.7.6 potrafiło to oscylować 12 prób); najlepszy mieszczący się wynik jest zachowany
        int? hiRate = null, loRate = null;
        long bestSize = -1;
        var bestFile = work + ".najlepszy.mp4";
        bool KeepBest()
        {
            if (size <= safe && size > bestSize) { File.Copy(work, bestFile, true); bestSize = size; }
            return true;
        }
        void UseBest()
        {
            if (bestSize > size || (size > safe && bestSize > 0)) { File.Copy(bestFile, work, true); size = bestSize; }
        }
        bool Converged() => hiRate is { } h && loRate is { } l && h - l <= Math.Max(2, l / 100);

        // 1.7.7: krótka próbka (3 s ze środka) w ustawieniach pierwszej próby – lepszy start pętli, rzadziej druga próba.
        //  - obraz łatwy (koder nie dobija do limitu bitrate): od razu najwyższa jakość (stara pętla i tak by tam doszła w 2. próbie),
        //  - limit wiąże, ale koder zostaje pod nim: bitrate startowy trochę wyżej (połowa zmierzonego niedoboru).
        // Pętla poniżej zostaje bez zmian jako zabezpieczenie – plik zawsze ląduje w limicie.
        if (plan.UsesCq && req.Length >= MotionSampler.MinSeconds)
        {
            try
            {
                double mid = req.Length / 2; // 2.1.0: środek na osi po wycięciu – próbka nie trafia w wycięty kawałek
                var sampleReq = req with { TrimStart = req.KeptToSource(mid - 1.5 * req.Speed), TrimEnd = req.KeptToSource(mid + 1.5 * req.Speed) };
                var samplePlan = new Plan
                {
                    Encoder = plan.Encoder, Kind = plan.Kind, Fallbacks = new(), FpsText = plan.FpsText, Gop = plan.Gop,
                    Height = plan.Height, EffectiveDuration = 3, Audio = plan.Audio,
                };
                var sampleFile = work + ".probka.mp4";
                long sz = await EncodeAsync(sampleReq, samplePlan, cq, rate, sampleFile, new Progress<ConvertProgress>(), 0, ct);
                try { File.Delete(sampleFile); } catch { }
                double kbps = sz * 8 / 3.0 / 1000;
                double ratio = kbps / (rate + (plan.Audio ? AudioK : 0));
                if (ratio < 0.85 && plan.UsesCq)
                {
                    cq = MinCq;
                    progress.Report(new ConvertProgress($"Próbka: obraz łatwo się kompresuje ({kbps:0} kb/s przy limicie {rate} kb/s) – od razu najwyższa jakość (CQ/CRF {cq}).", null, true));
                }
                else if (ratio < 1.0)
                {
                    int next = (int)Math.Min(rate * 1.08, rate * (1 + (1 / ratio - 1) * 0.5));
                    progress.Report(new ConvertProgress($"Próbka: koder zostaje pod limitem ({ratio:P0}) – bitrate startowy {rate} → {next} kb/s.", null, true));
                    rate = Math.Clamp(next, MinRate, MaxRate);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { progress.Report(new ConvertProgress("Próbka bitrate pominięta: " + ex.Message.Split('\n')[0], null, true)); }
        }

        progress.Report(new ConvertProgress(
            $"Cel: {Mb(target)} MB (zakres {Mb(low)}–{Mb(safe)} MB) · {req.Codec} przez {plan.Encoder}" +
            $" · {plan.FpsText} FPS · {(plan.Height is { } h ? h + "p" : "oryginalna rozdzielczość")} · {FFmpeg.Inv(req.Speed)}x" +
            $" · czas wyjściowy {plan.EffectiveDuration:0.0} s", null, true));

        for (int iter = 1; ; iter++)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report(new ConvertProgress($"[Próba {iter}/{MaxIterations}] CQ/CRF: {cq}  bitrate: {rate} kb/s", 0, true));
            size = await EncodeWithFallbackAsync(req, plan, cq, rate, work, progress, iter, ct);
            progress.Report(new ConvertProgress($"    Wynik: {Mb(size)} MB", null, true));
            KeepBest();

            if (size > safe)
            {
                // TOO_BIG
                hiRate = rate;
                // koder skacze (np. 19,6 MB → 21,3 MB przy +0,5 % bitrate): mieszczący się wynik ≥ 97 % celu wystarczy (mniej marnuje limit)
                if (bestSize > 0 && (iter >= MaxIterations || Converged() || bestSize >= target * 0.97))
                {
                    progress.Report(new ConvertProgress($"    Zostaje najlepsza mieszcząca się próba ({Mb(bestSize)} MB).", null, true));
                    UseBest(); break;
                }
                if (iter >= MaxIterations) throw new InvalidOperationException(
                    $"Po {MaxIterations} próbach nie udało się zmieścić w {Mb(safe)} MB (ostatni wynik {Mb(size)} MB).");
                int next = (int)Math.Floor(rate * (target / (double)size));
                if (loRate is { } lo0 && next <= lo0) next = (lo0 + rate) / 2; // w połowie przedziału
                if (next >= rate) next = rate - 1;
                if (next < MinRate) next = MinRate;
                // 1.7.7: koder nie słucha obniżki bitrate (plik zmalał < 1 % przy obniżce ≥ 3 %) – zamiast kolejnych drobnych
                // obniżek od razu niższa jakość (wyższe CQ). W 1.7.6 kończyło się to czasem błędem po 12 próbach.
                bool stuck = bigRate is { } br && bigSize is { } bs && rate < br && (br - rate) / (double)br >= 0.03 && (bs - size) / (double)bs < 0.01;
                bigRate = rate; bigSize = size;
                if (next < rate && !(stuck && plan.UsesCq && cq < MaxCq))
                {
                    progress.Report(new ConvertProgress("    Plik za duży – zmniejszam bitrate.", null, true));
                    rate = next;
                    continue;
                }
                if (cq >= MaxCq || !plan.UsesCq) throw new InvalidOperationException(
                    $"Film nie mieści się w {Mb(limit)} MB nawet przy minimalnym bitrate i CQ {cq}.\n" +
                    "Zmniejsz FPS lub rozdzielczość, wyłącz dźwięk, przyspiesz film albo przytnij go bardziej.");
                if (stuck) progress.Report(new ConvertProgress("    Obniżka bitrate nic nie daje – zmniejszam jakość (CQ/CRF +2).", null, true));
                cq += 2;
                if (!stuck) rate = StartRate(target, plan);
                prevRate = null; prevSize = null; bigRate = null; bigSize = null; hiRate = null; loRate = null;
                continue;
            }

            if (size >= low) break; // DONE – w zakresie

            // TOO_SMALL
            if (iter >= MaxIterations) { UseBest(); break; } // mieści się w limicie, więc w przeciwieństwie do .bat traktujemy to jako sukces
            double usedKbps = size * 8 / plan.EffectiveDuration / 1000;
            // Czy enkoder w ogóle dobił do limitu bitrate? Nagrania ekranu (statyczne) zwykle nie – wtedy podnoszenie
            // bitrate nic nie daje, a .bat robił przez to nawet 12 wolnych prób.
            bool capBinding = usedKbps >= 0.8 * (rate + (plan.Audio ? AudioK : 0));
            bool stall = prevRate is { } r0 && prevSize is { } s0 && rate > r0 &&
                         (rate - r0) / (double)r0 >= 0.05 && (size - s0) / (double)s0 < 0.005;
            if (capBinding && !stall && rate < MaxRate)
            {
                loRate = rate;
                if (Converged())
                {
                    progress.Report(new ConvertProgress("    Bliżej celu się nie da (koder zaokrągla) – zostaje najlepsza próba.", null, true));
                    UseBest(); break;
                }
                prevRate = rate; prevSize = size;
                int next = (int)Math.Ceiling(rate * (target / (double)size));
                if (next <= rate) next = rate + 1;
                if (hiRate is { } hi0 && next >= hi0) next = (rate + hi0) / 2; // w połowie przedziału
                if (next > MaxRate) next = MaxRate;
                progress.Report(new ConvertProgress("    Plik za mały – zwiększam bitrate.", null, true));
                rate = next;
                continue;
            }
            // MORE_QUALITY: enkoder nie wykorzystał nawet limitu bitrate -> jedna ostatnia próba w najwyższej jakości i koniec
            if (cq <= MinCq || !plan.UsesCq) break; // AMF/QSV kodują tylko po bitrate – wyższa jakość nic nie da
            cq = MinCq; hiRate = null; loRate = null;
            progress.Report(new ConvertProgress($"    Film łatwo się kompresuje ({Mb(size)} MB) – ostatnia próba w najwyższej jakości (CQ/CRF {cq}).", null, true));
            prevRate = null; prevSize = null;
        }

        try { File.Delete(bestFile); } catch { }
        return Finish(work, req, plan, cq);
    }

    private static ConvertResult Finish(string work, ConvertRequest req, Plan plan, int cq)
    {
        if (File.Exists(req.Output)) File.Delete(req.Output);
        File.Move(work, req.Output);
        var bytes = new FileInfo(req.Output).Length;
        var summary = $"{Mb(bytes)} MB · {req.Codec} ({plan.Encoder}) · CQ/CRF {cq} · {plan.FpsText} FPS";
        return new ConvertResult(req.Output, bytes, summary);
    }

    private static async Task<Plan> PrepareAsync(ConvertRequest req, IProgress<ConvertProgress> progress, CancellationToken ct)
    {
        progress.Report(new ConvertProgress("Sprawdzanie enkoderów…"));
        // Kolejność: NVIDIA (NVENC) -> AMD (AMF) -> Intel (Quick Sync) -> procesor.
        // Na CPU dla AV1 szybki SVT-AV1 zamiast libaom (libaom potrafił kodować minutami).
        var prefix = req.Codec switch { VideoCodec.H264 => "h264", VideoCodec.HEVC => "hevc", _ => "av1" };
        var cpu = req.Codec switch { VideoCodec.H264 => "libx264", VideoCodec.HEVC => "libx265", _ => "libsvtav1" };
        var all = new List<(string Name, EncKind Kind)>
        {
            ($"{prefix}_nvenc", EncKind.Nvenc), ($"{prefix}_amf", EncKind.Amf), ($"{prefix}_qsv", EncKind.Qsv), (cpu, EncKind.Cpu),
        };
        var working = new List<(string Name, EncKind Kind)>();
        foreach (var e in all)
            if (await FFmpeg.EncoderWorksAsync(e.Name)) working.Add(e);
        // Do testów: NAGRYWARKA_ENCODER=h264_amf itp. pomija enkodery przed wskazanym.
        if (Environment.GetEnvironmentVariable("NAGRYWARKA_ENCODER") is { Length: > 0 } force &&
            working.FindIndex(w => w.Name == force) is var idx and > 0)
            working.RemoveRange(0, idx);
        if (working.Count == 0)
            throw new InvalidOperationException($"FFmpeg nie ma działającego enkodera {req.Codec} ({string.Join(", ", all.Select(a => a.Name))}).");

        var (encoder, kind) = working[0];
        if (kind == EncKind.Cpu)
            progress.Report(new ConvertProgress($"UWAGA: brak sprzętowego kodowania {req.Codec} na tej karcie – używam procesora ({cpu}), potrwa dłużej.", null, true));
        else if (kind != EncKind.Nvenc)
            progress.Report(new ConvertProgress($"Kodowanie sprzętowe: {encoder}.", null, true));

        var duration = Math.Max(0.1, req.Length);

        // FPS – "auto" wg długości (AutoFps); w limicie poniżej PlanFor może podnieść płynność, gdy nie kosztuje ostrości
        double fpsValue = AutoFps(req.Fps, duration);

        // Rozdzielczość: 0 = oryginalna, -1 = auto (jak w .bat), inaczej maks. wysokość
        int? height = req.MaxHeight switch
        {
            0 => null,
            -1 => duration <= 75 ? 1080 : duration <= 120 ? 900 : duration <= 360 ? 720 : duration <= 600 ? 540 : 480,
            var h => h,
        };

        var hasAudio = req.IncludeAudio && !(req.Mix?.AllMuted ?? false) && await FFmpeg.HasAudioAsync(req.Input, ct);

        // Inteligentne zmniejszanie: gdy w limicie wypada za mało danych na piksel, mniejsza rozdzielczość daje ostrzejszy obraz
        if (req.Window != null)
        {
            try
            {
                var info = await MediaInfo.ProbeAsync(req.Input, ct);
                int srcH = req.Crop?.H ?? info.Height, srcW = req.Crop?.W ?? info.Width;
                double kbps = EstimateVideoKbps(req.Window, duration / req.Speed, hasAudio);
                int capH = Math.Min(height ?? srcH, srcH);
                // ten sam kod co szacunek w edytorze
                var p = PlanFor(srcW, srcH, duration, req.Speed, req.Fps, req.MaxHeight, req.Codec, req.Window, hasAudio, req.ContentFactor ?? 1);
                int smart = p.Height;
                if (p.Fps > fpsValue)
                    progress.Report(new ConvertProgress($"Płynność podniesiona do {FFmpeg.Inv(p.Fps)} kl./s – limit wystarcza bez utraty rozdzielczości.", null, true));
                fpsValue = p.Fps;
                if (smart < capH)
                {
                    progress.Report(new ConvertProgress($"Rozdzielczość zmniejszona automatycznie do {smart}p – przy {kbps:0} kb/s na {capH}p obraz byłby rozmyty.", null, true));
                    height = smart;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        string fps = FFmpeg.Inv(fpsValue, "0.###");
        int gop = (int)Math.Round(fpsValue * 2);
        return new Plan
        {
            Encoder = encoder,
            Kind = kind,
            Fallbacks = new Queue<(string, EncKind)>(working.Skip(1)),
            FpsText = fps,
            Gop = gop,
            Height = height,
            EffectiveDuration = duration / req.Speed,
            Audio = hasAudio,
        };
    }

    /// <summary>Najmniej danych na piksel (bity na piksel na klatkę), przy których nagranie ekranu jest jeszcze ostre.</summary>
    internal static double MinBitsPerPixel(VideoCodec codec) => codec switch { VideoCodec.AV1 => 0.025, VideoCodec.HEVC => 0.035, _ => 0.05 };

    private static readonly int[] StandardHeights = { 2160, 1440, 1200, 1080, 900, 720, 600, 540, 480, 360 };

    /// <summary>Największa wysokość (≤ capH), przy której na piksel wypada dość danych; najmniej 360p.</summary>
    internal static int SmartHeight(int srcW, int srcH, int capH, double videoKbps, double fps, VideoCodec codec, double factor = 1)
    {
        if (srcH <= 0 || srcW <= 0 || videoKbps <= 0 || fps <= 0) return capH;
        // 1.7.7: próg z próbki ruchu (spokojny obraz – niższy). Tylko H.264 / HEVC: w AV1 wyższa rozdzielczość
        // spokojnego obrazu w testach wypadała gorzej (AV1 i tak ma niski próg).
        double need = MinBitsPerPixel(codec) * (codec == VideoCodec.AV1 ? 1 : factor);
        double aspect = srcW / (double)srcH;
        double Bpp(int h) => videoKbps * 1000 / (h * aspect * h * fps);
        if (Bpp(capH) >= need) return capH;
        foreach (var h in StandardHeights)
            if (h < capH && Bpp(h) >= need) return h;
        return Math.Min(capH, 360);
    }

    /// <summary>„auto” FPS jak w .bat – zależnie od długości (s) fragmentu.</summary>
    /// <summary>FPS „auto” wg długości – reguły 1.7.6 (od nich zależy też podział na części).</summary>
    internal static double AutoFps(string fps, double seconds) => fps != "auto"
        ? double.Parse(fps, CultureInfo.InvariantCulture)
        : seconds <= 120 ? 30 : seconds <= 240 ? 15 : seconds <= 360 ? 10 : seconds <= 600 ? 7.5 : 5;

    /// <summary>
    /// 1.7.7: pośrednie kroki płynności. Zamiast skoku 30 → 15 → 10 brany jest najwyższy z 30 / 25 / 20 / 15 / 12 / 10 / 7,5 kl./s,
    /// przy którym rozdzielczość zostaje taka sama jak przy FPS z 1.7.6 – płynniej tylko wtedy, gdy nie kosztuje ostrości.
    /// </summary>
    private static readonly double[] FpsLadder = { 30, 25, 20, 15, 12, 10, 7.5 };

    public enum SplitMode { Auto, On, Off }

    /// <summary>
    /// Rozdzielczość i FPS jednego pliku – dokładnie tak, jak liczy je konwersja (PrepareAsync): FPS „auto” wg długości,
    /// rozdzielczość z wyboru (0 = oryginalna, -1 = auto wg długości, inaczej maks.), potem inteligentne zmniejszanie w limicie.
    /// </summary>
    public static (int Height, double Fps, int CapHeight) PlanFor(int srcW, int srcH, double seconds, double speed, string fps, int maxHeight,
        VideoCodec codec, SizeWindow? window, bool audio, double factor = 1)
    {
        double f = AutoFps(fps, seconds);
        int cap = maxHeight switch
        {
            0 => srcH,
            -1 => Math.Min(srcH, seconds <= 75 ? 1080 : seconds <= 120 ? 900 : seconds <= 360 ? 720 : seconds <= 600 ? 540 : 480),
            var h => Math.Min(h, srcH),
        };
        if (window == null) return (cap, f, cap);
        double kbps = EstimateVideoKbps(window, seconds / speed, audio);
        int h0 = SmartHeight(srcW, srcH, cap, kbps, f, codec, factor);
        if (fps == "auto")
        {
            // więcej kl./s tylko z dużym zapasem danych na klatkę (≥ 2× próg) – inaczej każda klatka byłaby mniej ostra
            double aspect = srcW / (double)Math.Max(1, srcH);
            double Bpp(double fr) => kbps * 1000 / (h0 * aspect * h0 * fr);
            foreach (var up in FpsLadder)
                if (up > f && SmartHeight(srcW, srcH, cap, kbps, up, codec, factor) >= h0 && Bpp(up) >= 2 * MinBitsPerPixel(codec)) return (h0, up, cap);
        }
        return (h0, f, cap);
    }

    /// <summary>
    /// Liczba części: Auto = reguła automatyczna (jak do 1.7.5), Off = 1 plik,
    /// On = najmniej części, przy których każda ma pełną rozdzielczość (oryginalną albo wybraną) i 30 kl./s przy FPS „auto”;
    /// gdyby trzeba było więcej niż 10 – 10 części, a jakość spada.
    /// </summary>
    public static int PartsFor(int srcW, int srcH, double totalSeconds, double speed, string fps, int maxHeight, VideoCodec codec,
        SizeWindow? window, bool audio, SplitMode mode, double factor = 1)
    {
        if (window == null || mode == SplitMode.Off) return 1;
        int auto = SuggestParts(srcW, srcH, totalSeconds, speed, fps, window, audio, codec, factor);
        if (mode == SplitMode.Auto || auto > 1) return auto; // „Podziel” na klipie, który i tak jest dzielony = to samo co automat
        for (int n = 1; n <= MaxParts; n++)
        {
            var p = PlanFor(srcW, srcH, totalSeconds / n, speed, fps, maxHeight, codec, window, audio);
            if (p.Height >= p.CapHeight && (fps != "auto" || p.Fps >= 30)) return n;
        }
        return MaxParts;
    }

    public const int MaxParts = 10; // Discord przyjmuje do 10 załączników w jednej wiadomości

    /// <summary>
    /// Na ile części podzielić film, żeby nie trzeba było mocno go kompresować. 1 = bez dzielenia.
    /// Dzielimy, gdy cały film zmieściłby się dopiero poniżej 540p; części dobieramy tak, żeby każda miała co najmniej 720p
    /// (albo rozdzielczość źródła, jeśli mniejsza).
    /// </summary>
    public static async Task<int> SuggestPartsAsync(ConvertRequest req, CancellationToken ct = default)
    {
        if (req.Window == null) return 1;
        var info = await MediaInfo.ProbeAsync(req.Input, ct);
        bool audio = req.IncludeAudio && info.HasAudio;
        int srcW = req.Crop?.W ?? info.Width, srcH = req.Crop?.H ?? info.Height;
        double total = Math.Max(0.1, req.Length);
        return SuggestParts(srcW, srcH, total, req.Speed, req.Fps, req.Window, audio, req.Codec, req.ContentFactor ?? 1);
    }

    internal static int SuggestParts(int srcW, int srcH, double totalSeconds, double speed, string fps, SizeWindow window, bool audio, VideoCodec codec, double factor = 1)
        => SuggestPartsCore(srcW, srcH, totalSeconds, speed, fps, window, audio, codec);

    /// <summary>Liczba części – zawsze według reguł 1.7.6 (próbka ruchu zmienia tylko rozdzielczość w obrębie części, nie liczbę plików).</summary>
    private static int SuggestPartsCore(int srcW, int srcH, double totalSeconds, double speed, string fps, SizeWindow window, bool audio, VideoCodec codec, double factor = 1)
    {
        // „Mocna kompresja” = rozdzielczość poniżej 540p albo (przy FPS „auto”) mniej niż 15 klatek na sekundę.
        bool autoFps = fps == "auto";
        bool Good(int parts, int minH)
        {
            double partSec = totalSeconds / parts;
            double kbps = EstimateVideoKbps(window, partSec / speed, audio);
            double f = AutoFps(fps, partSec);
            return SmartHeight(srcW, srcH, srcH, kbps, f, codec, factor) >= minH && (!autoFps || f >= 15);
        }
        if (Good(1, Math.Min(540, srcH))) return 1;
        int want = Math.Min(720, srcH);
        for (int n = 2; n <= MaxParts; n++)
            if (Good(n, want)) return n;
        return MaxParts;
    }

    /// <summary>Ile kb/s na obraz wypada przy danym limicie i długości filmu (do podglądu w edytorze).</summary>
    public static int EstimateVideoKbps(SizeWindow? window, double effectiveSeconds, bool audio)
    {
        if (window == null || effectiveSeconds <= 0.05) return 0;
        var r = window.Target * 8.0 / effectiveSeconds / 1000 - (audio ? AudioK : 0);
        return (int)Math.Max(0, r);
    }

    // CALC_START_RATE z .bat
    private static int StartRate(long targetBytes, Plan plan)
    {
        var audioK = plan.Audio ? AudioK : 0;
        var r = (int)Math.Floor(targetBytes * 8 / plan.EffectiveDuration / 1000 - audioK - 64);
        return Math.Clamp(r, MinRate, MaxRate);
    }

    /// <summary>Koduje; gdy enkoder padnie (np. sterownik AMD/Intel nie obsłuży opcji), przechodzi na następny z listy.</summary>
    private static async Task<long> EncodeWithFallbackAsync(ConvertRequest req, Plan plan, int cq, int? rate, string work,
        IProgress<ConvertProgress> progress, int iter, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return await EncodeAsync(req, plan, cq, rate, work, progress, iter, ct);
            }
            catch (InvalidOperationException ex) when (!ct.IsCancellationRequested && plan.Fallbacks.Count > 0)
            {
                var (name, kind) = plan.Fallbacks.Dequeue();
                progress.Report(new ConvertProgress($"    {plan.Encoder} nie zadziałał ({ex.Message.Split('\n').Last(l => l.Trim().Length > 0).Trim()}) – przechodzę na {name}.", null, true));
                plan.Encoder = name;
                plan.Kind = kind;
            }
        }
    }

    private static async Task<long> EncodeAsync(ConvertRequest req, Plan plan, int cq, int? rate, string work,
        IProgress<ConvertProgress> progress, int iter, CancellationToken ct)
    {
        if (File.Exists(work)) File.Delete(work);

        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1" };
        var vf = new List<string>();
        if (plan.Height is { } h) vf.Add($"scale=-2:'min({h},ih)':flags=lanczos");
        else vf.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2"); // yuv420p wymaga parzystych wymiarów
        vf.Add($"fps={plan.FpsText}");
        AddInputAndGraph(args, req, string.Join(",", vf), plan.Audio);

        args.AddRange(new[] { "-c:v", plan.Encoder });
        args.AddRange(VideoOptions(plan, cq, rate));
        args.AddRange(new[] { "-g", plan.Gop.ToString() });
        if (plan.Kind is EncKind.Amf or EncKind.Qsv) args.AddRange(new[] { "-pix_fmt", "nv12" });
        else args.AddRange(new[] { "-pix_fmt", "yuv420p", "-bf", "2" });

        if (plan.Audio)
        {
            var atempo = AtempoChain(req.Speed);
            // przy własnym miksie atempo jest już w grafie (AddInputAndGraph)
            if (atempo != null && !AudioInGraph(req)) args.AddRange(new[] { "-af", atempo });
            args.AddRange(new[] { "-c:a", "libopus", "-b:a", $"{AudioK}k", "-vbr", "on" });
        }
        else args.Add("-an");

        args.AddRange(new[] { "-movflags", "+faststart", work });

        var total = plan.EffectiveDuration;
        var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args, ct, line =>
        {
            if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us) && us > 0)
            {
                var pct = Math.Clamp(us / 1_000_000.0 / total * 100, 0, 100);
                progress.Report(new ConvertProgress($"Próba {iter}: kodowanie… {pct:0}%", pct));
            }
        });
        if (r.ExitCode != 0 || !File.Exists(work))
            throw new InvalidOperationException(
                $"Błąd kodowania ({plan.Encoder}, CQ/CRF {cq}, bitrate {rate?.ToString() ?? "-"} kb/s).\n\n{r.StdErr.Trim()}");
        return new FileInfo(work).Length;
    }

    /// <summary>
    /// Wejście (przycięcie) + graf obrazu: rysunki (PNG w układzie źródła, PRZED kadrem – zostają na swoim miejscu),
    /// potem kadr, przyspieszenie i <paramref name="tail"/> (skala / FPS / paleta GIF…). Wspólne dla filmu i animacji.
    /// </summary>
    /// <summary>
    /// 2.1.1: gblur w FFmpeg (szybka ścieżka AVX2 / AVX-512) psuje płaszczyzny niższe niż 16 wierszy – wpisuje pasy śmieci,
    /// a w yuv420p kolor ma połowę wysokości, więc prostokąt rozmycia niższy niż 32 px dawał zielone kreski.
    /// Niskie łatki rozciągamy w pionie (powielenie wierszy), rozmywamy z tą samą siłą (sigmaV × k) i zmniejszamy z powrotem.
    /// Prostokąty od 32 px – dokładnie to samo polecenie co wcześniej.
    /// </summary>
    internal const int GblurMinRows = 32;
    /// <summary>Do testów: stare polecenie (bez obejścia) – żeby test pokazał, że wykrywa zielone paski.</summary>
    internal static bool TestOldGblur;

    /// <summary>
    /// Jedno rozmycie w grafie filtrów: pikseloza (zmniejszenie = średnia bloku) → szum na średnich (losowy przy każdej
    /// konwersji) → powiększenie bez wygładzania → rozmycie Gaussa → nałożenie w miejscu prostokąta. Wyjście: [bo{i}].
    /// </summary>
    internal static string BlurFragment(BlurArea b, int i, string prev, string enable, int seed)
    {
        int cw = Math.Max(1, (int)Math.Ceiling(b.W / (double)b.Block)), ch = Math.Max(1, (int)Math.Ceiling(b.H / (double)b.Block));
        return $"{prev}split[bm{i}][bs{i}];[bs{i}]crop={b.W}:{b.H}:{b.X}:{b.Y},scale={cw}:{ch}:flags=area,noise=c0s=14:c0f=u:all_seed={seed}," +
               $"scale={b.W}:{b.H}:flags=neighbor,{GblurSafe(b.W, b.H, b.Sigma)}[bb{i}];" +
               $"[bm{i}][bb{i}]overlay={b.X}:{b.Y}" + (enable.Length > 0 ? ":" + enable : "") + $"[bo{i}];";
    }

    internal static string GblurSafe(int w, int h, double sigma)
    {
        if (h >= GblurMinRows || TestOldGblur) return $"gblur=sigma={FFmpeg.Inv(sigma, "0.##")}";
        int k = (GblurMinRows + h - 1) / h;
        return $"scale={w}:{h * k}:flags=neighbor,gblur=sigma={FFmpeg.Inv(sigma, "0.##")}:sigmaV={FFmpeg.Inv(sigma * k, "0.##")},scale={w}:{h}:flags=area";
    }

    private static int BlurSeed() => System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue);

    internal static void AddInputAndGraph(List<string> args, ConvertRequest req, string tail, bool mapAudio)
    {
        if (req.TrimStart > 0.001) args.AddRange(new[] { "-ss", FFmpeg.Inv(req.TrimStart, "0.000") });
        args.AddRange(new[] { "-t", FFmpeg.Inv(req.TrimEnd - req.TrimStart, "0.000"), "-i", req.Input });

        var pre = new List<string>();
        if (req.Crop is { } c) pre.Add(c.Filter);
        // 1.9.0: płynne przybliżenie – po kadrze (w jego granicach), przed przyspieszeniem i skalowaniem;
        // rysunki i rozmycia są nałożone wcześniej, więc jadą razem z obrazem
        if (req.Zoom is { Active: true } z)
        {
            var frame = req.Crop is { } cr ? new System.Windows.Rect(cr.X, cr.Y, cr.W, cr.H) : new System.Windows.Rect(0, 0, z.SourceWidth, z.SourceHeight);
            var path = new ZoomPath(z.Blocks, frame);
            if (!path.IsEmpty && path.Keys.Any(k => k.T > req.TrimStart && k.T - 0 < req.TrimEnd + 1))
            {
                double fps = z.Fps > 1 ? z.Fps : 30;
                pre.Add($"fps={FFmpeg.Inv(fps, "0.###")}");
                pre.Add(path.Filter(fps, req.TrimStart));
            }
        }
        // 2.1.0: wycięcia – po rysunkach, rozmyciach i przybliżeniu (liczą czas na osi źródła), przed przyspieszeniem
        var cuts = req.LocalCuts;
        if (cuts.Count > 0) pre.Add(Nagrywarka.Cuts.VideoFilter(cuts));
        if (Math.Abs(req.Speed - 1) > 0.001) pre.Add($"setpts=PTS/{FFmpeg.Inv(req.Speed)}");
        var chain = string.Join(",", pre.Append(tail).Where(x => x.Length > 0));

        // Rysunki (strzałki / ramki): przezroczyste PNG nakładane PRZED kadrem, przyspieszeniem i skalowaniem,
        // w czasie liczonym od nowego początku (przycięcie). Bez rysunków – ta sama ścieżka co wcześniej.
        var overlays = (req.Overlays ?? Array.Empty<OverlayImage>())
            .Select(o => (o.Png, S: Math.Max(0, o.Start - req.TrimStart), E: o.End - req.TrimStart))
            .Where(o => o.E > 0 && o.S < req.TrimEnd - req.TrimStart && File.Exists(o.Png))
            .ToList();
        // 1.8.0: suwaki głośności – dźwięk z osobnych ścieżek przez filter_complex ([aout]);
        // odszumiony mikrofon to dodatkowe wejście (po rysunkach), przycięte jak film
        int micInput = -1;
        if (mapAudio && req.Mix?.MicFile is { } micFile && File.Exists(micFile))
        {
            micInput = 1 + overlays.Count;
        }
        var audioGraph = mapAudio ? AudioGraph(req, micInput) : null;
        void AddMicInput()
        {
            if (micInput < 0) return;
            if (req.TrimStart > 0.001) args.AddRange(new[] { "-ss", FFmpeg.Inv(req.TrimStart, "0.000") });
            args.AddRange(new[] { "-t", FFmpeg.Inv(req.TrimEnd - req.TrimStart, "0.000"), "-i", req.Mix!.MicFile! });
        }
        string audioMap = audioGraph != null ? "[aout]" : "0:a:0?";
        // 1.9.0: rozmycia – na samym początku (pod rysunkami), w układzie źródła, w czasie od nowego początku
        var blurs = (req.Blurs ?? Array.Empty<BlurArea>())
            .Select(b => b with { Start = Math.Max(0, b.Start - req.TrimStart), End = b.End - req.TrimStart })
            .Where(b => b.End > 0 && b.Start < req.TrimEnd - req.TrimStart && b.W >= 2 && b.H >= 2)
            .ToList();
        if (overlays.Count == 0 && blurs.Count == 0)
        {
            AddMicInput();
            args.AddRange(new[] { "-map", "0:v:0" });
            if (audioGraph != null) args.AddRange(new[] { "-filter_complex", audioGraph });
            if (mapAudio) args.AddRange(new[] { "-map", audioMap });
            args.AddRange(new[] { "-vf", chain });
        }
        else
        {
            foreach (var o in overlays) args.AddRange(new[] { "-i", o.Png });
            AddMicInput();
            var fc = new System.Text.StringBuilder();
            string prev = "[0:v]";
            for (int i = 0; i < blurs.Count; i++)
            {
                var b = blurs[i];
                string en = $"enable='between(t,{FFmpeg.Inv(b.Start, "0.000")},{FFmpeg.Inv(b.End, "0.000")})'";
                fc.Append(BlurFragment(b, i, prev, en, BlurSeed()));
                prev = $"[bo{i}]";
            }
            for (int i = 0; i < overlays.Count; i++)
            {
                var (_, s, e) = overlays[i];
                fc.Append($"{prev}[{i + 1}:v]overlay=0:0:enable='between(t,{FFmpeg.Inv(s, "0.000")},{FFmpeg.Inv(e, "0.000")})'[o{i}];");
                prev = $"[o{i}]";
            }
            fc.Append($"{prev}{chain}[vout]");
            if (audioGraph != null) fc.Append(';').Append(audioGraph);
            args.AddRange(new[] { "-filter_complex", fc.ToString(), "-map", "[vout]" });
            if (mapAudio) args.AddRange(new[] { "-map", audioMap });
        }
    }

    /// <summary>Czy dźwięk idzie przez filter_complex ([aout]) – wtedy atempo jest w grafie, nie w -af.</summary>
    private static bool AudioInGraph(ConvertRequest req) => req.HasCuts || req.Mix?.Graph(null) != null;

    /// <summary>
    /// Graf dźwięku dający [aout]: suwaki głośności (AudioMix), 2.1.0: wycięcia, atempo. null = zwykła ścieżka 0 (jak w 1.7.6).
    /// Bez wycięć – dokładnie ten sam graf co w 2.0.1.
    /// </summary>
    private static string? AudioGraph(ConvertRequest req, int micInput)
    {
        var atempo = AtempoChain(req.Speed);
        var cuts = req.LocalCuts;
        if (cuts.Count == 0) return req.Mix?.Graph(atempo, micInput);
        var mix = req.Mix?.Graph(null, micInput);
        string src = "[0:a:0]";
        string head = "";
        if (mix != null)
        {
            head = mix[..mix.LastIndexOf("[aout]", StringComparison.Ordinal)] + "[amx];";
            src = "[amx]";
        }
        return head + Nagrywarka.Cuts.AudioGraph(cuts, req.TrimEnd - req.TrimStart, src, "[aout]", atempo);
    }

    // SET_ENCODER_OPTIONS z .bat
    private static IEnumerable<string> VideoOptions(Plan plan, int cq, int? rate)
    {
        var q = cq.ToString();
        string[] Cap(int r) => new[] { "-b:v", $"{r}k", "-maxrate", $"{r}k", "-bufsize", $"{r}k" };
        switch (plan.Kind)
        {
            case EncKind.Nvenc:
            {
                var list = new List<string> { "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", q, "-multipass", "2" };
                if (rate is { } r) list.AddRange(Cap(r));
                else list.AddRange(new[] { "-b:v", "0" });
                return list;
            }
            case EncKind.Amf:
            {
                var list = new List<string> { "-quality", "quality" };
                if (rate is { } r) list.AddRange(new[] { "-rc", "vbr_peak", "-b:v", $"{r}k", "-maxrate", $"{r}k", "-bufsize", $"{2 * r}k" });
                else
                {
                    // av1_amf ma skalę QP 0–255 (h264/hevc 0–51)
                    var qp = plan.Encoder.StartsWith("av1") ? (cq * 4).ToString() : q;
                    list.AddRange(new[] { "-rc", "cqp", "-qp_i", qp, "-qp_p", qp });
                    if (plan.Encoder.StartsWith("h264")) list.AddRange(new[] { "-qp_b", qp });
                }
                return list;
            }
            case EncKind.Qsv:
            {
                var list = new List<string> { "-preset", "slow" };
                if (rate is { } r) list.AddRange(new[] { "-b:v", $"{r}k", "-maxrate", $"{r}k", "-bufsize", $"{2 * r}k" });
                else list.AddRange(new[] { "-global_quality", q });
                return list;
            }
            default:
            {
                var list = plan.Encoder switch
                {
                    // SVT-AV1: CRF z limitem bitrate („capped CRF”) – wielokrotnie szybszy od libaom
                    "libsvtav1" => new List<string> { "-preset", "8", "-crf", q },
                    "libx265" => new List<string> { "-preset", "medium", "-crf", q },
                    _ => new List<string> { "-preset", "slow", "-crf", q },
                };
                if (rate is { } r)
                {
                    if (plan.Encoder == "libsvtav1") list.AddRange(new[] { "-maxrate", $"{r}k", "-bufsize", $"{2 * r}k" });
                    else list.AddRange(Cap(r));
                }
                return list;
            }
        }
    }

    /// <summary>atempo przyjmuje maks. 2.0, więc większe przyspieszenia składamy z kilku filtrów (jak w .bat).</summary>
    private static string? AtempoChain(double speed)
    {
        if (Math.Abs(speed - 1) < 0.001) return null;
        var parts = new List<string>();
        var s = speed;
        while (s > 2.0) { parts.Add("atempo=2"); s /= 2.0; }
        parts.Add($"atempo={FFmpeg.Inv(s, "0.####")}");
        return string.Join(",", parts);
    }

    private static string Mb(long bytes) => (bytes / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture);
}
