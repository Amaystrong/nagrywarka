using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;

namespace Nagrywarka;

public static class ClipboardHelper
{
    /// <summary>
    /// Kopiuje plik do schowka jako "plik" (CF_HDROP), tak jak Ctrl+C w Eksploratorze.
    /// Dzięki temu Ctrl+V w Discordzie/Messengerze wrzuca go jako załącznik.
    /// </summary>
    public static void CopyFile(string path) => CopyFiles(new[] { path });

    /// <summary>Kilka plików naraz (np. części podzielonego nagrania) – Ctrl+V wrzuca wszystkie.</summary>
    public static void CopyFiles(IEnumerable<string> paths)
    {
        if (App.NoClipboard) { Log.Write("test: schowek pominięty (" + string.Join(", ", paths.Select(Path.GetFileName)) + ")"); return; }
        var data = new DataObject();
        var list = new StringCollection();
        foreach (var p in paths) list.Add(p);
        data.SetFileDropList(list);
        // DROPEFFECT_COPY – Eksplorator przy wklejeniu skopiuje plik, a nie przeniesie
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1)));

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, true);
                return;
            }
            catch (COMException) when (attempt < 10)
            {
                Thread.Sleep(50); // schowek chwilowo zajęty przez inny program
            }
        }
    }
}
