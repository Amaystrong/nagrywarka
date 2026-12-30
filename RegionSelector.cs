using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace Nagrywarka;

/// <summary>
/// Przyciemniona nakładka na każdym monitorze – jak w Narzędziu Wycinanie:
///  - przeciągnij, aby zaznaczyć obszar; zaznaczenie można potem poprawiać (8 uchwytów) i przesuwać,
///  - „● Nagraj” / Enter / dwuklik w środku = zatwierdź, „✕” / Esc / prawy przycisk = anuluj,
///  - samo kliknięcie (bez przeciągania) = cały monitor, kliknięcie poza zaznaczeniem = nowe zaznaczenie.
/// 1.9.0: przycisk „Okno” na górnym pasku (albo klawisz W) – najechanie podświetla okno, kliknięcie je wybiera;
///  „Lista okien” = wybór z listy. Nagrywane jest samo okno (także gdy się przesuwa), bez okien, które je zasłaniają.
/// </summary>
public static class RegionSelector
{
    /// <summary>Pozycja paska względem zaznaczenia (te same jednostki dla wszystkich prostokątów).</summary>
    internal static Point BarPosition(Rect sel, Size bar, Rect work, double gap = 12) => OverlayWindow.BarPosition(sel, bar, work, gap);

    private static AppSettings? _settings;
    private static Action? _audioChanged;
    private static Action<bool>? _windowModeChanged;

    // ---------- 1.9.0: tryb „okno” (wspólny dla nakładek na wszystkich monitorach) ----------
    private static bool _windowMode;
    private static List<WindowTarget> _windows = new();
    private static DateTime _windowsAt;
    private static WindowTarget? _hover, _picked;

    private static void SetWindowMode(bool on)
    {
        if (_windowMode == on) return;
        _windowMode = on;
        _hover = _picked = null;
        if (on) RefreshWindowList();
        foreach (var w in _active ?? new()) { w.ModeChanged(); w.UpdateAudioButtons(); }
        _windowModeChanged?.Invoke(on);
    }

    private static void RefreshWindowList()
    {
        _windows = WindowTarget.List();
        _windowsAt = DateTime.UtcNow;
    }

    private static void RefreshAll() { foreach (var w in _active ?? new()) w.RefreshView(); }

    /// <param name="settings">Ustawienia TEGO nagrania (kopia domyślnych) – przełączniki na pasku „Nagraj” zmieniają tylko ją.</param>
    /// <param name="audioChanged">Wywoływane po przełączeniu dźwięku (np. odświeżenie okna głównego).</param>
    public static Task<CaptureRegion?> SelectAsync(AppSettings? settings = null, Action? audioChanged = null, Action<bool>? windowModeChanged = null)
    {
        _settings = settings;
        _audioChanged = audioChanged;
        _windowModeChanged = windowModeChanged;
        _windowMode = settings?.SelectWindowMode == true;
        _hover = _picked = null;
        if (_windowMode) RefreshWindowList();
        var tcs = new TaskCompletionSource<CaptureRegion?>();
        var windows = new List<OverlayWindow>();
        _active = windows;

        void Finish(CaptureRegion? region)
        {
            foreach (var w in windows) w.Close();
            windows.Clear();
            tcs.TrySetResult(region);
        }

        void SelectionStarted(OverlayWindow owner)
        {
            foreach (var w in windows) if (w != owner) w.ClearSelection();
        }

        foreach (var monitor in TestMonitors ?? MonitorInfo.GetAll())
        {
            var w = new OverlayWindow(monitor, Finish, SelectionStarted);
            windows.Add(w);
            w.Show();
        }
        // okno pod kursorem dostaje fokus (Esc / Enter)
        if (TestMonitors == null) windows.LastOrDefault()?.Activate();
        return tcs.Task;
    }

    private static List<OverlayWindow>? _active;
    /// <summary>Do testów: zmyślone monitory (np. poza ekranem) zamiast prawdziwych; nakładka nie bierze wtedy fokusu.</summary>
    internal static List<MonitorInfo>? TestMonitors;

    /// <summary>Anuluje trwające zaznaczanie (np. przy wyjściu z programu).</summary>
    internal static void CancelActive() { foreach (var w in _active?.ToList() ?? new()) w.CancelSelection(); }
#if DEBUG
    /// <summary>Do testów: ustawia zaznaczenie (DIP) na pierwszym monitorze, jakby użytkownik je narysował.</summary>
    internal static void TestSetSelection(Rect r) => _active?.FirstOrDefault()?.TestSetSelection(r);
    internal static void TestCancel() => CancelActive();
    /// <summary>Do testów: (zaznaczenie, pasek) w pikselach ekranu.</summary>
    internal static (Rect Sel, Rect Bar)? TestBar() => _active?.Select(w => w.TestBar()).FirstOrDefault(x => x != null);
    internal static string TestToggleAll() => _active?.FirstOrDefault()?.TestToggleAll() ?? "brak okna";
    /// <summary>Do testów: przyciski trybu (Obszar / Okno / Lista okien) na pierwszej nakładce.</summary>
    internal static (Button Area, Button Window, Button List)? TestModeButtons() => _active?.FirstOrDefault()?.TestModeButtons;
    internal static bool TestWindowMode => _windowMode;
    /// <summary>Do testów: najechanie na punkt ekranu (piksele fizyczne) w trybie okna i kliknięcie (wybór).</summary>
    internal static string TestHover(int x, int y, IEnumerable<WindowTarget>? snapshot = null)
    {
        if (snapshot != null) { _windows = snapshot.ToList(); _windowsAt = DateTime.UtcNow.AddHours(1); }
        _hover = WindowTarget.At(x, y, _windows);
        RefreshAll();
        return _hover?.Label ?? "brak";
    }
    internal static void TestPick(WindowTarget w) { _picked = w; RefreshAll(); }
    internal static ContextMenu? TestWindowList() => _active?.FirstOrDefault()?.TestWindowList();
    internal static WindowTarget? TestPicked => _picked;
    internal static void TestClearPick() { _picked = _hover = null; RefreshAll(); }
    internal static void TestSnapshot(string path) => _active?.FirstOrDefault()?.TestSnapshot(path);
    internal static void TestConfirm() => _active?.FirstOrDefault(w => w.HoldsPicked)?.TestConfirm();
    internal static (Rect Sel, string Label, bool BarVisible)? TestWindowView() =>
        _active?.Select(w => w.TestWindowView()).FirstOrDefault(v => v != null);
    /// <summary>Do testów: zachowanie 2.2.1 (pasek „Nagraj” bez omijania paska wyboru).</summary>
    internal static bool TestOldLayout;
    /// <summary>Do testów: widoczne elementy na nakładkach (nazwa, prostokąt w pikselach ekranu, punkt trafienia przycisku Nagraj).</summary>
    internal static List<(string Name, Rect Screen)> TestOwnRects() => _active?.SelectMany(w => w.TestOwnRects()).ToList() ?? new();
    /// <summary>Do testów: co jest pod środkiem przycisku „Nagraj” i przycisków paska wyboru (true = sam przycisk).</summary>
    internal static List<(string Name, bool Hit)> TestHits() => _active?.SelectMany(w => w.TestHits()).ToList() ?? new();
    internal static (double W, double H) TestHintSize() => _active?.FirstOrDefault()?.TestHintSize() ?? (0, 0);
#endif

