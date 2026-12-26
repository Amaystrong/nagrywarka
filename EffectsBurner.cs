using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Nagrywarka;

/// <summary>
/// 1.9.0: efekty (podświetlenie kursora, kliknięcia, klawisze) w trybie nagrywania OKNA.
/// Windows Graphics Capture nagrywa samo okno – okienka efektów na ekranie do niego nie trafiają – więc po zatrzymaniu
/// efekty są wtapiane w nagranie jednym przebiegiem FFmpeg (ten sam koder co przy nagrywaniu, dźwięk kopiowany):
///  - podświetlenie: jeden obrazek przesuwany poleceniami sendcmd (overlay x/y), znika po 0,6 s bezruchu,
///  - kliknięcia: klatki pierścienia (ten sam wygląd i czas 360 ms co na ekranie) w 3 torach (crop + overlay),
///  - klawisze: stany „pigułek” jako obrazki w strumieniu concat (wygląd i zasady jak na ekranie: ×2, maks. 3, 1,5 s).
/// </summary>
public static class EffectsBurner
{
    private const int Lanes = 3;
    /// <summary>Do testów: zostaw pliki pośrednie (obrazki, polecenia) w folderze „efekty”.</summary>
    internal static bool TestKeepFiles;
    private const double RippleSeconds = 0.36, HighlightIdle = 0.6, PillSeconds = 1.5, PillFade = 0.3;

    public sealed record Result(bool Done, string Info);

    public static bool HasWork(InputLog log, AppSettings s) =>
        (s.EffectCursor && log.CursorSamples.Count > 0) || (s.EffectClicks && log.Clicks.Count > 0) || (s.EffectKeys && log.Keys.Count > 0)
        || (s.ShowCursor && log.SystemCursor.Any(c => c.Visible));

