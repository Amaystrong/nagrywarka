using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Nagrywarka;

/// <summary>
/// Mały ciemny komunikat w prawym dolnym rogu (nad paskiem zadań) monitora, na którym jest edytor.
/// Nie zabiera fokusu, sam znika po ~4 s (najechanie myszą wstrzymuje), kliknięcie zamyka, „Pokaż” otwiera folder z plikiem.
/// </summary>
public sealed class Toast : Window
{
    private static Toast? _current;
    private readonly IntPtr _monitor;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(4.5) };
    private readonly TranslateTransform _slide = new(0, 16);
    private bool _closing;

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    /// <param name="near">Okno, przy którego monitorze pokazać komunikat (może być zminimalizowane lub null).</param>
    /// <param name="file">Plik do pokazania w Eksploratorze (link „Pokaż”), opcjonalnie.</param>
    public static void Show(Window? near, bool success, string title, string subtitle, string? file = null)
    {
        _current?.CloseAnimated();
        IntPtr mon = IntPtr.Zero;
        if (near != null)
        {
            var h = new WindowInteropHelper(near).Handle;
            if (h != IntPtr.Zero) mon = MonitorFromWindow(h, 2 /* MONITOR_DEFAULTTONEAREST */);
        }
        _current = new Toast(mon, success, title, subtitle, file);
        _current.Show();
    }

    private Toast(IntPtr monitor, bool success, string title, string subtitle, string? file)
    {
        _monitor = monitor;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -10000; Top = -10000;
        Opacity = 0;

        var res = Application.Current.Resources;
        var accent = success ? (Brush)res["SuccessBrush"] : (Brush)res["DangerBrush"];
        var badge = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = accent, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = success ? "" : "", Style = (Style)res["IconText"], FontSize = 16, Foreground = Brushes.White },
        };
        var text = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 300 };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (subtitle.Length > 60) _timer.Interval = TimeSpan.FromSeconds(7); // dłuższa podpowiedź – więcej czasu na przeczytanie
        text.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = (Brush)res["SubtextBrush"], Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });

        var row = new DockPanel();
        var appIcon = new Image { Source = (ImageSource)res["AppIcon"], Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0), Opacity = 0.8 };
        DockPanel.SetDock(appIcon, Dock.Right);
        row.Children.Add(appIcon);
        if (file != null)
        {
            var show = new Button { Content = "Pokaż", Padding = new Thickness(10, 4, 10, 4), FontSize = 12, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            show.Click += (_, e) =>
            {
                e.Handled = true;
                if (File.Exists(file)) Process.Start(Native.ExplorerPath, $"/select,\"{file}\"");
                CloseAnimated();
            };
            DockPanel.SetDock(show, Dock.Right);
            row.Children.Add(show);
        }
        DockPanel.SetDock(badge, Dock.Left);
        row.Children.Add(badge);
        row.Children.Add(text);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(250, 0x1E, 0x1F, 0x25)),
            BorderBrush = (Brush)res["BorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(10), // miejsce na cień
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5 },
            RenderTransform = _slide,
            Child = row,
            Cursor = Cursors.Hand,
            ToolTip = "Kliknij, aby zamknąć",
        };

        MouseLeftButtonUp += (_, _) => CloseAnimated();
        MouseEnter += (_, _) => _timer.Stop();
        MouseLeave += (_, _) => { _timer.Stop(); _timer.Start(); };
        _timer.Tick += (_, _) => CloseAnimated();

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(h, Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
        };
        Loaded += (_, _) =>
        {
            Place();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            _slide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            _timer.Start();
        };
    }

    /// <summary>Prawy dolny róg obszaru roboczego (bez paska zadań) wybranego monitora.</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var monitors = MonitorInfo.GetAll();
        var m = monitors.FirstOrDefault(x => x.Handle == _monitor) ?? monitors.FirstOrDefault(x => x.Left == 0 && x.Top == 0) ?? monitors.First();
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        int h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        int margin = (int)Math.Round(8 * dpi.DpiScaleX);
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, m.WorkRight - w - margin, m.WorkBottom - h - margin, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    private void CloseAnimated()
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
        if (_current == this) _current = null;
    }
}
