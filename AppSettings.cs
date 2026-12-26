using System.Text.Json;

namespace Nagrywarka;

// Kolejność = wartości zapisane w settings.json – nowe pozycje tylko na końcu.
public enum TargetPlatform { Discord, Messenger, NoLimit, Custom, Gif }
public enum VideoCodec { AV1, HEVC, H264 }

/// <summary>Ustawienia zapisywane w %APPDATA%\Nagrywarka\settings.json.</summary>
public sealed class AppSettings
{
    // Nagrywanie
    public bool RecordSystemAudio { get; set; } = true;
    public bool RecordMicrophone { get; set; } = false;
    /// <summary>1.8.0: dźwięk tylko z tej aplikacji (nazwa procesu, np. „chrome”); pusty = cały komputer.</summary>
    public string SystemAudioApp { get; set; } = "";
    /// <summary>2.1.1: nagrywanie okna – dźwięk całego komputera zamiast samej aplikacji okna. Tylko dla jednego nagrania (pasek „Nagraj”, S).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool WindowAudioWholeComputer { get; set; } = false;
    public bool ShowCursor { get; set; } = true;
    /// <summary>2.1.0: na czas nagrania wyłącza wyskakujące powiadomienia Windows (potem przywraca). Domyślnie wyłączone.</summary>
    public bool HideNotificationsWhileRecording { get; set; } = false;
    /// <summary>1.9.0: ostatni tryb zaznaczania – false = obszar / cały ekran (jak dotąd), true = jedno okno.</summary>
    public bool SelectWindowMode { get; set; } = false;

    // Efekty do poradników (widoczne na nagraniu) – domyślnie wyłączone
    public bool EffectCursor { get; set; } = false;
    public bool EffectClicks { get; set; } = false;
    public bool EffectKeys { get; set; } = false;
    /// <summary>Pokazuj też zwykłe litery/cyfry (uwaga: wpisywane hasła byłyby widoczne na nagraniu).</summary>
    public bool EffectShowAllKeys { get; set; } = false;
    public string HighlightColor { get; set; } = "#FFD400";
    /// <summary>Średnica podświetlenia kursora w DIP (przy 100% skali = piksele).</summary>
    public int HighlightSize { get; set; } = 48;
    /// <summary>Widoczność podświetlenia kursora w % (10–60).</summary>
    public int HighlightOpacity { get; set; } = 22;
    /// <summary>Pozycja napisu klawiszy w nagrywanym obszarze: "Dol" (wyżej nad krawędzią), "Srodek", "Gora".</summary>
    public string KeyPosition { get; set; } = "Dol";

    // Skrót nagrywania (start / stop) – domyślnie Ctrl+Shift+R. Modyfikatory jak w RegisterHotKey: Alt=1, Ctrl=2, Shift=4, Win=8.
    public uint HotkeyModifiers { get; set; } = 2 | 4;
    public uint HotkeyKey { get; set; } = 0x52;

    public string HotkeyLabel => HotkeyName(HotkeyModifiers, HotkeyKey);

    // Powtórka – ciągłe nagrywanie w tle ostatnich N sekund, zapis skrótem (domyślnie Ctrl+Win+R).
    public bool ReplayEnabled { get; set; } = true;
    public int ReplaySeconds { get; set; } = 30;
    public uint ReplayHotkeyModifiers { get; set; } = 2 | 8;
    public uint ReplayHotkeyKey { get; set; } = 0x52;
    public string ReplayHotkeyLabel => HotkeyName(ReplayHotkeyModifiers, ReplayHotkeyKey);

    // 1.8.1: powtórka dźwięku – ostatnie N sekund dźwięku komputera (bez mikrofonu), zapis skrótem (domyślnie Ctrl+Win+A)
    public bool SoundReplayEnabled { get; set; } = false;
    public int SoundReplaySeconds { get; set; } = 60;
    public uint SoundReplayHotkeyModifiers { get; set; } = 2 | 8;
    public uint SoundReplayHotkeyKey { get; set; } = 0x41;
    public string SoundReplayHotkeyLabel => HotkeyName(SoundReplayHotkeyModifiers, SoundReplayHotkeyKey);
    public static readonly int[] SoundReplayLengths = { 30, 60, 120, 300 };