    private static void ToggleAudio(bool microphone) =>
        Toggle(s =>
        {
            if (microphone) { s.RecordMicrophone = !s.RecordMicrophone; return; }
            // nagrywanie okna: aplikacja okna → cały komputer → wył. → aplikacja okna
            if (_windowMode && s.RecordSystemAudio && !s.WindowAudioWholeComputer) { s.WindowAudioWholeComputer = true; return; }
            s.RecordSystemAudio = !s.RecordSystemAudio;
            s.WindowAudioWholeComputer = false;
        });

    /// <summary>
    /// Przełącza opcję TYLKO dla tego nagrania (_settings to kopia – domyślne ustawienia z okna głównego się nie zmieniają)
    /// i odświeża paski na wszystkich monitorach.
    /// </summary>
    private static void Toggle(Action<AppSettings> change)
    {
        if (_settings == null) return;
        change(_settings);
        foreach (var w in _active ?? new()) w.UpdateAudioButtons();
        _audioChanged?.Invoke();
    }

    private enum Zone { None, Inside, N, S, E, W, NE, NW, SE, SW }
    private enum Mode { Idle, Drawing, Editing, Moving, Resizing }

    internal sealed class OverlayWindow : Window
    {
        private const double HandleSize = 9;
        private const double HitTolerance = 7;

        private readonly MonitorInfo _monitor;
        private readonly Action<CaptureRegion?> _finish;
        private readonly Action<OverlayWindow> _selectionStarted;
        private readonly Path _dim;
        private readonly Rectangle _selection;
        private readonly Border _sizeLabel;
        private readonly TextBlock _sizeText;
        private readonly Border _hint;
        private readonly Border _bar;
        private readonly Canvas _canvas;
        private readonly Dictionary<Zone, Rectangle> _handles = new();

        private Mode _mode = Mode.Idle;
        private Rect? _sel;              // zaznaczenie w DIP
        private Point _downPos;          // gdzie wciśnięto mysz
        private Rect _downSel;           // zaznaczenie w chwili wciśnięcia
        private Zone _dragZone;
        private bool _done;

