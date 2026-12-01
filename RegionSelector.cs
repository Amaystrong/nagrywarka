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
/// </summary>
public static class RegionSelector
{
    private static AppSettings? _settings;
    private static Action? _audioChanged;

    /// <param name="settings">Ustawienia TEGO nagrania (kopia domyślnych) – przełączniki na pasku „Nagraj” zmieniają tylko ją.</param>
    /// <param name="audioChanged">Wywoływane po przełączeniu dźwięku (np. odświeżenie okna głównego).</param>
    public static Task<CaptureRegion?> SelectAsync(AppSettings? settings = null, Action? audioChanged = null)
    {
        _settings = settings;
        _audioChanged = audioChanged;
        var tcs = new TaskCompletionSource<CaptureRegion?>();
        var windows = new List<OverlayWindow>();
        _active = windows;

        KeyGrabber? keys = null;
        void Finish(CaptureRegion? region)
        {
            keys?.Dispose();
            keys = null;
            foreach (var w in windows) w.Close();
            windows.Clear();
            tcs.TrySetResult(region);
        }

        void SelectionStarted(OverlayWindow owner)
        {
            foreach (var w in windows) if (w != owner) w.ClearSelection();
        }

        // Gra „trzyma” mysz (ukryty / ograniczony kursor, np. Minecraft)? Wtedy nakładka bez fokusu nie dostanie
        // przeciągania – musi się aktywować i przejąć mysz (gra na chwilę traci fokus). W innym wypadku – bez fokusu.
        bool grab = FocusGuard.GameHoldsMouse(out var why);
        LastGrabReason = grab ? why : null;
        foreach (var monitor in MonitorInfo.GetAll())
        {
            var w = new OverlayWindow(monitor, Finish, SelectionStarted, activatable: grab);
            windows.Add(w);
            w.Show();
        }
        if (grab)
        {
            FocusGuard.ReleaseCursorClip();
            var target = windows.FirstOrDefault(w => w.ContainsCursorMonitor()) ?? windows.First();
            FocusGuard.ForceForeground(new WindowInteropHelper(target).Handle);
            target.Activate();
            FocusGuard.ReleaseCursorClip();
        }
        // Nakładki nie zabierają fokusu (gra pod spodem zostaje aktywna) – klawisze obsługuje tymczasowy hak,
        // który „połyka” tylko Enter / Esc / S / M.
        keys = new KeyGrabber(new Dictionary<int, Action>
        {
            [0x1B] = () => windows.FirstOrDefault()?.CancelFromKeyboard(),
            [0x0D] = () => windows.FirstOrDefault(w => w.HasSelection)?.ConfirmFromKeyboard(),
            [0x53] = () => ToggleAudio(microphone: false),
            [0x4D] = () => ToggleAudio(microphone: true),
        });
        return tcs.Task;
    }

    private static List<OverlayWindow>? _active;

    /// <summary>Dlaczego ostatnio przejęto mysz (null = zaznaczanie bez zabierania fokusu).</summary>
    public static string? LastGrabReason { get; private set; }

    /// <summary>Do testów: ustawia zaznaczenie (DIP) na pierwszym monitorze, jakby użytkownik je narysował.</summary>
    internal static void TestSetSelection(Rect r) => _active?.FirstOrDefault()?.TestSetSelection(r);
    internal static void TestCancel() => _active?.FirstOrDefault()?.TestCancel();
    internal static string TestState() => string.Join("; ", (_active ?? new()).Select(w => $"edycja={w.TestIsEditing} zazn={w.TestSelection}"));
    internal static void TestConfirmActive() => _active?.FirstOrDefault(w => w.HasSelection)?.ConfirmFromKeyboard();
    internal static string TestToggleAll() => _active?.FirstOrDefault()?.TestToggleAll() ?? "brak okna";

    private static void ToggleAudio(bool microphone) =>
        Toggle(s => { if (microphone) s.RecordMicrophone = !s.RecordMicrophone; else s.RecordSystemAudio = !s.RecordSystemAudio; });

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

    private sealed class OverlayWindow : Window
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

