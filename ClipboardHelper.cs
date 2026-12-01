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
    public static void CopyFile(string path)
    {
        var data = new DataObject();
        data.SetFileDropList(new StringCollection { path });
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