        public OverlayWindow(MonitorInfo monitor, Action<CaptureRegion?> finish, Action<OverlayWindow> selectionStarted)
        {
            _monitor = monitor;
            _finish = finish;
            _selectionStarted = selectionStarted;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0; Top = 0; Width = 200; Height = 200;
            // alfa 1 zamiast 0 – inaczej kliknięcia "przelatywałyby" przez okno
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            Cursor = Cursors.Cross;
            if (TestMonitors != null) ShowActivated = false; // testy: nakładka poza ekranem nie zabiera fokusu

            _dim = new Path { Fill = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), IsHitTestVisible = false };
            _selection = new Rectangle
            {
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            _sizeText = new TextBlock { Foreground = Brushes.White, FontSize = 12 };
            _sizeLabel = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 0x16, 0x17, 0x1C)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 3, 7, 3),
                Child = _sizeText,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            _hintText = new TextBlock { Foreground = Brushes.White, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) };
            _areaBtn = MakeModeButton("\uE9A6", "Obszar", "Obszar albo cały ekran (W)");
            _windowBtn = MakeModeButton("\uE737", "Okno", "Nagraj jedno okno – także gdy je przesuwasz (W)");
            _areaBtn.Click += (_, _) => SetWindowMode(false);
            _windowBtn.Click += (_, _) => SetWindowMode(true);
            _listBtn = new Button
            {
                Style = (Style)Application.Current.Resources["IconButton"],
                Content = "Lista okien ▾", FontFamily = new FontFamily("Segoe UI"), FontSize = 13,
                Width = double.NaN, Height = 30, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(8, 0, 0, 0),
                Cursor = Cursors.Hand, ToolTip = "Wybierz okno z listy",
            };
            _listBtn.Click += (_, _) => ShowWindowList();
            var modePanel = new StackPanel { Orientation = Orientation.Horizontal };
            modePanel.Children.Add(_areaBtn);
            modePanel.Children.Add(_windowBtn);
            modePanel.Children.Add(_hintText);
            modePanel.Children.Add(_listBtn);
            _hint = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 0x1E, 0x1F, 0x25)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6, 5, 12, 5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 24, 0, 0),
                Cursor = Cursors.Arrow,
                Child = modePanel,
            };
            _hint.MouseLeftButtonDown += (_, e) => e.Handled = true; // klik w pasek trybu nie zaczyna zaznaczania
            UpdateModeButtons();
            if (_windowMode) Cursor = Cursors.Hand;

            _canvas = new Canvas();
            _canvas.Children.Add(_dim);
            _canvas.Children.Add(_selection);
            foreach (var z in new[] { Zone.NW, Zone.N, Zone.NE, Zone.E, Zone.SE, Zone.S, Zone.SW, Zone.W })
            {
                var h = new Rectangle
                {
                    Width = HandleSize, Height = HandleSize,
                    Fill = Brushes.White,
                    Stroke = new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1C)),
                    StrokeThickness = 1,
                    RadiusX = 1.5, RadiusY = 1.5,
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false,
                };
                _handles[z] = h;
                _canvas.Children.Add(h);
            }
            _canvas.Children.Add(_sizeLabel);

            _bar = BuildBar();
            _canvas.Children.Add(_bar);

            var root = new Grid();
            root.Children.Add(_canvas);
            root.Children.Add(_hint);
            Content = root;

            SourceInitialized += (_, _) => PlaceOnMonitor();
            Loaded += (_, _) => { PlaceOnMonitor(); Refresh(); };
            DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceOnMonitor);
            SizeChanged += (_, _) => Refresh();
            MouseLeftButtonDown += OnDown;
            MouseMove += OnMove;
            MouseLeftButtonUp += OnUp;
            MouseRightButtonUp += (_, _) => Cancel();
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { Cancel(); e.Handled = true; }
                else if (e.Key == Key.Enter && (_sel != null || _picked != null)) { Confirm(); e.Handled = true; }
                else if (e.Key == Key.S) { ToggleAudio(microphone: false); e.Handled = true; }
                else if (e.Key == Key.M) { ToggleAudio(microphone: true); e.Handled = true; }
                else if (e.Key == Key.W) { SetWindowMode(!_windowMode); e.Handled = true; }
            };
        }

        // ---------- 1.9.0: tryb okna ----------

        private readonly TextBlock _hintText;
        private readonly Button _areaBtn, _windowBtn, _listBtn;

        /// <summary>Przycisk trybu: własny szablon (tło z właściwości Background – wybrany = kolor akcentu).</summary>
        private static Button MakeModeButton(string glyph, string text, string tip)
        {
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            var b = new Button
            {
                Template = new ControlTemplate(typeof(Button)) { VisualTree = bd },
                Height = 30, Padding = new Thickness(10, 0, 12, 0), Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand, ToolTip = tip, Focusable = false,
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["IconFont"], FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
            sp.Children.Add(new TextBlock { Text = text, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            b.Content = sp;
            return b;
        }

        private void UpdateModeButtons()
        {
            var on = (Brush)Application.Current.Resources["AccentBrush"];
            var off = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33));
            _areaBtn.Background = _windowMode ? off : on;
            _windowBtn.Background = _windowMode ? on : off;
            _areaBtn.Foreground = _windowBtn.Foreground = Brushes.White;
            _listBtn.Visibility = _windowMode ? Visibility.Visible : Visibility.Collapsed;
            _hintText.Text = _windowMode
                ? "Najedź na okno i kliknij  ·  Esc = anuluj"
                : "Przeciągnij, aby zaznaczyć obszar  ·  kliknij = cały ekran  ·  Esc = anuluj";
        }

        public void ModeChanged()
        {
            if (_done) return;
            ReleaseMouseCapture();
            _sel = null;
            _mode = Mode.Idle;
            UpdateModeButtons();
            Cursor = _windowMode ? Cursors.Hand : Cursors.Cross;
            Refresh();
        }

        public void RefreshView() { if (!_done) Refresh(); }

        /// <summary>Czy wybrane okno „należy” do tego monitora (środek obszaru klienta) – tu pokazujemy pasek „Nagraj”.</summary>
        internal bool HoldsPicked => _picked is { } w && Contains(_monitor, (w.Client.Left + w.Client.Right) / 2, (w.Client.Top + w.Client.Bottom) / 2);

        private static bool Contains(MonitorInfo m, int x, int y) => x >= m.Left && x < m.Right && y >= m.Top && y < m.Bottom;

        private Point ToScreen(Point p)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return new Point(_monitor.Left + p.X * dpi.DpiScaleX, _monitor.Top + p.Y * dpi.DpiScaleY);
        }

        /// <summary>Prostokąt (piksele fizyczne ekranu) → DIP tej nakładki.</summary>
        private Rect ToLocal(Native.RECT r)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return new Rect(new Point((r.Left - _monitor.Left) / dpi.DpiScaleX, (r.Top - _monitor.Top) / dpi.DpiScaleY),
                            new Point((r.Right - _monitor.Left) / dpi.DpiScaleX, (r.Bottom - _monitor.Top) / dpi.DpiScaleY));
        }

        private void WindowHover(Point local)
        {
            if ((DateTime.UtcNow - _windowsAt).TotalMilliseconds > 700) RefreshWindowList();
            var sp = ToScreen(local);
            var w = WindowTarget.At((int)sp.X, (int)sp.Y, _windows);
            if (w?.Handle == _hover?.Handle) return;
            _hover = w;
            RefreshAll();
        }

        private void WindowPick()
        {
            if (_hover == null) return;
            _picked = _hover;
            RefreshAll();
        }

        private void ConfirmWindow()
        {
            if (_done || _picked == null) return;
            var now = WindowTarget.Refresh(_picked.Handle);
            if (now == null) { _picked = _hover = null; RefreshWindowList(); RefreshAll(); return; }
            if (now.Protected) { _protectedWarning = true; Refresh(); return; }
            if (now.ClientWidth < 32 || now.ClientHeight < 32) return;
            _done = true;
            _finish(now.ToRegion());
        }

        private bool _protectedWarning;

        private void ShowWindowList() => BuildWindowList().IsOpen = true;

        private ContextMenu BuildWindowList()
        {
            var menu = new ContextMenu { PlacementTarget = _listBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var all = WindowTarget.List(includeMinimized: true);
            if (all.Count == 0) menu.Items.Add(new MenuItem { Header = "Brak okien do nagrania", IsEnabled = false });
            // 2.0.1: było 25 – przy wielu otwartych oknach zminimalizowane (na końcu kolejności) w ogóle nie trafiały na listę;
            // menu samo się przewija, więc pokazujemy do 60, a resztę zliczamy
            const int MaxItems = 60;
            foreach (var w in all.Take(MaxItems))
            {
                var label = w.Label + (w.ProcessName.Length > 0 && !w.Label.Contains(w.ProcessName, StringComparison.OrdinalIgnoreCase) ? $"  ({w.ProcessName})" : "")
                    + (w.Minimized ? "  – zminimalizowane" : "");
                var item = new MenuItem { Header = label };
                item.Click += async (_, _) =>
                {
                    if (w.Minimized) { w.RestoreIfMinimized(); await Task.Delay(350); }
                    RefreshWindowList();
                    _picked = _hover = WindowTarget.Refresh(w.Handle);
                    RefreshAll();
                };
                menu.Items.Add(item);
            }
            if (all.Count > MaxItems) menu.Items.Add(new MenuItem { Header = $"… i jeszcze {all.Count - MaxItems} (zamknij lub zminimalizuj zbędne okna)", IsEnabled = false });
            return menu;
        }

#if DEBUG
        internal (Button, Button, Button) TestModeButtons => (_areaBtn, _windowBtn, _listBtn);
        internal (double, double) TestHintSize() { var h = HintRect(); return h.IsEmpty ? (0, 0) : (h.Width, h.Height); }
        private Rect ScreenOf(FrameworkElement e) =>
            new(e.PointToScreen(new Point(0, 0)), e.PointToScreen(new Point(e.ActualWidth, e.ActualHeight)));
        internal List<(string, Rect)> TestOwnRects()
        {
            UpdateLayout();
            var l = new List<(string, Rect)>();
            foreach (var (n, e) in new (string, FrameworkElement)[] { ("pasek wyboru", _hint), ("pasek Nagraj", _bar), ("napis z nazwą", _sizeLabel) })
                if (e.IsVisible && e.ActualWidth > 0) l.Add((n + " @" + _monitor.DeviceName, ScreenOf(e)));
            return l;
        }
        internal List<(string, bool)> TestHits()
        {
            UpdateLayout();
            var l = new List<(string, bool)>();
            foreach (var (n, b) in new (string, FrameworkElement?)[] { ("Nagraj", _recordBtn), ("Obszar", _areaBtn), ("Okno", _windowBtn), ("Lista okien", _listBtn),
                         ("dźwięk", _sysAudioBtn), ("mikrofon", _micBtn) })
            {
                if (b == null || !b.IsVisible || b.ActualWidth <= 0) continue;
                // środek i rogi (3 px do środka) – cały przycisk ma być klikalny
                bool all = true;
                foreach (var (fx, fy) in new[] { (0.5, 0.5), (0, 0), (1, 0), (0, 1), (1, 1) })
                {
                    var pt = b.TranslatePoint(new Point(Math.Clamp(b.ActualWidth * fx, 3, b.ActualWidth - 3), Math.Clamp(b.ActualHeight * fy, 3, b.ActualHeight - 3)), this);
                    var hit = InputHitTest(pt) as DependencyObject;
                    bool inside = false;
                    for (var d = hit; d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)) if (d == b) { inside = true; break; }
                    all &= inside;
                }
                l.Add((n + " @" + _monitor.DeviceName, all));
            }
            return l;
        }
        internal void TestConfirm() => ConfirmWindow();
        /// <summary>Do testów: menu „Lista okien” bez otwierania (pozycje jak po kliknięciu).</summary>
        internal ContextMenu TestWindowList() => BuildWindowList();
        internal void TestSnapshot(string path)
        {
            var el = (FrameworkElement)Content;
            var dpi = VisualTreeHelper.GetDpi(this);
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(el.ActualWidth * dpi.DpiScaleX), (int)(el.ActualHeight * dpi.DpiScaleY),
                96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x40, 0x60, 0x80)), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight)); // „pulpit” pod nakładką
                dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            }
            rtb.Render(dv);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(path);
            enc.Save(fs);
        }
        internal (Rect Sel, string Label, bool BarVisible)? TestWindowView() =>
            _sel is { } r && _windowMode ? (new Rect(ToScreen(r.TopLeft), ToScreen(r.BottomRight)), _sizeText.Text, _bar.Visibility == Visibility.Visible) : null;