        public OverlayWindow(MonitorInfo monitor, Action<CaptureRegion?> finish, Action<OverlayWindow> selectionStarted, bool activatable = false)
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
            if (!activatable) FocusGuard.NoActivate(this); // nie zabieramy fokusu grze / programowi pod spodem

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
            _hint = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 0x1E, 0x1F, 0x25)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x33)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 9, 16, 9),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 24, 0, 0),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Foreground = Brushes.White,
                    FontSize = 14,
                    Text = "Przeciągnij, aby zaznaczyć obszar  ·  kliknij = cały ekran  ·  Enter = nagraj  ·  Esc = anuluj",
                },
            };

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
                else if (e.Key == Key.Enter && _sel != null) { Confirm(); e.Handled = true; }
                else if (e.Key == Key.S) { ToggleAudio(microphone: false); e.Handled = true; }
                else if (e.Key == Key.M) { ToggleAudio(microphone: true); e.Handled = true; }
            };
        }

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
            _sysAudioBtn?.Set("", _settings.RecordSystemAudio, $"Dźwięk systemowy: {(_settings.RecordSystemAudio ? "wł." : "wył.")}{suffix}  ·  S");
            _micBtn?.Set("", _settings.RecordMicrophone, $"Mikrofon: {(_settings.RecordMicrophone ? "wł." : "wył.")}{suffix}  ·  M");
            _cursorBtn?.Set("", _settings.EffectCursor, $"Podświetlenie kursora: {(_settings.EffectCursor ? "wł." : "wył.")}{suffix}");
            _clicksBtn?.Set("", _settings.EffectClicks, $"Efekt kliknięć: {(_settings.EffectClicks ? "wł." : "wył.")}{suffix}");
            _keysBtn?.Set("", _settings.EffectKeys, $"Pokazuj klawisze: {(_settings.EffectKeys ? "wł." : "wył.")}{suffix}");
        }

        /// <summary>Do testów: stany przycisków na pasku (kolejność: dźwięk, mikrofon, kursor, kliknięcia, klawisze).</summary>
        internal BarToggle?[] TestToggles => new[] { _sysAudioBtn, _micBtn, _cursorBtn, _clicksBtn, _keysBtn };
        private void PlaceOnMonitor()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height,
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        }

        internal void TestSetSelection(Rect r) { _sel = r; _mode = Mode.Editing; Refresh(); }
        internal void TestCancel() => Cancel();
        internal bool HasSelection => _sel != null && !_done;
        internal bool ContainsCursorMonitor()
        {
            var p = System.Windows.Forms.Cursor.Position;
            return p.X >= _monitor.Left && p.X < _monitor.Right && p.Y >= _monitor.Top && p.Y < _monitor.Bottom;
        }
        internal bool TestIsEditing => _sel != null && _mode == Mode.Editing;
        internal Rect? TestSelection => _sel;
        internal void ConfirmFromKeyboard() => Confirm();
        internal void CancelFromKeyboard() => Cancel();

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
            if (_done || _mode == Mode.Idle || _mode == Mode.Editing) return;
            ReleaseMouseCapture();
            var mode = _mode;
            _mode = Mode.Editing;

            if (mode == Mode.Drawing)
            {
                var px = ToPixels(_sel ?? Rect.Empty);
                if (px.W < 8 && px.H < 8)
                {
                    // samo kliknięcie – zaznacz cały monitor, ale NIE startuj od razu (jest pasek „Nagraj”);
                    // natychmiastowy pełny ekran to Ctrl+Shift+F
                    _sel = new Rect(0, 0, ActualWidth, ActualHeight);
                    Refresh();
                    Cursor = CursorFor(HitZone(e.GetPosition(this)));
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
            if (z is Zone.W or Zone.NW or Zone.SW) l = Math.Clamp(l + dx, 0, rr - min);
            if (z is Zone.E or Zone.NE or Zone.SE) rr = Math.Clamp(rr + dx, l + min, ActualWidth);
            if (z is Zone.N or Zone.NW or Zone.NE) t = Math.Clamp(t + dy, 0, b - min);
            if (z is Zone.S or Zone.SW or Zone.SE) b = Math.Clamp(b + dy, t + min, ActualHeight);
            return new Rect(new Point(l, t), new Point(rr, b));
        }

        // ---------- rysowanie ----------

        private void Refresh()
        {
            var full = new RectangleGeometry(new Rect(0, 0, Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1)));
            if (_sel is not { } r || r.Width < 1 || r.Height < 1)
            {
                _dim.Data = full;
                _selection.Visibility = Visibility.Collapsed;
                _sizeLabel.Visibility = Visibility.Collapsed;
                _bar.Visibility = Visibility.Collapsed;
                foreach (var h in _handles.Values) h.Visibility = Visibility.Collapsed;
                _hint.Visibility = Visibility.Visible;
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

            // pasek „● Nagraj  ✕” zawsze u góry, na środku obszaru roboczego monitora (jak w Narzędziu Wycinanie);
            // nie rusza się przy zmianie zaznaczenia. W tym samym miejscu pojawia się potem pasek nagrywania.
            _bar.Visibility = _mode == Mode.Drawing ? Visibility.Collapsed : Visibility.Visible;
            if (_bar.Visibility == Visibility.Visible)
            {
                _bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var dpi = VisualTreeHelper.GetDpi(this);
                double workLeft = (_monitor.WorkLeft - _monitor.Left) / dpi.DpiScaleX;
                double workRight = (_monitor.WorkRight - _monitor.Left) / dpi.DpiScaleX;
                double workTop = (_monitor.WorkTop - _monitor.Top) / dpi.DpiScaleY;
                Canvas.SetLeft(_bar, Math.Round((workLeft + workRight - _bar.DesiredSize.Width) / 2));
                Canvas.SetTop(_bar, Math.Round(workTop + 16));
            }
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
            var grid = new Grid();
            grid.Children.Add(_glyph);
            grid.Children.Add(_slash);
            var border = new Border { Background = _bg, CornerRadius = new CornerRadius(7), Child = grid };

            // szablon bez ContentPresentera-tekstu: cała zawartość to nasza ramka
            var tpl = new ControlTemplate(typeof(Button));
            tpl.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
            Template = tpl;
            Content = border;
            MouseEnter += (_, _) => border.Opacity = 0.88;
            MouseLeave += (_, _) => border.Opacity = 1;
        }

        public void Set(string glyph, bool on, string tooltip)
        {
            _glyph.Text = glyph;
            ToolTip = tooltip;
            _slash.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            var d = TimeSpan.FromMilliseconds(IsOn == on && _glyph.Text.Length > 0 && IsLoaded ? 0 : 120);
            IsOn = on;
            _bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(on ? OnBg : OffBg, d));
            _fg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(on ? OnFg : OffFg, d));
        }
    }
}