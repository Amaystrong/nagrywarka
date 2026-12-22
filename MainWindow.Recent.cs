using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nagrywarka;

/// <summary>Karta „Ostatnie nagrania” w oknie głównym: 5 ostatnich gotowych plików z Kopiuj / Pokaż w folderze / Zapisz jako.</summary>
public partial class MainWindow
{
    private void InitRecent()
    {
        RecentFiles.Changed += RefreshRecent;
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) RefreshRecent(); };
        RefreshRecent();
    }

    internal void RefreshRecent()
    {
        var entries = RecentFiles.All().Take(RecentFiles.Keep).ToList();
        RecentPanel.Children.Clear();
        RecentEmpty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var res = Application.Current.Resources;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var row = new DockPanel { Margin = new Thickness(0, i == 0 ? 0 : 6, 0, 0) };
            Button Icon(string glyph, string tip, Action click)
            {
                var b = new Button { Style = (Style)res["IconButton"], Content = glyph, Width = 32, Height = 30, FontSize = 13, ToolTip = tip, Margin = new Thickness(4, 0, 0, 0) };
                b.Click += (_, _) => click();
                DockPanel.SetDock(b, Dock.Right);
                return b;
            }
            // od prawej: Udostępnij linkiem, Zapisz jako, Pokaż w folderze, Kopiuj
            row.Children.Add(Icon("\uE72D", "Udostępnij linkiem (catbox.moe – publiczny link do schowka)", () => _ = CatboxUploader.ShareAsync(e.Files, _settings, this)));
            row.Children.Add(Icon("\uE74E", "Zapisz jako…", () => RecentFiles.SaveAs(e, this, _settings.AutoSaveFolder)));
            row.Children.Add(Icon("\uE838", "Pokaż w folderze", () => RecentFiles.ShowInFolder(e)));
            row.Children.Add(Icon("\uE8C8", "Kopiuj do schowka (potem Ctrl+V w Discordzie / Messengerze)", () =>
            {
                RecentFiles.Copy(e);
                Toast.Show(this, true, "Skopiowano do schowka", e.Name);
            }));
            // 1.8.1: ikona rodzaju – dźwięk (MP3) albo film / animacja
            var kind = new TextBlock
            {
                Text = e.IsAudio ? "\uE8D6" : "\uE714", Style = (Style)res["IconText"], FontSize = 15, Width = 26,
                VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)res[e.IsAudio ? "AccentBrush" : "DimTextBrush"],
                ToolTip = e.IsAudio ? "Dźwięk (MP3)" : "Film",
            };
            DockPanel.SetDock(kind, Dock.Left);
            row.Children.Add(kind);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = e.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13, ToolTip = e.Summary });
            text.Children.Add(new TextBlock
            {
                Text = $"{(e.Bytes / 1_000_000.0).ToString("0.00", CultureInfo.CurrentCulture)} MB · {When(e.Created)}",
                FontSize = 11, Foreground = (Brush)res["DimTextBrush"],
            });
            row.Children.Add(text);
            RecentPanel.Children.Add(row);
        }
        (Application.Current as App)?.UpdateTrayRecent(entries.Count > 0);
    }

#if DEBUG
    internal List<(string Tip, Button B)> TestRecentButtons() =>
        RecentPanel.Children.OfType<DockPanel>().FirstOrDefault()?.Children.OfType<Button>().Select(b => (b.ToolTip?.ToString() ?? "", b)).ToList() ?? new();
#endif

    private static string When(DateTime t) =>
        t.Date == DateTime.Today ? $"dziś {t:HH:mm}" : t.Date == DateTime.Today.AddDays(-1) ? $"wczoraj {t:HH:mm}" : t.ToString("d MMM HH:mm", CultureInfo.CurrentCulture);
}
