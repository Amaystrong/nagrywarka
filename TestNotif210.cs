#if DEBUG
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nagrywarka;

/// <summary>
/// --test-powiadomienia "folder" – 2.1.0: ukrywanie powiadomień Windows na czas nagrania.
/// Prawdziwego ustawienia Windows (Notifications\Settings, RunOnce) test NIE dotyka: logika na udawanym rejestrze,
/// zapis do rejestru na osobnym kluczu HKCU\Software\Nagrywarka-testy (usuwany na końcu).
/// </summary>
public partial class App
{
    private bool RunNotif210TestMode(StartupEventArgs e)
    {
        // pomocniczy „drugi proces Nagrywarki” do testu znacznika z żyjącego procesu
        if (e.Args.Any(a => a.Equals("--test-czekaj-60", StringComparison.OrdinalIgnoreCase)))
        {
            _ = Task.Delay(60000).ContinueWith(_ => Dispatcher.Invoke(() => Shutdown()));
            return true;
        }
        int i = Array.FindIndex(e.Args, a => a.Equals("--test-powiadomienia", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= e.Args.Length) return false;
        _ = Notif210TestAsync(e.Args[i + 1]);
        return true;
    }

    private const string NotifTestKey = @"Software\Nagrywarka-testy";

    private async Task Notif210TestAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var L = TestLog(dir, "test-powiadomienia.txt");
        int ok = 0, bad = 0;
        void Check(bool c, string what) { if (c) ok++; else bad++; L((c ? "OK   " : "BŁĄD ") + what); }
        // stan prawdziwego ustawienia przed testem – na końcu sprawdzamy, że się nie zmienił
        string RealState()
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings");
            using var r = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
            return $"{k?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED")?.ToString() ?? "brak"} / RunOnce {r?.GetValue("NagrywarkaPowiadomienia") ?? "brak"}";
        }
        var realBefore = RealState();
        string marker = Path.Combine(dir, "znacznik.json");
        const string Cmd = "\"C:\\test\\Nagrywarka.exe\" --przywroc-powiadomienia";
        try
        {
            L($"     prawdziwe ustawienie (tylko odczyt): {realBefore}");
            Check(NotificationGuard.Current?.Store is FakeNotificationStore, "program w trybie testowym używa udawanego rejestru");
            Check(!new AppSettings().HideNotificationsWhileRecording, "domyślnie wyłączone");

            // 1) wartości nie było → po nagraniu znów jej nie ma (nie wpisujemy 1)
            File.Delete(marker);
            var f = new FakeNotificationStore();
            var g = new NotificationGuard(f, marker, Cmd);
            bool began = g.Begin();
            Check(began && f.Toasts == 0 && File.Exists(marker) && f.RunOnce == Cmd, $"start: wyłączone, znacznik i RunOnce zapisane przed zmianą ({g.LastAction})");
            g.End();
            Check(f.Toasts == null && f.Deletes == 1 && !File.Exists(marker) && f.RunOnce == null, $"koniec: wartość usunięta jak było, znacznik i RunOnce skasowane ({g.LastAction})");

            // 2) było 1 → wraca 1
            f = new FakeNotificationStore { Toasts = 1 };
            g = new NotificationGuard(f, marker, Cmd);
            g.Begin(); bool off = f.Toasts == 0; g.End();
            Check(off && f.Toasts == 1 && !File.Exists(marker), $"było 1 → wróciło 1 ({g.LastAction})");

            // 3) użytkownik sam miał wyłączone (0) → nic nie ruszamy
            f = new FakeNotificationStore { Toasts = 0 };
            g = new NotificationGuard(f, marker, Cmd);
            began = g.Begin(); g.End();
            Check(!began && f.Toasts == 0 && f.Writes == 0 && f.Deletes == 0 && !File.Exists(marker) && f.RunOnce == null, $"już wyłączone przez użytkownika → bez zmian ({g.LastAction})");

            // 4) w trakcie użytkownik sam włącza → zostawiamy jego wybór
            f = new FakeNotificationStore();
            g = new NotificationGuard(f, marker, Cmd);
            g.Begin(); f.Toasts = 1; g.TestWatchNow();
            Check(!g.Active && !File.Exists(marker) && f.RunOnce == null, $"zmiana w trakcie wykryta ({g.LastAction})");
            g.End();
            Check(f.Toasts == 1 && f.Deletes == 0, "po nagraniu jego ustawienie zostaje (1)");
            // …także gdy zmiana przyszła tuż przed końcem (zegar nie zdążył)
            f = new FakeNotificationStore { Toasts = 1 };
            g = new NotificationGuard(f, marker, Cmd);
            g.Begin(); f.Toasts = null; g.End();
            Check(f.Toasts == null && f.Writes == 1, $"zmiana tuż przed końcem → zostawiona ({g.LastAction})");
            // zegar sprawdza sam (co 2 s)
            f = new FakeNotificationStore();
            g = new NotificationGuard(f, marker, Cmd);
            g.Begin(); f.Toasts = 1;
            for (int k = 0; k < 40 && g.Active; k++) await Task.Delay(100);
            Check(!g.Active, $"zegar wykrył zmianę sam ({g.LastAction})");
            g.End();

            // 5) awaria / brak prądu: znacznik zostaje, następny start przywraca
            f = new FakeNotificationStore();
            new NotificationGuard(f, marker, Cmd).Begin(); // „proces padł” – bez End
            var g2 = new NotificationGuard(f, marker, Cmd); // nowy start programu
            var rec = g2.RecoverIfNeeded();
            Check(f.Toasts == null && f.Deletes == 1 && !File.Exists(marker) && f.RunOnce == null, $"po awarii: start przywraca ({rec})");
            f = new FakeNotificationStore { Toasts = 1 };
            new NotificationGuard(f, marker, Cmd).Begin();
            rec = new NotificationGuard(f, marker, null).RecoverIfNeeded(); // deinstalator / RunOnce (bez własnego RunOnce)
            Check(f.Toasts == 1 && !File.Exists(marker), $"deinstalator / RunOnce: wróciło 1 ({rec})");
            Check(new NotificationGuard(f, marker, Cmd).RecoverIfNeeded() == "brak znacznika" && f.Toasts == 1, "drugi raz – nic do zrobienia");
            // po awarii użytkownik zdążył sam włączyć → zostawiamy
            f = new FakeNotificationStore();
            new NotificationGuard(f, marker, Cmd).Begin();
            f.Toasts = 1;
            rec = new NotificationGuard(f, marker, Cmd).RecoverIfNeeded();
            Check(f.Toasts == 1 && f.Deletes == 0 && !File.Exists(marker), $"po awarii zmienione przez użytkownika → zostaje ({rec})");
            // znacznik uszkodzony (np. urwany zapis) → bezpiecznie „jak domyślnie” (powiadomienia włączone)
            f = new FakeNotificationStore { Toasts = 0 };
            File.WriteAllText(marker, "{\"HadVal");
            rec = new NotificationGuard(f, marker, Cmd).RecoverIfNeeded();
            Check(f.Toasts == null && !File.Exists(marker), $"uszkodzony znacznik → powiadomienia włączone ({rec})");

            // 6) znacznik z innego, żyjącego procesu Nagrywarki → nie ruszamy (tamto nagranie trwa)
            Process? other = null;
            try
            {
                other = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--test-czekaj-60") { UseShellExecute = false, CreateNoWindow = true });
                await Task.Delay(1500);
                f = new FakeNotificationStore { Toasts = 0 };
                var m = new NotificationGuard.Marker(false, null, other!.Id, other.StartTime, DateTime.Now);
                File.WriteAllText(marker, System.Text.Json.JsonSerializer.Serialize(m));
                rec = new NotificationGuard(f, marker, Cmd).RecoverIfNeeded();
                Check(f.Toasts == 0 && File.Exists(marker), $"inny proces Nagrywarki żyje → bez zmian ({rec})");
                // ten sam numer, inny czas startu (numer po starym procesie dostał ktoś inny) → przywracamy
                File.WriteAllText(marker, System.Text.Json.JsonSerializer.Serialize(m with { ProcessStart = m.ProcessStart.AddMinutes(-5) }));
                rec = new NotificationGuard(f, marker, Cmd).RecoverIfNeeded();
                Check(f.Toasts == null && !File.Exists(marker), $"numer procesu po kimś innym → przywrócone ({rec})");
            }
            finally { try { other?.Kill(); } catch { } other?.Dispose(); }
            // proces nie żyje
            f = new FakeNotificationStore { Toasts = 0 };
            File.WriteAllText(marker, System.Text.Json.JsonSerializer.Serialize(new NotificationGuard.Marker(true, 1, 999999, DateTime.Now, DateTime.Now)));
            rec = new NotificationGuard(f, marker, Cmd).RecoverIfNeeded();
            Check(f.Toasts == 1 && !File.Exists(marker), $"proces nie żyje → wróciło 1 ({rec})");

            // 7) zapis się nie udał → nic nie zostaje w połowie
            f = new FakeNotificationStore { FailWrite = true };
            g = new NotificationGuard(f, marker, Cmd);
            began = g.Begin();
            Check(!began && f.Toasts == null && !File.Exists(marker) && f.RunOnce == null && !g.Active, $"błąd zapisu → bez śladów ({g.LastAction})");

            // 8) nagranie obrazu i dźwięku naraz → przywrócone po ostatnim
            f = new FakeNotificationStore();
            g = new NotificationGuard(f, marker, Cmd);
            g.Begin(); g.Begin(); g.End();
            bool still = f.Toasts == 0 && g.Active;
            g.End();
            Check(still && f.Toasts == null && !g.Active, "dwa nagrania naraz: przywrócone dopiero po drugim");
            g.End(); // nadmiarowy koniec nic nie psuje
            Check(f.Toasts == null && f.Deletes == 1, "nadmiarowy koniec – bez zmian");

            // 9) prawdziwy zapis do rejestru – ale na osobnym kluczu testowym
            var rs = new RegistryNotificationStore(NotifTestKey + @"\Powiadomienia", NotifTestKey + @"\RunOnce");
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(NotifTestKey, false);
                g = new NotificationGuard(rs, marker, Cmd);
                g.Begin();
                using (var k = Registry.CurrentUser.OpenSubKey(NotifTestKey + @"\Powiadomienia"))
                using (var r = Registry.CurrentUser.OpenSubKey(NotifTestKey + @"\RunOnce"))
                    Check(k?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") is 0 && k.GetValueKind("NOC_GLOBAL_SETTING_TOASTS_ENABLED") == RegistryValueKind.DWord
                        && (string?)r?.GetValue("NagrywarkaPowiadomienia") == Cmd, "rejestr (klucz testowy): DWORD 0 i wpis RunOnce");
                g.End();
                using (var k = Registry.CurrentUser.OpenSubKey(NotifTestKey + @"\Powiadomienia"))
                using (var r = Registry.CurrentUser.OpenSubKey(NotifTestKey + @"\RunOnce"))
                    Check(k?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") == null && r?.GetValue("NagrywarkaPowiadomienia") == null, "rejestr (klucz testowy): wartość i RunOnce usunięte");
                rs.WriteToasts(1);
                g.Begin(); g.End();
                Check(rs.ReadToasts() == 1, "rejestr (klucz testowy): było 1 → wróciło 1");
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(NotifTestKey, false); }

            // 10) okno główne (poza ekranem): przełącznik, nagranie dźwięku z udawanymi źródłami
            Nagrywarka.MainWindow.TestSystemRecorder = p => AudioRecorder.FromCapture(new SyntheticWaveIn(440), p, "test: komputer", AudioTracks.System);
            SoundBar.TestOffscreen = true;
            TestDryRun = new List<string>();
            var main = _main!;
            var ms = Priv<AppSettings>(main, "_settings");
            ms.ReplayEnabled = false; ms.SoundReplayEnabled = false; ms.RecordSystemAudio = true; ms.RecordMicrophone = false; ms.SystemAudioApp = "";
            ms.AutoSaveCopy = false; ms.HideNotificationsWhileRecording = false;
            main.ShowActivated = false; main.WindowStartupLocation = WindowStartupLocation.Manual; main.Left = -30000; main.Top = -30000;
            main.Show();
            await Task.Delay(1500);
            var box = (CheckBox)main.FindName("HideNotificationsBox");
            var tip = box.ToolTip as string ?? "";
            Check(box.IsChecked == false && box.Content as string == "Ukrywaj powiadomienia Windows podczas nagrywania", $"przełącznik w oknie, wyłączony: „{box.Content}”");
            Check(tip.Contains("mogą przepaść") && tip.Contains("Nie przeszkadzać") && tip.Contains("(W)") && tip.Contains("nie powtórki"), "opis: mogą przepaść, DND bez zmian, okno (W), bez powtórki");
            var fake = (FakeNotificationStore)NotificationGuard.Current!.Store;
            fake.Toasts = null; fake.Writes = fake.Deletes = 0;
            async Task<int?> DuringSound()
            {
                main.ToggleSoundRecording();
                await Task.Delay(1500);
                int? during = fake.Toasts;
                main.ToggleSoundRecording();
                for (int k = 0; k < 100 && main.SoundRecording; k++) await Task.Delay(100);
                return during;
            }
            var d0 = await DuringSound();
            Check(d0 == null && fake.Writes == 0, "przełącznik wyłączony → nagranie nic nie zmienia");
            L($"     klik przełącznika: {RoutedClick(box)}");
            Check(ms.HideNotificationsWhileRecording && AppSettings.Load().HideNotificationsWhileRecording, "włączony i zapisany w ustawieniach (folder testów)");
            var d1 = await DuringSound();
            Check(d1 == 0 && fake.Toasts == null && fake.Deletes == 1 && !File.Exists(NotificationGuard.DefaultMarkerPath), $"nagranie dźwięku: w trakcie 0, po nim jak było ({NotificationGuard.Current.LastAction})");
            Check(NotificationGuard.DefaultMarkerPath.StartsWith(TestDataRoot!, StringComparison.OrdinalIgnoreCase), $"znacznik w folderze testów: {NotificationGuard.DefaultMarkerPath}");
            // wyjście z programu w trakcie nagrania → przywrócone
            main.ToggleSoundRecording();
            await Task.Delay(1200);
            bool offNow = fake.Toasts == 0;
            await main.StopSoundForExitAsync();
            Check(offNow && fake.Toasts == null, "wyjście w trakcie nagrania → przywrócone");
            // powtórka w tle nie wyłącza powiadomień
            fake.Writes = 0;
            ms.ReplayEnabled = true;
            await Task.Delay(300);
            Check(fake.Writes == 0, "powtórka (nagrywanie w tle) nie rusza powiadomień");
            ms.ReplayEnabled = false;
            L($"     klik przełącznika: {RoutedClick(box)}");
            Check(!ms.HideNotificationsWhileRecording, "wyłączony ponownie");
        }
        catch (Exception ex) { bad++; L("WYJĄTEK " + ex); }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(NotifTestKey, false); } catch { }
            var realAfter = RealState();
            Check(realAfter == realBefore, $"prawdziwe ustawienie Windows bez zmian: {realAfter}");
            L($"WYNIK: {ok} OK, {bad} błędów");
            Shutdown(bad == 0 ? 0 : 1);
        }
    }
}
#endif