    /// <summary>Np. „Ctrl+Shift+R”.</summary>
    public static string HotkeyName(uint mods, uint vk)
    {
        var parts = new List<string>();
        if ((mods & 2) != 0) parts.Add("Ctrl");
        if ((mods & 1) != 0) parts.Add("Alt");
        if ((mods & 4) != 0) parts.Add("Shift");
        if ((mods & 8) != 0) parts.Add("Win");
        var key = System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)vk);
        string name = key switch
        {
            >= System.Windows.Input.Key.D0 and <= System.Windows.Input.Key.D9 => ((char)('0' + (key - System.Windows.Input.Key.D0))).ToString(),
            >= System.Windows.Input.Key.NumPad0 and <= System.Windows.Input.Key.NumPad9 => "Num " + (key - System.Windows.Input.Key.NumPad0),
            System.Windows.Input.Key.Return => "Enter",
            System.Windows.Input.Key.Space => "Spacja",
            System.Windows.Input.Key.Next => "PgDn",
            System.Windows.Input.Key.Prior => "PgUp",
            System.Windows.Input.Key.Snapshot => "PrtSc",
            _ => key.ToString(),
        };
        parts.Add(name);
        return string.Join("+", parts);
    }

    /// <summary>Kopia na jedno nagranie – zmiany na pasku „Nagraj” nie zmieniają domyślnych ustawień.</summary>
    public AppSettings CopyForRecording() => (AppSettings)MemberwiseClone();
    public int RecordFps { get; set; } = 30;

    // Praca w tle
    public bool StartWithWindows { get; set; } = true;
    public bool TrayHintShown { get; set; } = false;

    // Konwersja (domyślne wg ustaleń: AV1, z dźwiękiem, oryginalna rozdzielczość, 30 FPS, 1x)
    public TargetPlatform Target { get; set; } = TargetPlatform.Discord;
    public VideoCodec Codec { get; set; } = VideoCodec.AV1;
    public bool IncludeAudio { get; set; } = true;
    /// <summary>"auto", "30", "15", "10", "7.5", "5" (jak w konwerterze .bat) albo "60".</summary>
    public string Fps { get; set; } = "30";
    /// <summary>0 = oryginalna, -1 = auto (jak w .bat), inaczej maksymalna wysokość.</summary>
    public int MaxHeight { get; set; } = 0;
    public double Speed { get; set; } = 1.0;
    /// <summary>Własny limit w MB (1 MB = 1 000 000 bajtów) – dla celu „Własny limit”.</summary>
    public double CustomLimitMb { get; set; } = 50;

    // Aktualizacje
    public bool CheckUpdates { get; set; } = true;
    public string? SkippedVersion { get; set; }

    // Po nagraniu
    public bool ConvertImmediately { get; set; } = false;
    public bool AutoSaveCopy { get; set; } = false;
    public string AutoSaveFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Nagrywarka");

    internal static string FilePath => App.TestDataRoot is { } t ? Path.Combine(t, "settings.json") : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nagrywarka", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings()).Sanitized();
        }
        catch { }
        return new AppSettings();
    }

    /// <summary>Ręcznie poprawiony settings.json z bzdurnymi wartościami nie może wywrócić konwersji (dzielenie przez 0, atempo).</summary>
    private AppSettings Sanitized()
    {
        if (double.IsNaN(Speed) || Speed < 1 || Speed > 3) Speed = 1.0;
        if (Fps != "auto" && !(double.TryParse(Fps, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) && f >= 1 && f <= 240)) Fps = "auto";
        if (RecordFps is not (30 or 60)) RecordFps = 30;
        if (ReplaySeconds is < 5 or > 300) ReplaySeconds = 30;
        if (!SoundReplayLengths.Contains(SoundReplaySeconds)) SoundReplaySeconds = 60;
        return this;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>
    /// Zakresy rozmiaru pliku po konwersji – sprawdzone przez Marcina plikami testowymi (12.2026):
    ///  - Discord (darmowe konto): 20 900 000 B przechodzi, 20 971 520 B (20 MiB) już nie
    ///    -> trzymamy się poniżej sprawdzonych 20,90 MB: 20,60–20,88 MB, cel 20,78 MB.
    ///  - Messenger: 25 000 000 B przechodzi, każdy bajt więcej nie -> 24,70–24,98 MB, cel 24,88 MB.
    ///  - Własny limit: 97–99% wpisanej wartości (1 MB = 1 000 000 B), cel 98,25%.
    /// </summary>
    /// <summary>
    /// Karta „GIF”: format animacji – "gif" (domyślnie: odtwarza się sam w Discordzie i Messengerze) albo "webp"
    /// (mniejszy, do potwierdzenia prawdziwym wysłaniem). Limit: jak Discord, więc plik przechodzi w obu.
    /// </summary>
    public string AnimationFormat { get; set; } = "gif";
    /// <summary>Długi film dzielony na części w limicie (zamiast jednego mocno skompresowanego pliku).</summary>
    public bool SplitLongVideos { get; set; } = true;
    /// <summary>Przeczytano ostrzeżenie przed pierwszym udostępnieniem linkiem (Catbox: publiczne, bez usuwania).</summary>
    public bool CatboxAccepted { get; set; }
    public long AnimationLimitBytes => Window(TargetPlatform.Discord)!.Safe;

    public SizeWindow? Window(TargetPlatform t) => t switch
    {
        TargetPlatform.Discord => new SizeWindow(20_600_000, 20_780_000, 20_880_000, 20_900_000),
        TargetPlatform.Messenger => new SizeWindow(24_700_000, 24_880_000, 24_980_000, 25_000_000),
        TargetPlatform.Custom => SizeWindow.FromLimit((long)(Math.Clamp(CustomLimitMb, 1, 100_000) * 1_000_000)),
        _ => null,
    };
    /// <summary>Kolejność na listach wyboru.</summary>
    public static readonly TargetPlatform[] TargetOrder =
        { TargetPlatform.Discord, TargetPlatform.Messenger, TargetPlatform.Custom, TargetPlatform.NoLimit, TargetPlatform.Gif };

    public string TargetLabel(TargetPlatform t) => t switch
    {
        TargetPlatform.Discord => "Discord (20 MB)",
        TargetPlatform.Messenger => "Messenger (25 MB)",
        TargetPlatform.Custom => $"Własny limit ({CustomLimitMb.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture)} MB)",
        TargetPlatform.Gif => "GIF (animacja, do 20 MB)",
        _ => "Bez limitu rozmiaru",
    };
}

/// <summary>Zakres rozmiaru w bajtach: Low ≤ wynik ≤ Safe, celujemy w Target. Limit = sprawdzony limit platformy.</summary>
public sealed record SizeWindow(long Low, long Target, long Safe, long Limit)
{
    public static SizeWindow FromLimit(long limit) =>
        new((long)(limit * 0.97), (long)(limit * 0.9825), (long)(limit * 0.99), limit);
}