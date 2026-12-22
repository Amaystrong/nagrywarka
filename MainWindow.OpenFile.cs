using System.Windows;
using System.Windows.Input;

namespace Nagrywarka;

/// <summary>Konwersja filmu, który już jest na dysku: przycisk, przeciągnięcie pliku na okno albo Ctrl+V.</summary>
public partial class MainWindow
{
    internal static readonly string[] VideoExtensions =
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".ts", ".mts", ".m2ts", ".3gp", ".mpg", ".mpeg", ".gif",
    };

    internal static bool LooksLikeVideo(string path) =>
        File.Exists(path) && VideoExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private void InitOpenFile()
    {
        DragOver += (_, e) =>
        {
            e.Effects = DroppedVideo(e.Data) != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (DroppedVideo(e.Data) is { } f) OpenExternal(f);
            e.Handled = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            // Ctrl+V w oknie: plik skopiowany w Eksploratorze (nie w trakcie wpisywania w pole tekstowe / zmiany skrótu)
            if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control) return;
            if (_capturingHotkey || Keyboard.FocusedElement is System.Windows.Controls.TextBox { IsReadOnly: false }) return;
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var f = Clipboard.GetFileDropList().Cast<string>().FirstOrDefault(LooksLikeVideo);
                    if (f != null) { OpenExternal(f); e.Handled = true; }
                }
            }
            catch { }
        };
    }

    private static string? DroppedVideo(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files
            ? files.FirstOrDefault(LooksLikeVideo) : null;

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Film do konwersji",
            Filter = "Filmy|" + string.Join(";", VideoExtensions.Select(x => "*" + x)) + "|Wszystkie pliki|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        };
        if (dlg.ShowDialog(this) == true) OpenExternal(dlg.FileName);
    }

    /// <summary>
    /// Otwiera plik użytkownika w edytorze. Plik NIE jest kopiowany ani zmieniany – edytor tylko go czyta,
    /// a wszystko robocze (podgląd, rysunki, wynik) trafia do własnych folderów programu.
    /// </summary>
    internal void OpenExternal(string file)
    {
        if (!FFmpeg.Available) { ShowMessage("Brak FFmpeg – nie da się otworzyć filmu.", "Nagrywarka", DialogKind.Error); return; }
        Log.Write($"otwieranie pliku: {file}");
        var session = TempFiles.NewSession();
        var editor = new EditorWindow(Path.GetFullPath(file), session, _settings, external: true);
        editor.Show();
        editor.Activate();
    }
}
