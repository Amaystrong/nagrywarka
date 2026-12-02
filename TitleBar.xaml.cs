using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;

namespace Nagrywarka;

/// <summary>Ciemny pasek tytułu (ikona + tytuł + minimalizuj / maksymalizuj / zamknij) dla okien z WindowChrome.</summary>
public partial class TitleBar : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(TitleBar),
            new PropertyMetadata("", (d, e) => ((TitleBar)d).TitleText.Text = (string)e.NewValue));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    /// <summary>false = bez przycisku maksymalizacji (okno o stałym rozmiarze).</summary>
    public bool CanMaximize { get; set; } = true;

    public TitleBar()
    {
        InitializeComponent();
        foreach (var b in new[] { MinButton, MaxButton, CloseButton })
            WindowChrome.SetIsHitTestVisibleInChrome(b, true);
        Loaded += (_, _) =>
        {
            MaxButton.Visibility = CanMaximize ? Visibility.Visible : Visibility.Collapsed;
            var w = Window.GetWindow(this);
            if (w != null)
            {
                w.StateChanged += (_, _) => UpdateMaxGlyph(w);
                UpdateMaxGlyph(w);
            }
        };
    }

    private void UpdateMaxGlyph(Window w)
    {
        MaxButton.Content = w.WindowState == WindowState.Maximized ? "" : "";
        MaxButton.ToolTip = w.WindowState == WindowState.Maximized ? "Przywróć" : "Maksymalizuj";
    }

    private void Min_Click(object sender, RoutedEventArgs e) => Window.GetWindow(this)!.WindowState = WindowState.Minimized;

    private void Max_Click(object sender, RoutedEventArgs e)
    {
        var w = Window.GetWindow(this)!;
        w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Window.GetWindow(this)!.Close();
}

/// <summary>
/// Ciemne okno: WindowChrome (własny pasek tytułu), ciemna ramka DWM i zaokrąglone rogi Windows 11.
/// Wywołać w konstruktorze okna przed pokazaniem.
/// </summary>
public static class DarkWindow
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(Window window, bool resizable = true)
    {
        window.Background = (System.Windows.Media.Brush)Application.Current.Resources["BgBrush"];
        window.Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextBrush"];
        window.Icon = (System.Windows.Media.ImageSource)Application.Current.Resources["AppIcon"];
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 36,
            ResizeBorderThickness = resizable ? new Thickness(6) : new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            try
            {
                int on = 1, round = DWMWCP_ROUND;
                int border = 0x00332B2A; // COLORREF (BGR) #2A2B33
                int caption = 0x001C1716;  // #16171C
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            }
            catch { }
        };
        WindowFit.Attach(window); // okno zawsze mieści się w monitorze (np. po przeniesieniu z 4K na Full HD)
        // zmaksymalizowane okno wystaje o grubość ramki – kompensujemy marginesem
        window.StateChanged += (_, _) =>
        {
            if (window.Content is FrameworkElement root)
                root.Margin = window.WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        };
    }
}
