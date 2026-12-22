using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nagrywarka;

/// <summary>1.8.0: wybór źródła dźwięku komputera – „Cały komputer” albo jedna z aplikacji, które teraz grają.</summary>
public partial class MainWindow
{
    private sealed record SourceItem(string App, string Title, string? ExePath, bool Playing);

    private void FillAudioSources(bool refreshPlaying)
    {
        bool was = _loadingUi;
        _loadingUi = true;
        try
        {
            AudioSourcePanel.Visibility = _settings.RecordSystemAudio ? Visibility.Visible : Visibility.Collapsed;
            if (!ProcessLoopbackCapture.Supported)
            {
                AudioSourceBox.ItemsSource = new[] { Item(new SourceItem("", "Cały komputer", null, true)) };
                AudioSourceBox.SelectedIndex = 0;
                AudioSourceBox.IsEnabled = false;
                AudioSourceBox.ToolTip = "Dźwięk z jednej aplikacji wymaga Windows 10 w wersji 2004 lub nowszej – nagrywany jest cały komputer.";
                return;
            }
            var items = new List<SourceItem> { new("", "Cały komputer", null, true) };
            // listę aplikacji czytamy dopiero po rozwinięciu (przy starcie okna nic nie kosztuje)
            var playing = refreshPlaying ? AppAudio.Playing() : new List<AppAudio.App>();
            items.AddRange(playing.Select(a => new SourceItem(a.ProcessName, a.Title, a.ExePath, true)));
            var saved = _settings.SystemAudioApp;
            if (saved.Length > 0 && !items.Any(i => i.App.Equals(saved, StringComparison.OrdinalIgnoreCase)))
                items.Add(new SourceItem(saved, saved, null, false));
            AudioSourceBox.ItemsSource = items.Select(Item).ToList();
            AudioSourceBox.SelectedIndex = Math.Max(0, items.FindIndex(i => i.App.Equals(saved, StringComparison.OrdinalIgnoreCase)));
        }
        finally { _loadingUi = was; }
    }

    private static ComboBoxItem Item(SourceItem s)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = s.ExePath != null ? IconOf(s.ExePath) : null;
        if (icon != null) panel.Children.Add(new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0) });
        else if (s.App.Length == 0) panel.Children.Add(new TextBlock { Text = "\uE7F4", FontFamily = new FontFamily("Segoe MDL2 Assets"), Margin = new Thickness(0, 2, 6, 0) });
        panel.Children.Add(new TextBlock { Text = s.Title });
        if (!s.Playing) panel.Children.Add(new TextBlock { Text = "  (teraz nie gra)", Opacity = 0.6 });
        return new ComboBoxItem { Content = panel, Tag = s.App };
    }

    private static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    private static ImageSource? IconOf(string exe)
    {
        if (IconCache.TryGetValue(exe, out var c)) return c;
        ImageSource? src = null;
        try
        {
            using var ico = System.Drawing.Icon.ExtractAssociatedIcon(exe);
            if (ico != null)
            {
                src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
                src.Freeze();
            }
        }
        catch { }
        return IconCache[exe] = src;
    }

    private void AudioSource_DropDownOpened(object? sender, EventArgs e) => FillAudioSources(true);

    private void AudioSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || AudioSourceBox.SelectedItem is not ComboBoxItem { Tag: string app }) return;
        if (app == _settings.SystemAudioApp) return;
        _settings.SystemAudioApp = app;
        _settings.Save();
        Log.Write("dźwięk komputera: " + (app.Length == 0 ? "cały komputer" : "tylko " + app));
        if (_settings.ReplayEnabled) _ = ApplyReplayAsync(); // powtórka nagrywa dźwięk wg tych samych ustawień
        if (_settings.SoundReplayEnabled) ApplySoundReplay(); // 1.8.1: powtórka dźwięku też
    }
}