    /// <summary>Wtapia efekty w <paramref name="video"/> (plik zostaje podmieniony). Przy błędzie zostaje nagranie bez efektów.</summary>
    public static async Task<Result> BurnAsync(string video, InputLog log, AppSettings s, double stopClock, string encoder, IProgress<double>? progress = null)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(video)!, "efekty");
        try
        {
            Directory.CreateDirectory(dir);
            double dur = await FFmpeg.GetDurationAsync(video);
            int fps = Math.Clamp(s.RecordFps, 5, 120);
            int W = log.OutputWidth, H = log.OutputHeight;
            double V(double clock) => InputLog.VideoTime(clock, dur, stopClock);
            var cursor = s.EffectCursor ? log.CursorSamples.Select(c => c with { Clock = V(c.Clock) }).ToList() : new();
            var clicks = s.EffectClicks ? log.Clicks.Select(c => c with { Clock = V(c.Clock) }).Where(c => c.Clock > -RippleSeconds && c.Clock < dur).ToList() : new();
            var keys = s.EffectKeys ? log.Keys.Select(k => k with { Clock = V(k.Clock) }).Where(k => k.Clock < dur).ToList() : new();
            double scale = cursor.FirstOrDefault()?.Scale ?? DefaultScale(log);
            var sys = s.ShowCursor ? log.SystemCursor.Select(c => c with { Clock = V(c.Clock) }).ToList() : new();
            var shapes = log.Shapes.All;

            var plan = await RunSta(() => Prepare(dir, s, W, H, fps, scale, cursor, clicks, keys, dur, sys, shapes));
            if (plan.Inputs.Count == 0) return new Result(false, "brak efektów do wtopienia");

            var output = System.IO.Path.Combine(dir, "z-efektami.mp4");
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-i", video };
            args.AddRange(plan.Inputs);
            args.AddRange(new[] { "-filter_complex", plan.Graph, "-map", "[vout]", "-map", "0:a?" });
            args.AddRange(EncoderArgs(encoder));
            args.AddRange(new[] { "-c:a", "copy", "-map_metadata", "0", "-movflags", "+faststart", "-t", FFmpeg.Inv(dur, "0.000"), output });
            var r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args, default, line =>
            {
                if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us) && us > 0)
                    progress?.Report(Math.Clamp(us / 1e6 / Math.Max(0.1, dur), 0, 1));
            });
            if (r.ExitCode != 0 && encoder != "libx264")
            {
                Log.Write($"efekty: {encoder} nie zadziałał, próba na procesorze – {r.StdErr.Trim()}");
                int at = args.IndexOf("-c:v");
                args.RemoveRange(at, args.IndexOf("-c:a") - at);
                args.InsertRange(at, EncoderArgs("libx264"));
                r = await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, args);
            }
            if (r.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
                return new Result(false, "błąd wtapiania efektów: " + r.StdErr.Trim());
            File.Copy(output, video, true);
            return new Result(true, $"kursor Windows {sys.Count} poz. / {shapes.Count} kształtów, podświetlenie {cursor.Count} poz., kliknięcia {clicks.Count}, klawisze {keys.Count}, {plan.KeyStates} stanów napisów");
        }
        catch (Exception ex) { return new Result(false, "wyjątek: " + ex.Message); }
        finally { if (!TestKeepFiles) try { Directory.Delete(dir, true); } catch { } }
    }

    private static double DefaultScale(InputLog log) => 1;

    internal static string[] EncoderArgs(string encoder) => encoder switch
    {
        "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0", "-profile:v", "high", "-pix_fmt", "yuv420p" },
        "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", "speed", "-rc", "cqp", "-qp_i", "19", "-qp_p", "19", "-qp_b", "19", "-pix_fmt", "nv12" },
        "h264_qsv" => new[] { "-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "19", "-pix_fmt", "nv12" },
        _ => new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p" },
    };

    private sealed record Plan(List<string> Inputs, string Graph, int KeyStates);

    private static Task<T> RunSta<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>();
        var t = new Thread(() => { try { tcs.SetResult(f()); } catch (Exception ex) { tcs.SetException(ex); } });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        return tcs.Task;
    }

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static Plan Prepare(string dir, AppSettings s, int W, int H, int fps, double scale,
        List<InputLog.CursorSample> cursor, List<InputLog.Click> clicks, List<InputLog.KeyPress> keys, double dur,
        List<InputLog.SysCursor>? sys = null, IReadOnlyList<CursorShapes.Shape>? shapes = null)
    {
        var inputs = new List<string>();
        var cmds = new List<(double T, string Cmd)>();
        var fc = new StringBuilder();
        string prev = "[0:v]";
        int idx = 1, step = 0;
        string Next() => $"[e{step++}]";

        // --- podświetlenie kursora ---
        if (cursor.Count > 0)
        {
            int size = Math.Max(8, (int)Math.Round(Math.Clamp(s.HighlightSize, 16, 160) * scale));
            var png = System.IO.Path.Combine(dir, "kursor.png");
            SavePng(png, size, size, dc => DrawHighlight(dc, size, ParseColor(s.HighlightColor), Math.Clamp(s.HighlightOpacity, 10, 60) / 100.0));
            inputs.AddRange(new[] { "-loop", "1", "-framerate", fps.ToString(), "-i", png });
            string Off() => "overlay@hl x -10000, overlay@hl y -10000";
            double lastMove = double.NegativeInfinity;
            foreach (var c in cursor)
            {
                double t = Math.Max(0, c.Clock);
                if (!c.Visible) { cmds.Add((t, Off())); lastMove = double.NegativeInfinity; continue; }
                cmds.Add((t, $"overlay@hl x {N(Math.Round(c.X - size / 2.0))}, overlay@hl y {N(Math.Round(c.Y - size / 2.0))}"));
                lastMove = t;
                // ukrycie po bezruchu – jeśli do tego czasu nie było kolejnego ruchu
                var next = cursor.FirstOrDefault(n => n.Clock > c.Clock);
                if (next == null || next.Clock - c.Clock > HighlightIdle) cmds.Add((t + HighlightIdle + 0.15, Off()));
            }
            var o = Next();
            fc.Append($"{prev}[{idx}:v]overlay@hl=x=-10000:y=-10000:shortest=1{o};");
            prev = o; idx++;
        }

        // --- kliknięcia: klatki pierścienia w 3 kolorach (wiersze), 3 tory ---
        if (clicks.Count > 0)
        {
            int frames = Math.Max(4, (int)Math.Round(RippleSeconds * fps));
            int cell = Math.Max(16, (int)Math.Round(64 * scale));
            var colors = new[] { Color.FromRgb(0x58, 0x8B, 0xFF), Color.FromRgb(0xFF, 0x8A, 0x1E), Color.FromRgb(0x3B, 0xD1, 0x6F) };
            var png = System.IO.Path.Combine(dir, "klik.png");
            SavePng(png, cell * frames, cell * 3, dc =>
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                for (int row = 0; row < 3; row++)
                    for (int f = 0; f < frames; f++)
                    {
                        double p = ease.Ease((f + 0.5) / frames);
                        DrawRipple(dc, new Rect(f * cell, row * cell, cell, cell), colors[row], 0.25 + 0.75 * p, 1 - p, scale);
                    }
            });
            inputs.AddRange(new[] { "-loop", "1", "-framerate", fps.ToString(), "-i", png });
            int src = idx++;
            fc.Append($"[{src}:v]split={Lanes}" + string.Concat(Enumerable.Range(0, Lanes).Select(i => $"[rs{i}]")) + ";");
            var laneFree = new double[Lanes];
            var laneCmds = Enumerable.Range(0, Lanes).Select(_ => new List<(double T, string Cmd)>()).ToArray();
            int laneNext = 0;
            foreach (var c in clicks.OrderBy(c => c.Clock))
            {
                int lane = Enumerable.Range(0, Lanes).FirstOrDefault(i => laneFree[i] <= c.Clock, laneNext % Lanes);
                laneNext = lane + 1;
                laneFree[lane] = c.Clock + RippleSeconds;
                int row = Math.Clamp(c.Button, 0, 2);
                int x = (int)Math.Round(c.X - cell / 2.0), y = (int)Math.Round(c.Y - cell / 2.0);
                for (int f = 0; f < frames; f++)
                {
                    double t = c.Clock + f / (double)fps;
                    if (t < 0) continue;
                    // klatka pierścienia: polecenie w łańcuchu samego obrazka (dokładnie ta klatka), położenie: w łańcuchu nagrania
                    laneCmds[lane].Add((t, $"crop@rc{lane} x {f * cell}, crop@rc{lane} y {row * cell}"));
                    if (f == 0 || c.Clock < 0 && t - 1.0 / fps < 0) cmds.Add((t, $"overlay@ro{lane} x {x}, overlay@ro{lane} y {y}"));
                }
                cmds.Add((c.Clock + frames / (double)fps, $"overlay@ro{lane} x -10000, overlay@ro{lane} y -10000"));
            }
            for (int i = 0; i < Lanes; i++)
            {
                var o = Next();
                string send = "";
                if (laneCmds[i].Count > 0)
                {
                    var f = System.IO.Path.Combine(dir, $"tor{i}.txt");
                    WriteCmds(f, laneCmds[i]);
                    send = $"sendcmd=f='{Esc(f)}',";
                }
                fc.Append($"[rs{i}]{send}crop@rc{i}=w={cell}:h={cell}:x=0:y=0[rc{i}];{prev}[rc{i}]overlay@ro{i}=x=-10000:y=-10000:shortest=1{o};");
                prev = o;
            }
        }

        // --- 2.1.1: kursor Windows w nagraniu okna – tylko tam, gdzie był nad widoczną częścią okna ---
        if (sys != null && shapes is { Count: > 0 } && sys.Any(c => c.Visible))
        {
            double cs = sys.First(c => c.Visible).Scale;
            int cw = Math.Max(2, (int)Math.Ceiling(shapes.Max(x => x.Width) * cs)), ch = Math.Max(2, (int)Math.Ceiling(shapes.Max(x => x.Height) * cs));
            var png = System.IO.Path.Combine(dir, "kursor-windows.png");
            SavePng(png, cw * shapes.Count, ch, dc =>
            {
                for (int i = 0; i < shapes.Count; i++)
                {
                    var sh = shapes[i];
                    var bmp = BitmapSource.Create(sh.Width, sh.Height, 96, 96, PixelFormats.Bgra32, null, sh.Bgra, sh.Width * 4);
                    dc.DrawImage(bmp, new Rect(i * cw, 0, sh.Width * cs, sh.Height * cs));
                }
            });
            inputs.AddRange(new[] { "-loop", "1", "-framerate", fps.ToString(), "-i", png });
            int src = idx++;
            var shapeCmds = new List<(double T, string Cmd)>();
            int lastShape = -1;
            foreach (var c in sys)
            {
                double t = Math.Max(0, c.Clock);
                if (!c.Visible || c.Shape < 0 || c.Shape >= shapes.Count) { cmds.Add((t, "overlay@sc x -10000, overlay@sc y -10000")); continue; }
                var sh = shapes[c.Shape];
                if (c.Shape != lastShape) { shapeCmds.Add((t, $"crop@scc x {c.Shape * cw}")); lastShape = c.Shape; }
                cmds.Add((t, $"overlay@sc x {N(Math.Round(c.X - sh.HotX * cs))}, overlay@sc y {N(Math.Round(c.Y - sh.HotY * cs))}"));
            }
            string send = "";
            if (shapeCmds.Count > 0)
            {
                var f = System.IO.Path.Combine(dir, "kursor-ksztalt.txt");
                WriteCmds(f, shapeCmds);
                send = $"sendcmd=f='{Esc(f)}',";
            }
            var o = Next();
            int first = sys.First(c => c.Visible && c.Shape >= 0).Shape;
            fc.Append($"[{src}:v]{send}crop@scc=w={cw}:h={ch}:x={Math.Max(0, first) * cw}:y=0[scc];{prev}[scc]overlay@sc=x=-10000:y=-10000:shortest=1{o};");
            prev = o;
        }

        // --- klawisze ---
        int keyStates = 0;
        if (keys.Count > 0)
        {
            var states = KeyStates(keys, dur);
            double pillH = (22 * 1.333 + 17 + 3 + 6) * scale; // wysokość pigułki z marginesem (jak KeyWindow)
            int canvasH = ((int)Math.Ceiling(pillH * 3 + 8 * scale) + 1) & ~1;
            canvasH = Math.Min(canvasH, H & ~1);
            int top = s.KeyPosition switch
            {
                "Gora" => (int)Math.Max(H * 0.08, 60 * scale),
                "Srodek" => (H - canvasH) / 2,
                _ => H - (int)Math.Max(H * 0.06, 70 * scale) - canvasH,
            };
            top = Math.Clamp(top, 0, Math.Max(0, H - canvasH));
            var vAlign = s.KeyPosition switch { "Gora" => VerticalAlignment.Top, "Srodek" => VerticalAlignment.Center, _ => VerticalAlignment.Bottom };
            var list = new StringBuilder("ffconcat version 1.0\n");
            for (int i = 0; i < states.Count; i++)
            {
                var (t, pills) = states[i];
                var png = System.IO.Path.Combine(dir, $"klawisze{i:0000}.png");
                SaveElementPng(png, PillsElement(pills, W & ~1, canvasH, scale, vAlign), W & ~1, canvasH);
                double next = i + 1 < states.Count ? states[i + 1].T : dur + 1;
                list.Append($"file '{png.Replace("\\", "/").Replace("'", "'\\''")}'\nduration {N(Math.Max(0.001, next - t))}\n");
            }
            list.Append($"file '{System.IO.Path.Combine(dir, $"klawisze{states.Count - 1:0000}.png").Replace("\\", "/")}'\n");
            var listFile = System.IO.Path.Combine(dir, "klawisze.txt");
            File.WriteAllText(listFile, list.ToString());
            inputs.AddRange(new[] { "-f", "concat", "-safe", "0", "-i", listFile });
            var o = Next();
            fc.Append($"[{idx}:v]setpts=PTS-STARTPTS[kp];{prev}[kp]overlay=x=0:y={top}:eof_action=repeat{o};");
            prev = o; idx++;
            keyStates = states.Count;
        }

        if (inputs.Count == 0) return new Plan(inputs, "", 0);
        string graph = fc.ToString();
        if (cmds.Count > 0)
        {
            // sendcmd na początku łańcucha nagrania – czas = czas nagrania
            var cmdFile = System.IO.Path.Combine(dir, "polecenia.txt");
            WriteCmds(cmdFile, cmds);
            graph = $"[0:v]sendcmd=f='{Esc(cmdFile)}'[base];" + graph.Replace("[0:v]", "[base]");
        }
        graph = graph.TrimEnd(';').Replace(prev, "[vout]");
        return new Plan(inputs, graph, keyStates);
    }

    private static void WriteCmds(string file, List<(double T, string Cmd)> cmds) =>
        File.WriteAllText(file, string.Join("\n", cmds.OrderBy(c => c.T).GroupBy(c => Math.Round(c.T, 4))
            .Select(g => $"{N(g.Key)} [enter] {string.Join(", ", g.Select(c => c.Cmd))};")) + "\n");

    /// <summary>Ścieżka w opcji filtra: ukośniki i „:” poprzedzony „\”.</summary>
    private static string Esc(string path) => path.Replace("\\", "/").Replace(":", "\\:");

    /// <summary>Stany napisów z klawiszami w czasie – te same zasady co KeyWindow (×N, maks. 3, 1,5 s + 0,3 s zanikania).</summary>
    internal static List<(double T, List<(string Text, double Opacity)> Pills)> KeyStates(List<InputLog.KeyPress> keys, double dur)
    {
        var pills = new List<(string Combo, int Count, double Shown)>();
        var events = new List<(double T, List<(string, double)>)>();
        var times = new SortedSet<double>();
        // symulacja: zdarzenia klawiszy + chwile zanikania
        var sorted = keys.OrderBy(k => k.Clock).ToList();
        int ki = 0;
        double t = 0;
        List<(string, double)> Snapshot(double at) => pills
            .Where(p => at < p.Shown + PillSeconds + PillFade)
            .Select(p => (p.Count > 1 ? $"{p.Combo}  ×{p.Count}" : p.Combo, at < p.Shown + PillSeconds ? 1.0 : 0.5)).ToList();
        void Emit(double at)
        {
            var snap = Snapshot(at);
            if (events.Count > 0 && events[^1].Item2.SequenceEqual(snap)) return;
            events.Add((Math.Max(0, at), snap));
        }
        Emit(0);
        while (true)
        {
            double nextKey = ki < sorted.Count ? sorted[ki].Clock : double.PositiveInfinity;
            // najbliższa zmiana stanu przez czas (początek zanikania albo zniknięcie)
            double nextFade = pills.SelectMany(p => new[] { p.Shown + PillSeconds, p.Shown + PillSeconds + PillFade }).Where(x => x > t + 1e-6).DefaultIfEmpty(double.PositiveInfinity).Min();
            double next = Math.Min(nextKey, nextFade);
            if (double.IsInfinity(next) || next > dur) break;
            t = next;
            pills.RemoveAll(p => t >= p.Shown + PillSeconds + PillFade - 1e-6);
            if (next == nextKey)
            {
                var k = sorted[ki++];
                var last = pills.Count > 0 ? pills[^1] : default;
                if (pills.Count > 0 && last.Combo == k.Text) pills[^1] = (last.Combo, last.Count + 1, t);
                else
                {
                    if (pills.Count >= 3) pills.RemoveAt(0);
                    pills.Add((k.Text, 1, t));
                }
            }
            Emit(t);
        }
        return events;
    }

    // ---------- rysowanie ----------

    private static void SavePng(string path, int w, int h, Action<DrawingContext> draw)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) draw(dc);
        var rtb = new RenderTargetBitmap(Math.Max(1, w), Math.Max(1, h), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void DrawHighlight(DrawingContext dc, int size, Color color, double opacity)
    {
        byte fill = (byte)Math.Round(255 * opacity), ring = (byte)Math.Round(255 * Math.Min(1, opacity + 0.13));
        var r = new Rect(0.5, 0.5, size - 1, size - 1);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(fill, color.R, color.G, color.B)),
            new Pen(new SolidColorBrush(Color.FromArgb(ring, color.R, color.G, color.B)), 1), new Point(size / 2.0, size / 2.0), r.Width / 2, r.Height / 2);
    }

    private static void DrawRipple(DrawingContext dc, Rect cell, Color color, double s, double opacity, double scale)
    {
        dc.PushOpacity(Math.Clamp(opacity, 0, 1));
        double stroke = 3 * scale;
        double rad = (cell.Width - stroke) / 2 * s;
        var c = new Point(cell.X + cell.Width / 2, cell.Y + cell.Height / 2);
        dc.PushClip(new RectangleGeometry(cell));
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(50, color.R, color.G, color.B)), new Pen(new SolidColorBrush(color), stroke * s), c, rad, rad);
        dc.Pop();
        dc.Pop();
    }

    private static void SaveElementPng(string path, FrameworkElement el, int w, int h)
    {
        el.Measure(new Size(w, h));
        el.Arrange(new Rect(0, 0, w, h));
        el.UpdateLayout();
        var rtb = new RenderTargetBitmap(Math.Max(1, w), Math.Max(1, h), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    /// <summary>Napisy z klawiszami – ten sam wygląd co KeyWindow na ekranie (rozmiary DIP × skala).</summary>
    private static FrameworkElement PillsElement(List<(string Text, double Opacity)> pills, int w, int h, double scale, VerticalAlignment align)
    {
        var stack = new StackPanel { VerticalAlignment = align, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (text, opacity) in pills)
            stack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(225, 0x16, 0x17, 0x1C)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(160, 0x58, 0x65, 0xF2)),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 8, 18, 9),
                Margin = new Thickness(0, 3, 0, 3),
                HorizontalAlignment = HorizontalAlignment.Center,
                Opacity = opacity,
                Child = new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 22, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI") },
            });
        var host = new Grid { Width = w / scale, Height = h / scale, LayoutTransform = new ScaleTransform(scale, scale) };
        host.Children.Add(stack);
        return host;
    }

    private static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Color.FromRgb(0xFF, 0xD4, 0x00); }
    }
}
