#if DEBUG
using System.Diagnostics;
using System.Windows;

namespace Nagrywarka;

/// <summary>
/// Testy poprawek z audytu (tylko kompilacja Debug):
///  --test-audyt "folder"   – suma kontrolna aktualizacji (fałszywa odrzucona), AltGr + litera nie pokazuje się, Ctrl + A tak;
///  --test-wyjscie "folder" – start prawdziwego nagrania i „Zakończ” z zasobnika w trakcie (ffmpeg ma zniknąć).
/// </summary>
public partial class App
{
    private bool RunAuditTestMode(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-audyt", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < e.Args.Length) { _ = TestAuditAsync(e.Args[i + 1]); return true; }
        i = Array.FindIndex(e.Args, a => a.Equals("--test-konwersja", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 2 < e.Args.Length) { _ = TestCodecsAsync(e.Args[i + 1], e.Args[i + 2]); return true; }
        i = Array.FindIndex(e.Args, a => a.Equals("--test-wyjscie", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < e.Args.Length) { _ = TestExitWhileRecordingAsync(e.Args[i + 1]); return true; }
        return false;
    }

    private static Action<string> TestLog(string dir, string name)
    {
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, name);
        File.WriteAllText(file, "");
        return s => File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} {s}{Environment.NewLine}");
    }

    private async Task TestAuditAsync(string dir)
    {
        var L = TestLog(dir, "test-audyt.txt");
        try
        {
            // 1) suma kontrolna instalatora
            var f = Path.Combine(dir, "fake-setup.exe");
            File.WriteAllBytes(f, new byte[] { 1, 2, 3, 4, 5 });
            string real = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant();
            try { Updater.VerifyDigest(f, real); L($"digest prawdziwy: przyjęty (OK), plik istnieje: {File.Exists(f)}"); }
            catch (Exception ex) { L("digest prawdziwy: ODRZUCONY (ŹLE) – " + ex.Message); }
            try { Updater.VerifyDigest(f, "sha256:" + new string('0', 64)); L("digest fałszywy: PRZYJĘTY (ŹLE)"); }
            catch (Exception ex) { L($"digest fałszywy: odrzucony (OK), plik usunięty: {!File.Exists(f)} – {ex.Message}"); }
            File.WriteAllBytes(f, new byte[] { 1 });
            try { Updater.VerifyDigest(f, ""); L("digest pusty: PRZYJĘTY (ŹLE)"); }
            catch (Exception ex) { L($"digest pusty: odrzucony (OK) – {ex.Message.Split('\n')[0]}"); }

            // 2) klawisze: prawdziwe zdarzenia klawiatury (keybd_event) i opis jak w haku
            var s = new AppSettings { EffectKeys = true, EffectShowAllKeys = false };
            void Down(byte vk, bool ext = false) => ScreenGrab.keybd_event(vk, 0, ext ? 1u : 0u, IntPtr.Zero);
            void Up(byte vk, bool ext = false) => ScreenGrab.keybd_event(vk, 0, (ext ? 1u : 0u) | 2, IntPtr.Zero);
            bool P(int vk) => (GetAsyncKeyStateT(vk) & 0x8000) != 0;
            Down(0xA5, ext: true); await Task.Delay(80); // prawy Alt (AltGr)
            L($"AltGr wciśnięty: system widzi LCtrl={P(0xA2)} RAlt={P(0xA5)} → opis „A”: {RecordingEffects.DescribeKey(0x41, s) ?? "(nic – OK)"}");
            Up(0xA5, ext: true); await Task.Delay(80);
            Down(0xA2); await Task.Delay(80);
            L($"Ctrl wciśnięty → opis „A”: {RecordingEffects.DescribeKey(0x41, s) ?? "(nic – ŹLE)"}");
            Up(0xA2); await Task.Delay(80);
            L($"po puszczeniu wszystkiego → opis „A”: {RecordingEffects.DescribeKey(0x41, s) ?? "(nic – OK)"}");
            L($"Enter bez modyfikatorów → {RecordingEffects.DescribeKey(0x0D, s) ?? "(nic – ŹLE)"}");
        }
        catch (Exception ex) { L(ex.ToString()); }
        L("koniec testu");
        _tray?.Dispose();
        Environment.Exit(0);
    }

    /// <summary>Konwersja tym samym kodem co edytor: AV1, HEVC, H.264 pod limit Discorda + bez limitu.</summary>
    private async Task TestCodecsAsync(string dir, string video)
    {
        var L = TestLog(dir, "test-konwersja.txt");
        try
        {
            var s = new AppSettings();
            double dur = await FFmpeg.GetDurationAsync(video);
            foreach (var (codec, target) in new[] { (VideoCodec.AV1, TargetPlatform.Discord), (VideoCodec.HEVC, TargetPlatform.Discord),
                         (VideoCodec.H264, TargetPlatform.Discord), (VideoCodec.H264, TargetPlatform.NoLimit) })
            {
                var sub = Path.Combine(dir, $"{codec}-{target}");
                Directory.CreateDirectory(sub);
                var outFile = Path.Combine(sub, "wynik.mp4");
                var sw = Stopwatch.StartNew();
                var req = new ConvertRequest(video, outFile, 0, dur, target, codec, true, "auto", 1080, 1.0,
                    target == TargetPlatform.NoLimit ? null : s.Window(target));
                var r = await Task.Run(() => VideoConverter.ConvertAsync(req, new Progress<ConvertProgress>(_ => { }), CancellationToken.None));
                var probe = await FFmpeg.RunAsync(FFmpeg.FfprobePath!, new[] { "-v", "error", "-show_entries", "stream=codec_name,pix_fmt,width,height", "-of", "csv=p=0", r.Path });
                L($"{codec} / {target}: {r.Bytes / 1e6:0.00} MB w {sw.Elapsed.TotalSeconds:0} s – {r.Summary.Replace('\n', ' ')} | {probe.StdOut.Replace(Environment.NewLine, " ; ").Trim()}");
            }
        }
        catch (Exception ex) { L("BŁĄD: " + ex); }
        L("koniec testu");
        _tray?.Dispose();
        Environment.Exit(0);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short GetAsyncKeyStateT(int vk);

    private async Task TestExitWhileRecordingAsync(string dir)
    {
        var L = TestLog(dir, "test-wyjscie.txt");
        try
        {
            var main = _main!;
            main.TestHotkey();
            await Task.Delay(1200);
            RegionSelector.TestSetSelection(new Rect(300, 250, 700, 420));
            await Task.Delay(400);
            ScreenGrab.keybd_event(0x0D, 0, 0, IntPtr.Zero); await Task.Delay(40); ScreenGrab.keybd_event(0x0D, 0, 2, IntPtr.Zero);
            await Task.Delay(2600 + 2500);
            var ff = Process.GetProcessesByName("ffmpeg").Select(p => p.Id).ToList();
            L($"nagrywanie trwa: {main.IsBusy}, procesów ffmpeg: {ff.Count}");
            File.WriteAllText(Path.Combine(dir, "ffmpeg-pids.txt"), string.Join(",", ff));
            if (Environment.GetCommandLineArgs().Contains("zabij")) { L("czekam na ubicie procesu z zewnątrz"); return; }
            L("Zakończ (jak z menu w zasobniku)");
            ExitApp();
        }
        catch (Exception ex) { L(ex.ToString()); _tray?.Dispose(); Environment.Exit(1); }
    }
}
#endif