#endif

        // ---------- pasek „● Nagraj  ✕” przy zaznaczeniu ----------

        private Border BuildBar()
        {
            var record = new Button { Style = (Style)Application.Current.Resources["PrimaryButton"], Padding = new Thickness(14, 6, 14, 6), Cursor = Cursors.Hand };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x4B, 0x55)), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = "Nagraj", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold });
            content.Children.Add(new TextBlock { Text = "  Enter", Foreground = new SolidColorBrush(Color.FromRgb(0xC5, 0xCA, 0xFF)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            record.Content = content;
            record.Click += (_, _) => Confirm();
            _recordBtn = record;

            var cancel = new Button
            {
                Style = (Style)Application.Current.Resources["IconButton"],
                Content = "", Width = 34, Height = 32, Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "Anuluj (Esc)", Cursor = Cursors.Hand,
            };
            cancel.Click += (_, _) => Cancel();

            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(record);
            if (_settings != null)
            {
                _sysAudioBtn = MakeToggle(() => ToggleAudio(microphone: false));
                _micBtn = MakeToggle(() => ToggleAudio(microphone: true));
                _cursorBtn = MakeToggle(() => Toggle(s => s.EffectCursor = !s.EffectCursor));
                _clicksBtn = MakeToggle(() => Toggle(s => s.EffectClicks = !s.EffectClicks));
                _keysBtn = MakeToggle(() => Toggle(s => s.EffectKeys = !s.EffectKeys));
                panel.Children.Add(_sysAudioBtn);
                panel.Children.Add(_micBtn);
                panel.Children.Add(new Border { Width = 1, Height = 22, Margin = new Thickness(8, 0, 2, 0), Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)) });
                panel.Children.Add(_cursorBtn);
                panel.Children.Add(_clicksBtn);
                panel.Children.Add(_keysBtn);
                UpdateAudioButtons();
            }
            panel.Children.Add(cancel);
            return new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(245, 0x1E, 0x1F, 0x25)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6),
                Child = panel,
                Visibility = Visibility.Collapsed,
                Cursor = Cursors.Arrow,
            };
        }

        private BarToggle? _sysAudioBtn, _micBtn, _cursorBtn, _clicksBtn, _keysBtn;
        private Button? _recordBtn;

        private static BarToggle MakeToggle(Action onClick)
        {
            var b = new BarToggle { Margin = new Thickness(6, 0, 0, 0) };
            b.Click += (_, _) => onClick();
            return b;
        }

        /// <summary>Wł. = fioletowe tło i biała ikona, wył. = ciemne tło, szara ikona z ukośną kreską.</summary>
        public void UpdateAudioButtons()
        {
            if (_settings == null) return;
            const string suffix = "  (tylko to nagranie)";
            // 2.1.1: nagrywanie okna – domyślnie dźwięk samej aplikacji okna; S: aplikacja → cały komputer → wył.
            if (_windowMode && _settings.RecordSystemAudio)
                _sysAudioBtn?.Set(_settings.WindowAudioWholeComputer ? "\uE7F4" : "\uE767", true, _settings.WindowAudioWholeComputer
                    ? $"Dźwięk: cały komputer{suffix}  ·  S – wyłącz"
                    : $"Dźwięk: tylko aplikacja nagrywanego okna{suffix}  ·  S – cały komputer");
            else
                _sysAudioBtn?.Set("", _settings.RecordSystemAudio, $"Dźwięk systemowy: {(_settings.RecordSystemAudio ? (_settings.SystemAudioApp.Length > 0 && ProcessLoopbackCapture.Supported ? $"wł. – tylko {_settings.SystemAudioApp}" : "wł.") : "wył.")}{suffix}  ·  S");
            _micBtn?.Set("", _settings.RecordMicrophone, $"Mikrofon: {(_settings.RecordMicrophone ? "wł." : "wył.")}{suffix}  ·  M");
            _cursorBtn?.Set("", _settings.EffectCursor, $"Podświetlenie kursora: {(_settings.EffectCursor ? "wł." : "wył.")}{suffix}");
            _clicksBtn?.Set("", _settings.EffectClicks, $"Efekt kliknięć: {(_settings.EffectClicks ? "wł." : "wył.")}{suffix}");
            _keysBtn?.Set("", _settings.EffectKeys, $"Pokazuj klawisze: {(_settings.EffectKeys ? "wł." : "wył.")}{suffix}");
        }

        /// <summary>Do testów: stany przycisków na pasku (kolejność: dźwięk, mikrofon, kursor, kliknięcia, klawisze).</summary>
