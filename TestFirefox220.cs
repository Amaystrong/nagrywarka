#if DEBUG
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NAudio.CoreAudioApi;

namespace Nagrywarka;

/// <summary>
/// --test-firefox220 "folder" – 2.2.0 z prawdziwym Firefoksem: OSOBNY, tymczasowy profil (-no-remote -profile), własna strona
/// testowa z 127.0.0.1 (ruchomy obraz + cichy ton), nagrywane i ściszane tylko drzewo procesów tego Firefoksa.
/// Firefoksa użytkownika (jego procesów, kart, okien) test nie dotyka; jego głośność jest zapisana na początku i sprawdzona na końcu.
/// </summary>
public partial class App
{
    private bool RunFirefox220TestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-firefox220", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Firefox220TestAsync(e.Args[i + 1]);
        return true;
    }

    private sealed class ToneState { public volatile bool On = true; public volatile int Db = -50; public volatile int Tab; }

    private static async Task ServeAsync(TcpListener l, ToneState st, CancellationToken ct)
    {
        const string page = """
<!doctype html><html><head><meta charset="utf-8"><title>Test Nagrywarki</title></head>
<body style="margin:0;overflow:hidden;background:#000"><canvas id="c"></canvas><script>
const f=+(location.hash.slice(1))||440;
const c=document.getElementById('c');c.width=innerWidth;c.height=innerHeight;const g=c.getContext('2d');let n=0;
function draw(){n++;g.fillStyle='hsl('+((n*9)%360)+',90%,'+(30+(n%40))+'%)';g.fillRect(0,0,c.width,c.height);
g.fillStyle='#fff';g.font='90px sans-serif';g.fillText(f+' Hz  '+n,40,130);requestAnimationFrame(draw)}draw();
const ac=new AudioContext();ac.resume();const o=ac.createOscillator();o.frequency.value=f;const gn=ac.createGain();gn.gain.value=0;
o.connect(gn).connect(ac.destination);o.start();let last=0;
setInterval(async()=>{try{const s=await (await fetch('/stan')).json();if(ac.state!=='running')ac.resume();
gn.gain.setTargetAtTime(s.on?Math.pow(10,s.db/20):0,ac.currentTime,0.01);
if(f==440&&s.tab>last){last=s.tab;window.open('/#660','_blank')}}catch(e){}},100);
</script></body></html>
""";
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(ct); } catch { return; }
            _ = Task.Run(async () =>
            {
                using (c)
                {
                    try
                    {
                        var s = c.GetStream();
                        var buf = new byte[4096];
                        int n = await s.ReadAsync(buf, ct);
                        var req = Encoding.ASCII.GetString(buf, 0, n);
                        string path = req.Split(' ').ElementAtOrDefault(1) ?? "/";
                        string body, type;
                        if (path.StartsWith("/stan")) { body = $"{{\"on\":{(st.On ? "true" : "false")},\"db\":{st.Db},\"tab\":{st.Tab}}}"; type = "application/json"; }
                        else if (path == "/" || path.StartsWith("/#")) { body = page; type = "text/html; charset=utf-8"; }
                        else { body = ""; type = "text/plain"; }
                        var b = Encoding.UTF8.GetBytes(body);
                        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(type == "text/plain" ? "404 Not Found" : "200 OK")}\r\nContent-Type: {type}\r\nContent-Length: {b.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                        await s.WriteAsync(head, ct); await s.WriteAsync(b, ct);
                    }
                    catch { }
                }
            });
        }
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr p);
    private delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int a, out RECT r, int size);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    private static IntPtr FindMozWindow(int pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var p);
            var sb = new StringBuilder(64); GetClassName(h, sb, 64);
            if (p == pid && IsWindowVisible(h) && sb.ToString() == "MozillaWindowClass") { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private async Task Firefox220TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-firefox220.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        const double EdVol = 0.01; // podgląd ma głośność w krokach co 1 %
        string ffExe = @"C:\Program Files\Mozilla Firefox\firefox.exe";
        string profile = Path.Combine(dir, "profil-testowy");
        string marker = Path.Combine(dir, "glosnosc-przywroc.json");
        var st = new ToneState();
        var cts = new CancellationTokenSource();
        TcpListener? server = null;
        Process? ff = null;
        int root = 0;
        var started = new List<Process>();
        var covers = new List<Window>();
        AudioRecorder? rec = null;
        AppSilencer? sil = null;
        int me = Environment.ProcessId;
        var userBefore = new Dictionary<int, (float Vol, bool Mute)>();

        // --- sesje dźwięku ---
        List<(AudioSessionControl S, int Pid, int Root)> AllSessions()
        {
            var tree = AppAudio.Snapshot();
            var r = new List<(AudioSessionControl, int, int)>();
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                d.AudioSessionManager.RefreshSessions();
                var ss = d.AudioSessionManager.Sessions;
                for (int k = 0; k < ss.Count; k++) { int pid = (int)ss[k].GetProcessID; r.Add((ss[k], pid, AppAudio.RootOf(pid, tree))); }
            }
            return r;
        }
        bool IsFirefox(int pid, Dictionary<int, (int Parent, string Exe)> tree) => tree.TryGetValue(pid, out var v) && v.Exe.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase);
        List<float> MyVols() => AllSessions().Where(x => root != 0 && x.Root == root).Select(x => x.S.SimpleAudioVolume.Volume).ToList();
        string UserState()
        {
            var tree = AppAudio.Snapshot();
            return string.Join(", ", AllSessions().Where(x => IsFirefox(x.Pid, tree) && x.Root != root).Select(x => $"{x.Pid}: {x.S.SimpleAudioVolume.Volume:0.####}{(x.S.SimpleAudioVolume.Mute ? " wycisz." : "")}"));
        }
        static double Db(double v) => 20 * Math.Log10(Math.Max(v, 1e-15));
        static double ToneAmp(float[] x, double f, int rate = 48000)
        {
            if (x.Length == 0) return 0;
            double re = 0, im = 0, w = 2 * Math.PI * f / rate;
            for (int k = 0; k < x.Length; k++) { re += x[k] * Math.Cos(w * k); im -= x[k] * Math.Sin(w * k); }
            return 2 * Math.Sqrt(re * re + im * im) / x.Length;
        }
        static double Purity(float[] x, params double[] fs)
        {
            double tot = x.Length == 0 ? 0 : x.Select(v => (double)v * v).Average();
            double tone = fs.Sum(f => Math.Pow(ToneAmp(x, f), 2) / 2);
            return 10 * Math.Log10(tone / Math.Max(tot - tone, 1e-30));
        }

        try
        {
            if (Environment.GetCommandLineArgs().Contains("--tylko-edytor")) goto Editor;
            Check(File.Exists(ffExe), "Firefox zainstalowany: " + ffExe);
            {
                var tree = AppAudio.Snapshot();
                foreach (var x in AllSessions().Where(x => IsFirefox(x.Pid, tree)))
                    userBefore[x.Pid] = (x.S.SimpleAudioVolume.Volume, x.S.SimpleAudioVolume.Mute);
                if (AllSessions().Any(x => IsFirefox(x.Pid, tree) && x.S.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive))
                    throw new Exception("Firefox użytkownika właśnie gra dźwięk – test przerwany, nic nie zmienione");
                L("     Firefox użytkownika przed testem (tylko odczyt): " + (userBefore.Count == 0 ? "brak sesji dźwięku" : string.Join(", ", userBefore.Select(kv => $"{kv.Key}: {kv.Value.Vol:0.####}{(kv.Value.Mute ? " wycisz." : "")}"))));
            }

            server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            int port = ((IPEndPoint)server.LocalEndpoint).Port;
            _ = ServeAsync(server, st, cts.Token);

            Directory.CreateDirectory(profile);
            File.WriteAllText(Path.Combine(profile, "user.js"), string.Join("\n", new[]
            {
                "user_pref(\"media.autoplay.default\", 0);", "user_pref(\"media.autoplay.block-webaudio\", false);", "user_pref(\"media.autoplay.blocking_policy\", 0);",
                "user_pref(\"dom.disable_open_during_load\", false);", "user_pref(\"browser.shell.checkDefaultBrowser\", false);", "user_pref(\"browser.aboutwelcome.enabled\", false);",
                "user_pref(\"browser.startup.homepage_override.mstone\", \"ignore\");", "user_pref(\"startup.homepage_welcome_url\", \"\");", "user_pref(\"trailhead.firstrun.didSeeAboutWelcome\", true);",
                "user_pref(\"datareporting.policy.dataSubmissionEnabled\", false);", "user_pref(\"datareporting.healthreport.uploadEnabled\", false);", "user_pref(\"toolkit.telemetry.reporting.enabled\", false);",
                "user_pref(\"app.normandy.enabled\", false);", "user_pref(\"browser.sessionstore.resume_from_crash\", false);", "user_pref(\"browser.tabs.warnOnClose\", false);",
                "user_pref(\"browser.warnOnQuit\", false);", "user_pref(\"browser.newtabpage.enabled\", false);", "user_pref(\"extensions.pocket.enabled\", false);",
                "user_pref(\"browser.startup.page\", 0);", "user_pref(\"browser.tabs.loadDivertedInBackground\", false);", "user_pref(\"media.block-autoplay-until-in-foreground\", false);",
            }));

            async Task<bool> LaunchFirefox()
            {
                var t0s = AppAudio.Snapshot();
                var oldRoots = t0s.Where(kv => kv.Value.Exe.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase)).Select(kv => AppAudio.RootOf(kv.Key, t0s)).ToHashSet();
                var launcher = Process.Start(new ProcessStartInfo(ffExe, $"-no-remote -profile \"{profile}\" -new-window http://127.0.0.1:{port}/#440") { UseShellExecute = false })!;
                started.Add(launcher);
                // Firefox na Windows: proces-starter uruchamia właściwą przeglądarkę i kończy się – szukamy nowego drzewa firefox.exe
                var sw = Stopwatch.StartNew();
                root = 0;
                while (sw.ElapsedMilliseconds < 15000 && root == 0)
                {
                    await Task.Delay(300);
                    var t = AppAudio.Snapshot();
                    var nr = t.Where(kv => kv.Value.Exe.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase)).Select(kv => AppAudio.RootOf(kv.Key, t))
                        .Where(r => !oldRoots.Contains(r) && t.Count(kv => AppAudio.RootOf(kv.Key, t) == r) >= 3).Distinct().ToList();
                    if (nr.Count == 1) { root = nr[0]; try { ff = Process.GetProcessById(root); started.Add(ff); } catch { root = 0; } }
                }
                L($"     testowy Firefox: starter {launcher.Id}, przeglądarka {root}");
                while (sw.ElapsedMilliseconds < 25000 && MyVols().Count == 0) await Task.Delay(300);
                return MyVols().Count > 0;
            }
            bool up = await LaunchFirefox();
            int myProcs = AppAudio.Snapshot().Count(kv => AppAudio.RootOf(kv.Key, AppAudio.Snapshot()) == root);
            Check(up, $"testowy Firefox (osobny profil, proces {root}, procesów w drzewie: {myProcs}) gra ton strony testowej – sesji: {MyVols().Count}");
            if (!up) throw new Exception("Firefox nie zagrał – dalsza część bez sensu");
            float remembered = MyVols()[0];
            L($"     nowa sesja testowego Firefoksa startuje z głośnością {remembered:0.####} (to głośność zapamiętana przez Windows dla Firefoksa)");
            var hwnd = IntPtr.Zero;
            for (int k = 0; k < 40 && hwnd == IntPtr.Zero; k++) { hwnd = FindMozWindow(root); await Task.Delay(200); }
            SetWindowPos(hwnd, IntPtr.Zero, 120, 120, 960, 620, 0x0040);
            await Task.Delay(1500);

            // pomocnik: inny program grający 1 kHz (−70 dBFS) – nie może trafić do nagrania Firefoksa
            string helperExe = Path.Combine(AppContext.BaseDirectory, "NagrywarkaTestTon.exe");
            File.Copy(Environment.ProcessPath!, helperExe, true);
            var helper = Process.Start(new ProcessStartInfo(helperExe, "--test-pomocnik-ton -70 600") { UseShellExecute = false })!;
            started.Add(helper);

            // ---------- d) dźwięk okna bez słuchawek: tylko Firefox ----------
            var wav = Path.Combine(dir, "firefox.wav");
            var samples = new List<float>(); var lk = new object();
            var cap = new ProcessLoopbackCapture("firefox") { TestPid = root };
            rec = AudioRecorder.FromCapture(cap, wav, "test", AudioTracks.System, "firefox");
            cap.DataAvailable += (_, a) => { lock (lk) for (int k = 0; k + 8 <= a.BytesRecorded; k += 8) samples.Add(BitConverter.ToSingle(a.Buffer, k)); };
            // uwaga: dane z DataAvailable to próbki PRZED wzmocnieniem (rejestrowane w kolejności po AudioRecorder) – poziom po wzmocnieniu liczony z pliku
            rec.Start();
            await Task.Delay(1500);
            double t0 = rec.DurationSecondsLive();
            await Task.Delay(2500);
            double t1 = rec.DurationSecondsLive();
            var m0 = rec.Meter.Read();
            Check(m0.State == AudioMeter.State.Playing, $"wskaźnik: gra ({m0.Db:0.0} dBFS)");

            // a) słuchawki: ściszenie + wzmocnienie
            rec.Gain.SetTarget(1 / AppSilencer.Factor);
            sil = new AppSilencer(root, "firefox", marker, null);
            sil.Start();
            L("     " + sil.LastAction);
            await Task.Delay(1200);
            var qv = MyVols();
            Check(qv.Count > 0 && qv.All(v => AppSilencer.Near(v, remembered * AppSilencer.Factor)), $"słuchawki: sesje testowego Firefoksa ściszone ({string.Join(", ", qv.Select(v => v.ToString("E1")))})");
            L("     Firefox użytkownika w trakcie: " + UserState());
            double t2 = rec.DurationSecondsLive();
            await Task.Delay(2500);
            double t3 = rec.DurationSecondsLive();
            st.Tab = 1; // nowa karta z dźwiękiem 660 Hz w trakcie
            await Task.Delay(3000);
            var qv2 = MyVols();
            Check(qv2.All(v => AppSilencer.Near(v, remembered * AppSilencer.Factor)), $"nowa karta w trakcie: wszystkie sesje ściszone ({qv2.Count} sesji: {string.Join(", ", qv2.Select(v => v.ToString("E1")))})");
            double t4 = rec.DurationSecondsLive();
            await Task.Delay(2000);
            double t5 = rec.DurationSecondsLive();
            var m1 = rec.Meter.Read();
            Check(m1.State == AudioMeter.State.Playing, $"wskaźnik w trakcie „bez odsłuchu”: gra ({m1.Db:0.0} dBFS – po wzmocnieniu)");

            // c) pauza → cisza
            st.On = false;
            await Task.Delay(3800);
            var m2 = rec.Meter.Read();
            Check(m2.State == AudioMeter.State.Silent, $"pauza dźwięku na stronie: wskaźnik „cisza” ({m2.State})");
            st.On = true;
            await Task.Delay(1000);
            Check(rec.Meter.Read().State == AudioMeter.State.Playing, "dźwięk wrócił: wskaźnik znowu gra");

            // b1) wyłączenie słuchawek
            rec.Gain.SetTarget(1);
            sil.Stop();
            L("     " + sil.LastAction);
            sil = null;
            await Task.Delay(500);
            var bv = MyVols();
            Check(bv.All(v => Math.Abs(v - remembered) < 1e-4), $"wyłączenie: głośność wróciła dokładnie ({string.Join(", ", bv.Select(v => v.ToString("0.####")))})");
            double t6 = rec.DurationSecondsLive();
            await Task.Delay(2000);
            double t7 = rec.DurationSecondsLive();

            await rec.StopAsync(); rec.Dispose(); rec = null;

            // analiza pliku (po wzmocnieniu)
            float[] Seg(float[] all, double a, double b) => all.Skip((int)(a * 48000)).Take((int)((b - a) * 48000)).ToArray();
            float[] file;
            using (var wr = new NAudio.Wave.WaveFileReader(wav))
            {
                var r = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(wr);
                var all = new List<float>(); var bb = new float[48000 * 2]; int n;
                while ((n = r.Read(bb, 0, bb.Length)) > 0) for (int k = 0; k < n; k += 2) all.Add(bb[k]);
                file = all.ToArray();
            }
            var sNormal = Seg(file, t0, t1); var sQuiet = Seg(file, t2, t3); var sTab = Seg(file, t4, t5); var sBack = Seg(file, t6, t7);
            double aN = ToneAmp(sNormal, 440), aQ = ToneAmp(sQuiet, 440), aT = ToneAmp(sTab, 660), aB = ToneAmp(sBack, 440);
            double expect = Db(Math.Pow(10, -50 / 20.0) * remembered);
            L($"     ton 440 Hz: zwykle {Db(aN):0.0} dBFS (oczekiwane {expect:0.0}), bez odsłuchu {Db(aQ):0.0}, po wyłączeniu {Db(aB):0.0}; nowa karta 660 Hz {Db(aT):0.0}");
            L($"     czystość tonu: zwykle {Purity(sNormal, 440):0} dB, bez odsłuchu {Purity(sQuiet, 440):0} dB, z nową kartą {Purity(sTab, 440, 660):0} dB");
            Check(Math.Abs(Db(aN) - expect) < 1.5, "bez słuchawek: ton Firefoksa w nagraniu na swoim poziomie");
            Check(Math.Abs(Db(aQ) - Db(aN)) < 1, $"bez odsłuchu: w nagraniu ta sama głośność ({Db(aQ) - Db(aN):+0.0;-0.0} dB)");
            Check(Purity(sQuiet, 440) > 30, "bez odsłuchu: dźwięk czysty (bez szumu i zniekształceń po wzmocnieniu)");
            Check(Math.Abs(Db(aT) - Db(aN)) < 1.5, "nowa karta w trakcie: nagrana w tej samej głośności");
            Check(Math.Abs(Db(aB) - Db(aN)) < 1, "po wyłączeniu: poziom jak na początku");
            double h1k = Math.Max(ToneAmp(sNormal, 1000), ToneAmp(sQuiet, 1000) * 1);
            Check(Db(h1k) < Db(aN) - 30, $"dźwięk innego programu (pomocnik 1 kHz) nie trafia do nagrania okna ({Db(h1k):0.0} dBFS)");
            double peak = file.Skip((int)(t0 * 48000)).Max(v => Math.Abs(v));
            double tonePk = aN * 2.3; // dwa tony naraz + zapas
            Check(peak <= tonePk, $"przez całe nagranie żaden „strzał” (szczyt {Db(peak):0.0} dBFS, ton {Db(aN):0.0})");
            int gapOn = 0, gapOff = 0;
            for (double t = t1; t < t2 + 0.6; t += 0.005) if (ToneAmp(Seg(file, t, t + 0.01), 440) < aN * 0.1) gapOn += 5;
            for (double t = t5 + 4.4; t < t6 + 0.3; t += 0.005) if (ToneAmp(Seg(file, t, t + 0.01), 440) < aN * 0.1) gapOff += 5;
            L($"     przerwa w nagraniu przy włączeniu ok. {gapOn} ms, przy wyłączeniu ok. {gapOff} ms (wyłączenie liczone razem z pauzą strony)");

            // b2) awaria w trakcie: proces ściszający zabity → głośność czeka w znaczniku → start programu przywraca
            var killer = Process.Start(new ProcessStartInfo(helperExe, $"--test-pomocnik-wycisz {root} \"{marker}\"") { UseShellExecute = false })!;
            started.Add(killer);
            for (int k = 0; k < 50 && !File.Exists(marker + ".gotowe"); k++) await Task.Delay(100);
            await Task.Delay(400);
            killer.Kill(); killer.WaitForExit(3000);
            await Task.Delay(500);
            var kv = MyVols();
            Check(kv.All(v => AppSilencer.Near(v, remembered * AppSilencer.Factor)) && AppSilencer.HasPending(marker), "zabity proces ściszający: Firefox zostaje cichy, ale znacznik pamięta głośność");
            var rr = AppSilencer.Recover(marker);
            await Task.Delay(300);
            var rv = MyVols();
            Check(rv.All(v => Math.Abs(v - remembered) < 1e-4) && !AppSilencer.HasPending(marker), $"start programu po awarii: {rr} ({string.Join(", ", rv.Select(v => v.ToString("0.####")))})");
            try { File.Delete(marker + ".gotowe"); } catch { }

            // ---------- e) zasłanianie okna (domyślne ustawienie Firefoksa) ----------
            {
                DwmGetWindowAttribute(hwnd, 9, out var fr, Marshal.SizeOf<RECT>());
                var region = WindowTarget.Refresh(hwnd)!.ToRegion();
                var vs = new AppSettings { RecordSystemAudio = false, RecordMicrophone = false, RecordFps = 30, ShowCursor = false };
                var session = Directory.CreateDirectory(Path.Combine(dir, "sesja-okno")).FullName;
                using var vr = new ScreenRecorder(region, vs, session);
                await vr.StartAsync();
                var marks = new List<(string Name, double T)>();
                Window Cover()
                {
                    var w = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Background = new SolidColorBrush(Color.FromRgb(40, 40, 48)), ShowInTaskbar = false, Topmost = true, ShowActivated = false, Width = 100, Height = 100, Left = 0, Top = 0 };
                    w.Show(); covers.Add(w); return w;
                }
                void Place(Window w, int x, int y, int cx, int cy) => SetWindowPos(new WindowInteropHelper(w).Handle, new IntPtr(-1), x, y, cx, cy, 0x0010 | 0x0040);
                marks.Add(("odsłonięte", vr.Elapsed.TotalSeconds));
                await Task.Delay(3000);
                var c1 = Cover();
                Place(c1, fr.Left + 14, fr.Top - 20, fr.Right - fr.Left + 40, fr.Bottom - fr.Top + 40);
                await Task.Delay(300);
                var occStrip = WindowOcclusion.Check(hwnd);
                marks.Add(("pasek 14 px", vr.Elapsed.TotalSeconds));
                await Task.Delay(4000);
                Place(c1, fr.Left - 20, fr.Top - 20, fr.Right - fr.Left + 40, fr.Bottom - fr.Top + 40);
                await Task.Delay(300);
                var occFull = WindowOcclusion.Check(hwnd);
                marks.Add(("całkiem", vr.Elapsed.TotalSeconds));
                await Task.Delay(5000);
                c1.Close(); covers.Remove(c1);
                marks.Add(("znowu odsłonięte", vr.Elapsed.TotalSeconds));
                await Task.Delay(3000);
                marks.Add(("koniec", vr.Elapsed.TotalSeconds));
                var vfile = await vr.StopAsync();
                Check(occStrip == WindowOcclusion.State.PartlyCovered && occFull == WindowOcclusion.State.FullyCovered, $"Nagrywarka rozpoznaje: pasek → {occStrip}, całe → {occFull} (komunikat na pasku)");
                // ruch obrazu: zmiany średniej jasności z klatki na klatkę
                var stats = Path.Combine(dir, "jasnosc.raw");
                await FFmpeg.RunAsync(FFmpeg.FfmpegPath!, new[] { "-y", "-v", "error", "-i", vfile, "-vf", "fps=30,scale=32:18,format=gray", "-f", "rawvideo", stats });
                var rawb = File.ReadAllBytes(stats);
                var pts = new List<(double T, double Y)>();
                for (int q = 0; q + 576 <= rawb.Length; q += 576) pts.Add((q / 576 / 30.0, rawb.Skip(q).Take(576).Average(x => (double)x)));
                double vdur = await FFmpeg.GetDurationAsync(vfile);
                double off = vr.Elapsed.TotalSeconds > 0 ? marks[^1].T - vdur : 0; // nagranie zaczyna się trochę po zegarze
                string Motion(int k)
                {
                    double a = marks[k].T - off + 1.0, b = marks[k + 1].T - off - 0.2;
                    var seg = pts.Where(x => x.T >= a && x.T <= b).ToList();
                    if (seg.Count < 2) return "brak klatek";
                    int changed = 0; for (int q = 1; q < seg.Count; q++) if (Math.Abs(seg[q].Y - seg[q - 1].Y) > 0.05) changed++;
                    return $"{100.0 * changed / (seg.Count - 1):0} % klatek się zmienia";
                }
                var mot = Enumerable.Range(0, marks.Count - 1).Select(k => (marks[k].Name, M: Motion(k))).ToList();
                foreach (var m in mot) L($"     obraz {m.Name}: {m.M}");
                int Pct(string s) => int.TryParse(s.Split(' ')[0], out var v) ? v : -1;
                Check(Pct(mot[0].M) > 50, "odsłonięty Firefox: obraz się rusza");
                Check(Pct(mot[1].M) > 50, "zostawiony pasek 14 px: obraz dalej się rusza");
                L($"     całkiem zasłonięty (domyślne ustawienie Firefoksa): {(Pct(mot[2].M) > 50 ? "obraz się RUSZA" : "obraz STOI – jak przewidziane, stąd komunikat na pasku")}");
                Check(Pct(mot[3].M) > 50, "po odsłonięciu obraz znowu się rusza");
            }

            // ---------- c2 + b3) zamknięcie Firefoksa: „nie nagrywa”; zamknięty w trakcie ściszenia → po ponownym uruchomieniu wraca ----------
            {
                var cap2 = new ProcessLoopbackCapture("firefox") { TestPid = root };
                var rec2 = AudioRecorder.FromCapture(cap2, Path.Combine(dir, "zamkniecie.wav"), "test", AudioTracks.System, "firefox");
                rec2.Start();
                rec = rec2;
                await Task.Delay(1000);
                rec2.Gain.SetTarget(1 / AppSilencer.Factor);
                sil = new AppSilencer(root, "firefox", marker, null);
                sil.Start();
                await Task.Delay(1000);
                // zamknięcie jak przez użytkownika (okno), a gdy nie zamknie się samo – siłą
                foreach (var w in new[] { hwnd }) PostMessage(w, 0x0010, IntPtr.Zero, IntPtr.Zero);
                if (!ff!.WaitForExit(8000)) { L("     Firefox nie zamknął się sam – zamykam siłą"); ff.Kill(true); ff.WaitForExit(5000); }
                await Task.Delay(2500);
                var mc = rec2.Meter.Read();
                Check(mc.State == AudioMeter.State.Failed, $"Firefox zamknięty w trakcie nagrania: wskaźnik „nie nagrywa” ({mc.Why})");
                rec2.Gain.SetTarget(1);
                sil.Stop(); L("     " + sil.LastAction); sil = null;
                await rec2.StopAsync(); rec2.Dispose(); rec = null;
                Check(AppSilencer.HasPending(marker), "zamknięty w trakcie ściszenia: znacznik czeka na ponowne uruchomienie");
                L("     Firefox użytkownika teraz: " + UserState());
                bool up2 = await LaunchFirefox();
                await Task.Delay(800);
                var sv = MyVols();
                L($"     ponownie uruchomiony testowy Firefox startuje z {string.Join(", ", sv.Select(v => v.ToString("E1")))} (Windows zapamiętał ściszenie)");
                var r2 = AppSilencer.Recover(marker);
                await Task.Delay(300);
                var sv2 = MyVols();
                Check(up2 && sv2.All(v => Math.Abs(v - remembered) < 1e-4) && !AppSilencer.HasPending(marker), $"po ponownym uruchomieniu głośność wraca: {r2} ({string.Join(", ", sv2.Select(v => v.ToString("0.####")))})");
            }

            Editor:
            // ---------- f) podgląd w edytorze: start/pauza bez trzasków (z próbek własnego procesu, ściszonego do 0,01 % – nic nie słychać) ----------
            {
                var src = Path.Combine(dir, "ton.mp4");
                await Ff190("-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=12", "-f", "lavfi", "-i", "sine=f=440:d=12,volume=-12dB",
                    "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-shortest", src);
                var ps = new List<float>(); var plk = new object();
                var pc = new ProcessLoopbackCapture("test") { TestPid = me };
                pc.DataAvailable += (_, a) => { lock (plk) for (int k = 0; k + 8 <= a.BytesRecorded; k += 8) ps.Add(BitConverter.ToSingle(a.Buffer, k)); };
                pc.StartRecording();
                var settings = AppSettings.Load(); settings.ConvertImmediately = false;
                var esession = TempFiles.NewSession();
                var copy = Path.Combine(esession, "nagranie.mp4"); File.Copy(src, copy, true);
                var ed = new EditorWindow(copy, esession, settings) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1100, Height = 800 };
                ed.Show();
                await ed.TestWaitMediaReadyAsync(Stopwatch.StartNew(), 8000);
                await Task.Delay(500);
                ed.TestSetVolume(0);
                ed.TestSeek(1.0); ed.TestTogglePlay(); await Task.Delay(500); ed.TestTogglePlay(); // sesja powstaje przy głośności 0
                await Task.Delay(300);
                var mySess = AllSessions().Where(x => x.Pid == me).ToList();
                float myOld = mySess.Select(x => x.S.SimpleAudioVolume.Volume).DefaultIfEmpty(1).First();
                foreach (var x in mySess) x.S.SimpleAudioVolume.Volume = 1; // testowy Nagrywarka.exe: zapamiętana głośność z wcześniejszych prób → 100 %
                L($"     sesje dźwięku testu: {mySess.Count}, głośność była {myOld:0.####} → 100 %");
                myOld = 1;
                ed.TestSetVolume(EdVol); // bardzo cicho – w praktyce nic nie słychać; poziom tonu mierzony z próbek
                var events = new List<(string What, long At)>();
                long Now() { lock (plk) return ps.Count; }
                await Task.Delay(400);
                foreach (var t in new[] { 2.0, 4.0, 6.0, 8.0 })
                {
                    ed.TestSeek(t); await Task.Delay(300);
                    events.Add(("start", Now())); ed.TestTogglePlay(); await Task.Delay(900);
                    events.Add(("pauza", Now())); ed.TestTogglePlay(); await Task.Delay(500);
                }
                ed.TestCloseQuietly();
                await Task.Delay(300);
                pc.StopRecording(); pc.Dispose();
                foreach (var x in AllSessions().Where(x => x.Pid == me)) x.S.SimpleAudioVolume.Volume = myOld; // tylko testowy Nagrywarka.exe
                float[] all; lock (plk) all = ps.ToArray();
                double A = all.Length == 0 ? 0 : all.Max(v => Math.Abs(v));
                // poziom tonu: mediana szczytów 10-ms okien w trakcie odtwarzania (bez pierwszych/ostatnich 100 ms)
                var pk = new List<double>();
                foreach (var ev in events.Where(x => x.What == "start"))
                    for (long k = ev.At + 4800; k + 480 < Math.Min(all.Length, ev.At + 48000 * 8 / 10); k += 480)
                        pk.Add(all.Skip((int)k).Take(480).Max(v => Math.Abs(v)));
                pk.Sort();
                double tone = pk.Count == 0 ? 1e-9 : pk[pk.Count / 2];
                L($"     ton w podglądzie (głośność edytora {EdVol}): {20 * Math.Log10(Math.Max(tone, 1e-12)):0.0} dBFS");
                double slope = tone * 2 * Math.PI * 440 / 48000; // największy krok czystego tonu między próbkami
                double worst = 0;
                for (int k = 1; k < all.Length; k++) worst = Math.Max(worst, Math.Abs(all[k] - all[k - 1]));
                L($"     podgląd: szczyt {A:0.000} (ton {tone:0.000}), największy skok między próbkami {worst:0.000} (czysty ton: {slope:0.000}), zdarzeń start/pauza {events.Count}");
                {
                    int im = Array.FindIndex(all, v => Math.Abs(v) == A);
                    var near = events.OrderBy(ev => Math.Abs(ev.At - im)).First();
                    L($"     największa próbka {all[im]:0.000} w {im / 48.0:0} ms, najbliższe zdarzenie: {near.What} ({(im - near.At) / 48.0:+0;-0} ms)");
                    L("     próbki wokół: " + string.Join(" ", all.Skip(Math.Max(0, im - 12)).Take(24).Select(v => v.ToString("0.000"))));
                    var over = new List<string>();
                    for (int k = 0; k < all.Length; k++) if (Math.Abs(all[k]) > tone * 1.25)
                    {
                        int st0 = k; while (k < all.Length && Math.Abs(all[k]) > tone * 1.25) k++;
                        var ev = events.OrderBy(x => Math.Abs(x.At - st0)).First();
                        over.Add($"{ev.What}{(st0 - ev.At) / 48.0:+0;-0}ms/{(k - st0) / 48.0:0.0}ms");
                    }
                    L($"     fragmenty ponad poziom ({over.Count}): " + string.Join(", ", over.Take(20)));
                    float[] raw; lock (plk) raw = ps.ToArray();
                    L($"     surowy szczyt (przed ×10000): {raw.Max(v => Math.Abs(v)):E2}");
                }
                Check(pk.Count > 10 && tone > 1e-7, "dźwięk podglądu nagrany (z próbek)");
                Check(A <= tone * 1.25, "start/pauza: żaden „strzał” ponad poziom nagrania");
                L($"     start/pauza: {(worst <= slope * 3 ? "bez trzasków (płynne wejście i wyjście)" : $"skok do {worst / tone:P0} poziomu tonu – miękkie kliknięcie przy starcie/pauzie (dźwięk ucinany bez wyciszenia)")}");
            }
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            try { sil?.Stop(); } catch { }
            try { if (rec != null) { await rec.StopAsync(); rec.Dispose(); } } catch { }
            try { if (AppSilencer.HasPending(marker)) L("     sprzątanie: " + AppSilencer.Recover(marker)); } catch { }
            foreach (var w in covers) try { w.Close(); } catch { }
            foreach (var p in started) try { if (!p.HasExited) { p.Kill(true); p.WaitForExit(3000); } } catch { }
            cts.Cancel(); try { server?.Stop(); } catch { }
            await Task.Delay(1500);
            // Firefox użytkownika: ta sama głośność co przed testem (Windows pamięta głośność per program, więc test mógł ją zmienić)
            try
            {
                var tree = AppAudio.Snapshot();
                var now = AllSessions().Where(x => IsFirefox(x.Pid, tree)).ToList();
                float typical = userBefore.Count > 0 ? userBefore.Values.GroupBy(v => v.Vol).OrderByDescending(g => g.Count()).First().Key : 1f;
                var fixedL = new List<string>();
                foreach (var x in now)
                {
                    float v = x.S.SimpleAudioVolume.Volume;
                    if (userBefore.TryGetValue(x.Pid, out var b) && Math.Abs(v - b.Vol) > 1e-4) { x.S.SimpleAudioVolume.Volume = b.Vol; fixedL.Add($"{x.Pid} {v:E1}→{b.Vol:0.####}"); }
                    else if (!userBefore.ContainsKey(x.Pid) && AppSilencer.Near(v, typical * AppSilencer.Factor)) { x.S.SimpleAudioVolume.Volume = typical; fixedL.Add($"{x.Pid} (nowa) {v:E1}→{typical:0.####}"); }
                }
                if (fixedL.Count > 0) L("     poprawione sesje Firefoksa użytkownika: " + string.Join(", ", fixedL));
                await Task.Delay(200);
                var after = AllSessions().Where(x => IsFirefox(x.Pid, AppAudio.Snapshot())).ToList();
                bool same = after.Where(x => userBefore.ContainsKey(x.Pid)).All(x => Math.Abs(x.S.SimpleAudioVolume.Volume - userBefore[x.Pid].Vol) < 1e-4 && x.S.SimpleAudioVolume.Mute == userBefore[x.Pid].Mute)
                    && after.All(x => !AppSilencer.Near(x.S.SimpleAudioVolume.Volume, typical * AppSilencer.Factor) || typical * AppSilencer.Factor == 0);
                L("     Firefox użytkownika po teście: " + (after.Count == 0 ? "brak sesji dźwięku" : string.Join(", ", after.Select(x => $"{x.Pid}: {x.S.SimpleAudioVolume.Volume:0.####}{(x.S.SimpleAudioVolume.Mute ? " wycisz." : "")}"))));
                if (same) ok++; else bad++;
                L((same ? "OK   " : "BŁĄD ") + "głośność i wyciszenie Firefoksa użytkownika takie same jak przed testem");
            }
            catch (Exception ex) { L("     sprawdzenie Firefoksa użytkownika: " + ex.Message); }
            try { Directory.Delete(profile, true); } catch (Exception ex) { L("     profil testowy: " + ex.Message); }
            foreach (var f in new[] { "firefox.wav", "zamkniecie.wav", "ton.mp4", "jasnosc.raw" }) try { File.Delete(Path.Combine(dir, f)); } catch { }
            try { Directory.Delete(Path.Combine(dir, "sesja-okno"), true); } catch { }
            L($"     profil testowy usunięty: {!Directory.Exists(profile)}; procesy testowego Firefoksa: {(root == 0 ? 0 : AppAudio.Snapshot().Count(kv => AppAudio.RootOf(kv.Key, AppAudio.Snapshot()) == root && kv.Value.Exe.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase)))}");
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }

    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

}
#endif
