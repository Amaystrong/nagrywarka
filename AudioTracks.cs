using System.Globalization;

namespace Nagrywarka;

/// <summary>
/// 1.8.0: osobne ścieżki dźwięku w nagraniu. Plik nagrania (nagranie.mp4) ma wtedy:
///  - ścieżkę 0 „mix” (domyślna – tak gra każdy odtwarzacz, Discord i podgląd; brzmi jak w 1.7.6),
///  - ścieżkę „system” (dźwięk komputera) i „mic” (mikrofon) – osobno, do suwaków głośności w edytorze.
/// Gdy jest tylko jedno źródło, plik ma jedną ścieżkę z jego nazwą (jak dotąd, plus tytuł).
/// Konwersja zawsze daje jedną zmiksowaną ścieżkę.
/// </summary>
public static class AudioTracks
{
    public const string Mix = "mix", System = "system", Mic = "mic";

    /// <summary>Mapowanie dźwięku przy składaniu nagrania. inputs: (numer wejścia ffmpeg, rodzaj).</summary>
    public static void AddMux(List<string> args, IReadOnlyList<(int Input, string Kind)> inputs)
    {
        if (inputs.Count == 0) return;
        if (inputs.Count == 1)
        {
            args.AddRange(new[] { "-map", $"{inputs[0].Input}:a:0", "-metadata:s:a:0", $"title={inputs[0].Kind}" });
            args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k" });
            return;
        }
        var ins = string.Concat(inputs.Select(i => $"[{i.Input}:a]"));
        // asplit nie jest potrzebny: wejścia można mapować drugi raz bezpośrednio
        args.AddRange(new[] { "-filter_complex", $"{ins}amix=inputs={inputs.Count}:duration=longest:normalize=0[a]", "-map", "[a]" });
        args.AddRange(new[] { "-metadata:s:a:0", $"title={Mix}", "-disposition:a:0", "default" });
        for (int i = 0; i < inputs.Count; i++)
        {
            args.AddRange(new[] { "-map", $"{inputs[i].Input}:a:0" });
            args.AddRange(new[] { $"-metadata:s:a:{i + 1}", $"title={inputs[i].Kind}", $"-disposition:a:{i + 1}", "0" });
        }
        // mix jak dotąd 192 kb/s; osobne ścieżki 128 kb/s (to tylko materiał do edytora – wynik i tak ma Opus 48 kb/s)
        args.AddRange(new[] { "-c:a", "aac", "-b:a:0", "192k" });
        for (int i = 0; i < inputs.Count; i++) args.AddRange(new[] { $"-b:a:{i + 1}", "128k" });
    }

    /// <summary>Indeksy ścieżek w pliku (a:N) wg tytułów; null, gdy danej nie ma.</summary>
    public sealed record Layout(int? System, int? Mic, int Count)
    {
        public bool HasSeparate => System != null || Mic != null;
    }

    public static Layout Read(IReadOnlyList<string> titles)
    {
        int? s = null, m = null;
        for (int i = 0; i < titles.Count; i++)
        {
            if (titles[i] == System) s ??= i;
            else if (titles[i] == Mic) m ??= i;
        }
        return new Layout(s, m, titles.Count);
    }
}

/// <summary>Głośność ścieżek w konwersji (1 = 100 %). Domyślnie null w ConvertRequest = bez zmian względem 1.7.6.</summary>
public sealed record AudioMix(double SystemVolume, double MicVolume, int? SystemTrack, int? MicTrack, string? MicFile = null)
{
    /// <summary>MicFile: odszumiony mikrofon (cały czas nagrania, WAV) zamiast ścieżki mikrofonu z pliku.</summary>
    public bool IsDefault => Math.Abs(SystemVolume - 1) < 0.001 && Math.Abs(MicVolume - 1) < 0.001 && MicFile == null;

    /// <summary>Wszystkie istniejące ścieżki wyciszone – wynik bez dźwięku.</summary>
    public bool AllMuted => (SystemTrack != null || MicTrack != null)
        && (SystemTrack == null || SystemVolume <= 0.001) && (MicTrack == null || MicVolume <= 0.001);

    /// <summary>
    /// Fragment filter_complex dający [aout]: głośności, miks, ogranicznik (bez przesterowania przy 200 %), atempo.
    /// null = zwykła ścieżka 0 (jak w 1.7.6) – gdy suwaki w domyślnym położeniu.
    /// </summary>
    public string? Graph(string? atempo, int micInput = -1)
    {
        if (IsDefault || (SystemTrack == null && MicTrack == null)) return null;
        var parts = new List<string>();
        var labels = new List<string>();
        // przy dwóch ścieżkach zawsze miks obu (wyciszona = głośność 0) – ten sam układ kanałów i poziom co w ścieżce „mix”
        bool both = SystemTrack != null && MicTrack != null;
        void Add(int? track, double vol, string label)
        {
            if (track is not { } t || (vol <= 0.001 && !both)) return;
            // mikrofon z osobnego pliku (odszumiony): wejście micInput, przycięte tak samo jak film
            string src = label == "am" && MicFile != null && micInput >= 0 ? $"[{micInput}:a]" : $"[0:a:{t}]";
            parts.Add($"{src}volume={vol.ToString("0.###", CultureInfo.InvariantCulture)}[{label}]");
            labels.Add($"[{label}]");
        }
        Add(SystemTrack, SystemVolume, "as");
        Add(MicTrack, MicVolume, "am");
        string tail = "alimiter=limit=0.95:level=disabled" + (atempo != null ? "," + atempo : "");
        if (labels.Count == 0) return null; // wszystko wyciszone – konwersja bez dźwięku (AllMuted)
        if (labels.Count == 1) return $"{parts[0]};{labels[0]}{tail}[aout]";
        return $"{string.Join(";", parts)};{string.Concat(labels)}amix=inputs=2:duration=longest:normalize=0,{tail}[aout]";
    }
}
