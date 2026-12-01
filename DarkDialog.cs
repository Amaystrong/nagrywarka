using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nagrywarka;

public enum DialogKind { Info, Success, Warning, Error, Question }

/// <summary>
/// Ciemne okienko komunikatu w stylu programu (zamiast systemowego MessageBox).
///  - Show / ShowModal: zwykły komunikat albo pytanie (true = główny przycisk, false = drugi, null = zamknięte X),
///  - ShowAsync: to samo bez wstrzymywania kodu wywołującego (okno nie jest modalne dla wątku),
///  - Progress: okienko z paskiem postępu (np. pobieranie aktualizacji).
/// Właściciel = podane okno, jeśli jest widoczne; inaczej okno pojawia się na środku ekranu, na wierzchu.
/// </summary>
public sealed class DarkDialog : Window
{
    private readonly ProgressBar? _progress;
    private readonly TextBlock _message;
    private bool? _result;

    private DarkDialog(Window? owner, string title, string message, DialogKind kind,
        string primary, string? secondary, bool progress)
    {
        DarkWindow.Apply(this, resizable: false);
        Title = title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = owner == null;
        var visibleOwner = owner is { IsVisible: true } && owner.WindowState != WindowState.Minimized ? owner : null;
        if (visibleOwner != null)
        {
            Owner = visibleOwner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true;
        }

        var res = Application.Current.Resources;
        var (glyph, brush) = kind switch
        {
            DialogKind.Success => ("", (Brush)res["SuccessBrush"]),
            DialogKind.Warning => ("", (Brush)new SolidColorBrush(Color.FromRgb(0xF0, 0xB2, 0x32))),
            DialogKind.Error => ("", (Brush)res["DangerBrush"]),
            DialogKind.Question => ("", (Brush)res["AccentLightBrush"]),
            _ => ("", (Brush)res["AccentLightBrush"]),
        };

        var icon = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x27, 0x31)),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = glyph, Style = (Style)res["IconText"], FontSize = 18, Foreground = brush },
        };
        _message = new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20,
            Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        var body = new DockPanel { Margin = new Thickness(20, 8, 20, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        body.Children.Add(icon);
        body.Children.Add(_message);

        var stack = new StackPanel();
        stack.Children.Add(body);

        if (progress)
        {
            _progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 6, Margin = new Thickness(74, 14, 20, 0) };
            stack.Children.Add(_progress);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(20, 20, 20, 18) };
        if (secondary != null)
        {
            var b2 = new Button { Content = secondary, MinWidth = 96, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            b2.Click += (_, _) => Finish(false);
            buttons.Children.Add(b2);
        }
        if (!progress || secondary == null)
        {
            var b1 = new Button { Content = primary, MinWidth = 96, Style = (Style)res["PrimaryButton"], Padding = new Thickness(18, 8, 18, 8), IsDefault = true };
            if (secondary == null) b1.IsCancel = true;
            b1.Click += (_, _) => Finish(true);
            buttons.Children.Add(b1);
        }
        stack.Children.Add(buttons);

        var root = new DockPanel();
        var bar = new TitleBar { Title = title, CanMaximize = false };
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(stack);
        Content = new Border { BorderBrush = (Brush)res["BorderBrush"], BorderThickness = new Thickness(1), Child = root };

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Finish(secondary == null ? true : false); e.Handled = true; } };
    }

    public event Action<bool?>? Finished;

    private void Finish(bool? result)
    {
        _result = result;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Finished?.Invoke(_result);
        Owner?.Activate();
    }

    // ---------- API ----------

    /// <summary>Modalne okienko (czeka na odpowiedź, ale okna programu dalej się odświeżają).</summary>
    public static bool? ShowModal(Window? owner, string message, string title = "Nagrywarka",
        DialogKind kind = DialogKind.Info, string primary = "OK", string? secondary = null)
    {
        var d = new DarkDialog(owner, title, message, kind, primary, secondary, progress: false);
        d.ShowDialog();
        return d._result;
    }

    /// <summary>Niemodalne okienko – kod wywołujący czeka na wynik przez await, nic nie jest blokowane.</summary>
    public static Task<bool?> ShowAsync(Window? owner, string message, string title = "Nagrywarka",
        DialogKind kind = DialogKind.Info, string primary = "OK", string? secondary = null)
    {
        var tcs = new TaskCompletionSource<bool?>();
        var d = new DarkDialog(owner, title, message, kind, primary, secondary, progress: false);
        d.Finished += r => tcs.TrySetResult(r);
        d.Show();
        d.Activate();
        return tcs.Task;
    }

    /// <summary>Okienko z paskiem postępu. Zwraca okno – SetProgress / SetMessage / Close. Cancelled = kliknięto „Anuluj”.</summary>
    public static DarkDialog Progress(Window? owner, string message, string title = "Nagrywarka", string cancelText = "Anuluj")
    {
        var d = new DarkDialog(owner, title, message, DialogKind.Info, "OK", cancelText, progress: true);
        d.Show();
        return d;
    }

    public bool Cancelled => _result == false;

    public void SetProgress(double percent)
    {
        if (_progress != null) _progress.Value = Math.Clamp(percent, 0, 100);
    }

    public void SetMessage(string text) => _message.Text = text;

    /// <summary>Okno, do którego najlepiej „przypiąć” komunikat: aktywne okno programu, jeśli jest widoczne.</summary>
    public static Window? ActiveOwner() =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible && w is not DarkDialog)
        ?? Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w is MainWindow or EditorWindow);
}