#if DEBUG
        internal BarToggle?[] TestToggles => new[] { _sysAudioBtn, _micBtn, _cursorBtn, _clicksBtn, _keysBtn };
#endif
        private void PlaceOnMonitor()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height,
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        }

        internal void CancelSelection() => Cancel();
#if DEBUG
        internal void TestSetSelection(Rect r) { _sel = r; _mode = Mode.Editing; Refresh(); }
        internal (Rect Sel, Rect Bar)? TestBar()
        {
            if (_sel is not { } r || _bar.Visibility != Visibility.Visible) return null;
            var a = _bar.PointToScreen(new Point(0, 0));
            var b = _bar.PointToScreen(new Point(_bar.ActualWidth, _bar.ActualHeight));
            return (new Rect(PointToScreen(r.TopLeft), PointToScreen(r.BottomRight)), new Rect(a, b));
        }

        /// <summary>
        /// Test paska: dla każdego przełącznika sprawdza, czy punkt w jego środku trafia w przycisk (a nie w nakładkę pod spodem),
        /// czy wciśnięcie myszy nie zaczyna nowego zaznaczenia, i przełącza go tak jak kliknięcie (przez UI Automation).
        /// </summary>
        internal string TestToggleAll()
        {
            var sb = new System.Text.StringBuilder();
            var selBefore = _sel;
            foreach (var t in TestToggles)
            {
                if (t == null) continue;
                var center = t.TranslatePoint(new Point(t.ActualWidth / 2, t.ActualHeight / 2), this);
                var hit = InputHitTest(center) as DependencyObject; // to samo trafienie, którego używa prawdziwa mysz
                bool onButton = false;
                var chain = new List<string>();
                for (var d = hit; d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)) { chain.Add(d.GetType().Name); if (d == t) { onButton = true; break; } }
                sb.AppendLine("  łańcuch: " + string.Join(" > ", chain));
                var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent };
                (hit as UIElement ?? t).RaiseEvent(down);
                bool before = t.IsOn;
                var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(t);
                ((System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();
                Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                sb.AppendLine($"{t.ToolTip}: punkt {center}, trafiony {hit?.GetType().Name ?? "nic"}, trafienie w przycisk={onButton}, wł. przed={before}, po={t.IsOn}");
            }
            sb.AppendLine($"zaznaczenie bez zmian: {_sel == selBefore && _mode == Mode.Editing}");
            return sb.ToString();
        }
#endif

        public void ClearSelection()
        {
            if (_done) return;
            _sel = null;
            _mode = Mode.Idle;
            Refresh();
        }

        private void Cancel()
        {
            if (_done) return;
            _done = true;
            _finish(null);
        }

        private void Confirm()
        {
            if (_windowMode) { ConfirmWindow(); return; }
            if (_done || _sel is not { } r) return;
            var px = ToPixels(r);
            if (px.W < 32 || px.H < 32) return;
            _done = true;
            _finish(new CaptureRegion(_monitor, _monitor.Left + px.X, _monitor.Top + px.Y, px.W, px.H));
        }

        private void FinishWholeMonitor()
        {
            if (_done) return;
            _done = true;
            _finish(new CaptureRegion(_monitor, _monitor.Left, _monitor.Top, _monitor.Width & ~1, _monitor.Height & ~1));
        }

        // ---------- mysz ----------

        private Zone HitZone(Point p)
        {
            if (_sel is not { } r) return Zone.None;
            double t = HitTolerance;
            bool nearL = Math.Abs(p.X - r.Left) <= t, nearR = Math.Abs(p.X - r.Right) <= t;
            bool nearT = Math.Abs(p.Y - r.Top) <= t, nearB = Math.Abs(p.Y - r.Bottom) <= t;
            bool inX = p.X >= r.Left - t && p.X <= r.Right + t, inY = p.Y >= r.Top - t && p.Y <= r.Bottom + t;
            if (nearT && nearL) return Zone.NW;
            if (nearT && nearR) return Zone.NE;
            if (nearB && nearL) return Zone.SW;
            if (nearB && nearR) return Zone.SE;
            if (nearT && inX) return Zone.N;
            if (nearB && inX) return Zone.S;
            if (nearL && inY) return Zone.W;
            if (nearR && inY) return Zone.E;
            if (r.Contains(p)) return Zone.Inside;
            return Zone.None;
        }

        private static Cursor CursorFor(Zone z) => z switch
        {
            Zone.N or Zone.S => Cursors.SizeNS,
            Zone.E or Zone.W => Cursors.SizeWE,
            Zone.NW or Zone.SE => Cursors.SizeNWSE,
            Zone.NE or Zone.SW => Cursors.SizeNESW,
            Zone.Inside => Cursors.SizeAll,
            _ => Cursors.Cross,
        };

        private void OnDown(object sender, MouseButtonEventArgs e)
        {
            if (_done) return;
            var p = e.GetPosition(this);
            if (_windowMode)
            {
                WindowHover(p);
                if (e.ClickCount == 2 && _picked != null && _hover?.Handle == _picked.Handle) { ConfirmWindow(); return; }
                WindowPick();
                return;
            }
            var zone = HitZone(p);
            if (e.ClickCount == 2 && zone == Zone.Inside) { Confirm(); return; }

            _downPos = p;
            CaptureMouse();
            if (zone == Zone.None)
            {
                // nowe zaznaczenie (także na innym monitorze – tamto znika)
                _selectionStarted(this);
                _mode = Mode.Drawing;
                _sel = new Rect(p, p);
            }
            else
            {
                _downSel = _sel!.Value;
                _dragZone = zone;
                _mode = zone == Zone.Inside ? Mode.Moving : Mode.Resizing;
            }
            Refresh();
        }

        private void OnMove(object sender, MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            if (_windowMode) { if (!_done) WindowHover(p); return; }
            switch (_mode)
            {
                case Mode.Drawing:
                    _sel = Clamp(new Rect(_downPos, p));
                    Refresh();
                    break;
                case Mode.Moving:
                {
                    var r = _downSel;
                    double x = Math.Clamp(r.X + p.X - _downPos.X, 0, Math.Max(0, ActualWidth - r.Width));
                    double y = Math.Clamp(r.Y + p.Y - _downPos.Y, 0, Math.Max(0, ActualHeight - r.Height));
                    _sel = new Rect(x, y, r.Width, r.Height);
                    Refresh();
                    break;
                }
                case Mode.Resizing:
                    _sel = Resize(_downSel, _dragZone, p.X - _downPos.X, p.Y - _downPos.Y);
                    Refresh();
                    break;
                default:
                    Cursor = CursorFor(HitZone(p));
                    break;
            }
        }

        private void OnUp(object sender, MouseButtonEventArgs e)
        {
            if (_windowMode) return;
            if (_done || _mode == Mode.Idle || _mode == Mode.Editing) return;
            ReleaseMouseCapture();
            var mode = _mode;
            _mode = Mode.Editing;

            if (mode == Mode.Drawing)
            {
                var px = ToPixels(_sel ?? Rect.Empty);
                if (px.W < 8 && px.H < 8)
                {
                    FinishWholeMonitor(); // samo kliknięcie – cały monitor
                    return;
                }
                if (px.W < 32 || px.H < 32)
                {
                    // za mały obszar – zaczynamy od nowa
                    _sel = null;
                    _mode = Mode.Idle;
                }
            }
            Refresh();
            Cursor = CursorFor(HitZone(e.GetPosition(this)));
        }

        private Rect Clamp(Rect r)
        {
            double x1 = Math.Clamp(r.Left, 0, ActualWidth), y1 = Math.Clamp(r.Top, 0, ActualHeight);
            double x2 = Math.Clamp(r.Right, 0, ActualWidth), y2 = Math.Clamp(r.Bottom, 0, ActualHeight);
            return new Rect(new Point(x1, y1), new Point(x2, y2));
        }

        private Rect Resize(Rect r, Zone z, double dx, double dy)
        {
            const double min = 24;
            double l = r.Left, t = r.Top, rr = r.Right, b = r.Bottom;
            if (z is Zone.W or Zone.NW or Zone.SW) l = Ranges.ClampLow(l + dx, 0, rr - min);
            if (z is Zone.E or Zone.NE or Zone.SE) rr = Ranges.ClampHigh(rr + dx, l + min, ActualWidth);
            if (z is Zone.N or Zone.NW or Zone.NE) t = Ranges.ClampLow(t + dy, 0, b - min);
            if (z is Zone.S or Zone.SW or Zone.SE) b = Ranges.ClampHigh(b + dy, t + min, ActualHeight);
            return new Rect(new Point(l, t), new Point(rr, b));
        }

        // ---------- rysowanie ----------

        private void Refresh()
        {
            if (_windowMode) { RefreshWindowMode(); return; }
            RefreshArea();
        }

        /// <summary>Tryb okna: przyciemnienie wszystkiego poza obszarem klienta podświetlonego / wybranego okna.</summary>
        private void RefreshWindowMode()
        {
            var full = new RectangleGeometry(new Rect(0, 0, Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1)));
            foreach (var h in _handles.Values) h.Visibility = Visibility.Collapsed;
            _hint.Visibility = Visibility.Visible;
            PlaceHint();
            var w = _picked ?? _hover;
            if (w == null)
            {
                _sel = null;
                _dim.Data = full;
                _selection.Visibility = _sizeLabel.Visibility = _bar.Visibility = Visibility.Collapsed;
                return;
            }
            var r = ToLocal(w.Client);
            _sel = r;
            _dim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(r));
            bool picked = _picked != null && w.Handle == _picked.Handle;
            _selection.Stroke = picked ? Brushes.White : (Brush)Application.Current.Resources["AccentBrush"];
            _selection.StrokeThickness = picked ? 1.5 : 3;
            _selection.StrokeDashArray = picked ? new DoubleCollection { 4, 3 } : null;
            Canvas.SetLeft(_selection, r.X); Canvas.SetTop(_selection, r.Y);
            _selection.Width = Math.Max(0, r.Width); _selection.Height = Math.Max(0, r.Height);
            bool visibleHere = r.IntersectsWith(new Rect(0, 0, ActualWidth, ActualHeight));
            _selection.Visibility = visibleHere ? Visibility.Visible : Visibility.Collapsed;

            bool prot = picked && _protectedWarning;
            _sizeText.Text = prot ? "To okno blokuje nagrywanie – wybierz inne albo nagraj obszar"
                                  : $"{w.Label}  ·  {w.ClientWidth & ~1} × {w.ClientHeight & ~1}";
            _sizeText.Foreground = prot ? new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A)) : Brushes.White;
            var labelPos = new Point(Math.Clamp(r.X, 0, Math.Max(0, ActualWidth - 200)), r.Y > 30 ? r.Y - 28 : Math.Max(0, r.Y) + 6);
            Canvas.SetLeft(_sizeLabel, labelPos.X); Canvas.SetTop(_sizeLabel, labelPos.Y);
            _sizeLabel.Visibility = visibleHere ? Visibility.Visible : Visibility.Collapsed;

            _bar.Visibility = picked && HoldsPicked ? Visibility.Visible : Visibility.Collapsed;
            if (_bar.Visibility == Visibility.Visible)
            {
                _bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var dpi = VisualTreeHelper.GetDpi(this);
                var work = new Rect(
                    new Point((_monitor.WorkLeft - _monitor.Left) / dpi.DpiScaleX, (_monitor.WorkTop - _monitor.Top) / dpi.DpiScaleY),
                    new Point((_monitor.WorkRight - _monitor.Left) / dpi.DpiScaleX, (_monitor.WorkBottom - _monitor.Top) / dpi.DpiScaleY));
                var clipped = Rect.Intersect(r, work);
                var sel = clipped.IsEmpty ? r : clipped;
                _sizeLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Point pos;
#if DEBUG
                if (TestOldLayout)
                {
                    // zachowanie 2.2.1 (do testu, który ma na nim paść)
                    pos = BarPosition(sel, _bar.DesiredSize, work);
                    var obar = new Rect(pos, _bar.DesiredSize);
                    var olabel = new Rect(labelPos, _sizeLabel.DesiredSize);
                    if (obar.IntersectsWith(olabel))
                    {
                        olabel.Y = Math.Max(0, r.Y) + 6;
                        if (obar.IntersectsWith(olabel)) olabel.Y = obar.Bottom + 4;
                        Canvas.SetTop(_sizeLabel, olabel.Y);
                    }
                    Canvas.SetLeft(_bar, pos.X); Canvas.SetTop(_bar, pos.Y);
                    return;
                }
#endif
                // 2.2.2: pasek wyboru (Obszar | Okno | Lista okien) zostaje u góry – do zmiany wyboru – więc „Nagraj” go omija
                // (do 2.2.1 przy oknie zmaksymalizowanym / blisko góry ekranu „Nagraj” leżał pod nim, zakryty w 2/3)
                var hint = HintRect();
                var lay = LayoutPicked(sel, r, _bar.DesiredSize, _sizeLabel.DesiredSize, labelPos, work, hint, OthersLocal());
                if (lay.HideHint) _hint.Visibility = Visibility.Collapsed;
                Canvas.SetLeft(_bar, lay.Bar.X); Canvas.SetTop(_bar, lay.Bar.Y);
                Canvas.SetTop(_sizeLabel, lay.LabelY);
            }
        }

        /// <summary>2.2.2: pasek wyboru pod innymi naszymi paskami u góry (np. nagrywanie samego dźwięku), a nie na nich.</summary>
        private void PlaceHint()
        {
#if DEBUG
            if (TestOldLayout) return;
#endif
            if (_hint.Visibility != Visibility.Visible) return;
            _hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var m = _hint.Margin;
            var size = new Size(_hint.DesiredSize.Width - m.Left - m.Right, _hint.DesiredSize.Height - m.Top - m.Bottom);
            double top = 24;
            var others = OthersLocal();
            for (int i = 0; i < 4; i++)
            {
                var r = HintRect(size, ActualWidth, top);
                var hit = others.Where(o => OwnBars.Clear(r, new[] { o }, 8) == false).ToList();
                if (hit.Count == 0) break;
                top = Math.Round(hit.Max(o => o.Bottom) + 8);
            }
            if (Math.Abs(m.Top - top) > 0.5) _hint.Margin = new Thickness(m.Left, top, m.Right, m.Bottom);
        }

        /// <summary>Pasek wyboru trybu w DIP tej nakładki (Empty, gdy ukryty) – liczony tak, jak go ułoży siatka (środek, 24 od góry).</summary>
        private Rect HintRect()
        {
            if (_hint.Visibility != Visibility.Visible) return Rect.Empty;
            _hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var m = _hint.Margin;
            return HintRect(new Size(_hint.DesiredSize.Width - m.Left - m.Right, _hint.DesiredSize.Height - m.Top - m.Bottom), ActualWidth, m.Top);
        }

        internal static Rect HintRect(Size hint, double viewWidth, double top = 24) =>
            new(Math.Round((viewWidth - hint.Width) / 2), top, hint.Width, hint.Height);

        /// <summary>Inne nasze paski (np. nagrywanie samego dźwięku) w DIP tej nakładki.</summary>
        private List<Rect> OthersLocal()
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return OwnBars.Taken().Select(t => new Rect((t.X - _monitor.Left) / dpi.DpiScaleX, (t.Y - _monitor.Top) / dpi.DpiScaleY,
                t.Width / dpi.DpiScaleX, t.Height / dpi.DpiScaleY)).Where(t => t.IntersectsWith(new Rect(0, 0, ActualWidth, ActualHeight))).ToList();
        }

        /// <summary>
        /// 2.2.2: układ po wyborze okna (DIP nakładki): pasek „Nagraj” nie nachodzi na pasek wyboru ani na inne nasze paski;
        /// gdy nie ma na to miejsca – pasek wyboru znika (zmiana wyboru dalej: klik w inne okno, W, Esc). Napis z nazwą okna – obok obu.
        /// </summary>
        internal static (Point Bar, double LabelY, bool HideHint) LayoutPicked(Rect sel, Rect win, Size bar, Size label, Point labelPos,
            Rect work, Rect hint, IReadOnlyCollection<Rect> others)
        {
            const double gap = 8;
            var p0 = BarPosition(sel, bar, work);
            var taken = new List<Rect>(others);
            if (!hint.IsEmpty) taken.Add(hint);
            bool hide = false;
            var p = OwnBars.Avoid(p0, bar, work, taken, gap);
            if (p == null && !hint.IsEmpty) { hide = true; taken.Remove(hint); p = OwnBars.Avoid(p0, bar, work, taken, gap); }
            var pos = p ?? p0;
            var barRect = new Rect(pos, bar);
            var avoid = new List<Rect>(taken) { barRect };
            double ly = labelPos.Y;
            foreach (var y in new[] { labelPos.Y, Math.Max(0, win.Y) + 6, barRect.Bottom + 4, hide || hint.IsEmpty ? barRect.Bottom + 4 : hint.Bottom + 4, barRect.Top - 4 - label.Height })
                if (OwnBars.Clear(new Rect(new Point(labelPos.X, y), label), avoid, 4)) { ly = y; break; }
            return (pos, ly, hide);
        }

        private void RefreshArea()
        {
            _selection.Stroke = Brushes.White;
            _selection.StrokeThickness = 1.5;
            _selection.StrokeDashArray = new DoubleCollection { 4, 3 };
            _sizeText.Foreground = Brushes.White;
            var full = new RectangleGeometry(new Rect(0, 0, Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1)));
            if (_sel is not { } r || r.Width < 1 || r.Height < 1)
            {
                _dim.Data = full;
                _selection.Visibility = Visibility.Collapsed;
                _sizeLabel.Visibility = Visibility.Collapsed;
                _bar.Visibility = Visibility.Collapsed;
                foreach (var h in _handles.Values) h.Visibility = Visibility.Collapsed;
                _hint.Visibility = Visibility.Visible;
                PlaceHint();
                return;
            }

            _hint.Visibility = Visibility.Collapsed;
            _dim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(r));
            Canvas.SetLeft(_selection, r.X);
            Canvas.SetTop(_selection, r.Y);
            _selection.Width = r.Width;
            _selection.Height = r.Height;
            _selection.Visibility = Visibility.Visible;

            var px = ToPixels(r);
            _sizeText.Text = $"{px.W} × {px.H}";
            _sizeLabel.Visibility = Visibility.Visible;
            Canvas.SetLeft(_sizeLabel, r.X);
            Canvas.SetTop(_sizeLabel, r.Y > 30 ? r.Y - 28 : r.Y + 6);

            bool editing = _mode != Mode.Drawing;
            foreach (var (z, h) in _handles)
            {
                var c = z switch
                {
                    Zone.NW => r.TopLeft, Zone.N => new Point(r.X + r.Width / 2, r.Top), Zone.NE => r.TopRight,
                    Zone.E => new Point(r.Right, r.Y + r.Height / 2), Zone.SE => r.BottomRight,
                    Zone.S => new Point(r.X + r.Width / 2, r.Bottom), Zone.SW => r.BottomLeft,
                    _ => new Point(r.Left, r.Y + r.Height / 2),
                };
                Canvas.SetLeft(h, c.X - HandleSize / 2);
                Canvas.SetTop(h, c.Y - HandleSize / 2);
                h.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            }

            // pasek „● Nagraj  ✕” wyśrodkowany względem zaznaczenia: nad nim, a gdy brak miejsca – pod nim,
            // a gdy i tam brak – w środku przy górnej krawędzi. Zawsze w obszarze roboczym monitora; jedzie razem z zaznaczeniem.
            _bar.Visibility = _mode == Mode.Drawing ? Visibility.Collapsed : Visibility.Visible;
            if (_bar.Visibility == Visibility.Visible)
            {
                _bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var dpi = VisualTreeHelper.GetDpi(this);
                var work = new Rect(
                    new Point((_monitor.WorkLeft - _monitor.Left) / dpi.DpiScaleX, (_monitor.WorkTop - _monitor.Top) / dpi.DpiScaleY),
                    new Point((_monitor.WorkRight - _monitor.Left) / dpi.DpiScaleX, (_monitor.WorkBottom - _monitor.Top) / dpi.DpiScaleY));
                var pos = BarPosition(r, _bar.DesiredSize, work);
#if DEBUG
                if (!TestOldLayout)
#endif
                pos = OwnBars.Avoid(pos, _bar.DesiredSize, work, OthersLocal(), 8) ?? pos; // 2.2.2: np. pasek nagrywania samego dźwięku
                Canvas.SetLeft(_bar, pos.X);
                Canvas.SetTop(_bar, pos.Y);
                // napis z rozmiarem nie może chować się pod paskiem
                var bar = new Rect(pos, _bar.DesiredSize);
                var label = new Rect(r.X, r.Y > 30 ? r.Y - 28 : r.Y + 6, 110, 24);
                if (bar.IntersectsWith(label))
                {
                    label.Y = r.Y + 6; // do środka zaznaczenia
                    if (bar.IntersectsWith(label)) label.Y = bar.Bottom + 4;
                    Canvas.SetTop(_sizeLabel, label.Y);
                }
            }
        }

        /// <summary>Pozycja paska (lewy górny róg) – wspólna z paskiem nagrywania (<see cref="RecordingToolbar"/>).</summary>
        internal static Point BarPosition(Rect sel, Size bar, Rect work, double gap = 12)
        {
            double x = sel.X + (sel.Width - bar.Width) / 2;
            x = Math.Clamp(x, work.Left + 8, Math.Max(work.Left + 8, work.Right - 8 - bar.Width));
            double y;
            if (sel.Top - gap - bar.Height >= work.Top + 4) y = sel.Top - gap - bar.Height;            // nad zaznaczeniem
            else if (sel.Bottom + gap + bar.Height <= work.Bottom - 4) y = sel.Bottom + gap;         // pod nim
            else y = Math.Max(work.Top + 4, sel.Top) + gap;                                          // w środku przy górnej krawędzi
            y = Math.Clamp(y, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - 4 - bar.Height));
            return new Point(Math.Round(x), Math.Round(y));
        }

        private (int X, int Y, int W, int H) ToPixels(Rect r)
        {
            if (r.IsEmpty) return (0, 0, 0, 0);
            var dpi = VisualTreeHelper.GetDpi(this);
            int x = (int)Math.Round(r.X * dpi.DpiScaleX);
            int y = (int)Math.Round(r.Y * dpi.DpiScaleY);
            int w = (int)Math.Round(r.Width * dpi.DpiScaleX);
            int h = (int)Math.Round(r.Height * dpi.DpiScaleY);
            x = Math.Clamp(x, 0, _monitor.Width);
            y = Math.Clamp(y, 0, _monitor.Height);
            w = Math.Min(w, _monitor.Width - x);
            h = Math.Min(h, _monitor.Height - y);
            // wymiary parzyste – wymagane przez yuv420p
            return (x, y, w & ~1, h & ~1);
        }
    }

    /// <summary>
    /// Przełącznik na pasku „Nagraj”: wł. = tło #5865F2 + biała ikona, wył. = ciemne tło + szara ikona z ukośną kreską.
    /// Własny szablon i jawne kolory (styl TextBlock z App.xaml nie nadpisuje koloru ikony); przejście koloru 120 ms.
    /// </summary>
    internal sealed class BarToggle : Button
    {
        private static readonly Color OnBg = Color.FromRgb(0x58, 0x65, 0xF2);
        private static readonly Color OffBg = Color.FromRgb(0x2A, 0x2B, 0x33);
        private static readonly Color OnFg = Colors.White;
        private static readonly Color OffFg = Color.FromRgb(0x7A, 0x7C, 0x88);

        private readonly SolidColorBrush _bg = new(OffBg);
        private readonly SolidColorBrush _fg = new(OffFg);
        private readonly TextBlock _glyph;
        private readonly Line _slash;
        public bool IsOn { get; private set; }
        /// <summary>false = bez ukośnej kreski w stanie wył. (np. narzędzia rysowania – to wybór, nie wyłączenie).</summary>
        public bool ShowSlash { get; set; } = true;

        public BarToggle()
        {
            Width = 34; Height = 32;
            Focusable = false;
            Cursor = Cursors.Hand;
            _glyph = new TextBlock
            {
                FontFamily = (FontFamily)Application.Current.Resources["IconFont"], FontSize = 15,
                Foreground = _fg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            _slash = new Line
            {
                X1 = 0, Y1 = 0, X2 = 18, Y2 = 18, Stroke = _fg, StrokeThickness = 2, StrokeEndLineCap = PenLineCap.Round, StrokeStartLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            var grid = new Grid { Width = 32 };
            grid.Children.Add(_glyph);
            grid.Children.Add(_slash);
            _labelText = new TextBlock
            {
                Foreground = _fg, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(grid);
            row.Children.Add(_labelText);
            var border = new Border { Background = _bg, CornerRadius = new CornerRadius(7), Child = row };

            // szablon bez ContentPresentera-tekstu: cała zawartość to nasza ramka
            var tpl = new ControlTemplate(typeof(Button));
            tpl.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
            Template = tpl;
            Content = border;
            MouseEnter += (_, _) => border.Opacity = 0.88;
            MouseLeave += (_, _) => border.Opacity = 1;
        }

        private readonly TextBlock _labelText;

        /// <summary>Podpis obok ikony (np. „Pędzel”) – przycisk robi się szerszy.</summary>
        public string? Label
        {
            get => _labelText.Text;
            set
            {
                _labelText.Text = value ?? "";
                _labelText.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
                Width = string.IsNullOrEmpty(value) ? 34 : double.NaN;
            }
        }

        public void Set(string glyph, bool on, string tooltip)
        {
            _glyph.Text = glyph;
            ToolTip = tooltip;
            _slash.Visibility = on || !ShowSlash ? Visibility.Collapsed : Visibility.Visible;
            var d = TimeSpan.FromMilliseconds(IsOn == on && _glyph.Text.Length > 0 && IsLoaded ? 0 : 120);
            IsOn = on;
            _bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(on ? OnBg : OffBg, d));
            _fg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(on ? OnFg : OffFg, d));
        }
    }
}