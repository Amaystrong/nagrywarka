using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nagrywarka;

/// <summary>
/// Efekty do poradników, WIDOCZNE na nagraniu (okna nie są wykluczane z przechwytywania):
///  - podświetlenie kursora (kółko podążające za myszą),
///  - efekt kliknięć (rozchodzący się pierścień: lewy = niebieski, prawy = pomarańczowy, środkowy = zielony),
///  - pokazywanie klawiszy na dole nagrywanego obszaru (domyślnie tylko skróty z Ctrl/Alt/Win i klawisze specjalne).
/// Działa tylko w trakcie nagrywania; Dispose zdejmuje haki i zamyka okna. Niczego nie zapisuje na dysk.
/// </summary>
public sealed class RecordingEffects : IDisposable
{
    // ---------- WinAPI ----------
    private const int WH_MOUSE_LL = 14, WH_KEYBOARD_LL = 13;
    private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const uint SWP_NOZORDER = 0x0004;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dpiX, out uint dpiY);

    private readonly AppSettings _settings;
    private readonly CaptureRegion _region;
    private readonly HookProc _mouseProc, _keyProc; // trzymane w polach – inaczej GC zebrałby delegaty
    private IntPtr _mouseHook, _keyHook;
    private EffectWindow? _highlight;
    private KeyWindow? _keys;
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    private static bool Pressed(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
    private readonly HashSet<int> _held = new();
    private bool _disposed;

    public RecordingEffects(CaptureRegion region, AppSettings settings)
    {
        _region = region;
        _settings = settings;
        _mouseProc = MouseHook;
        _keyProc = KeyHook;
    }

    /// <summary>Do testów: bez haków i bez śledzenia prawdziwego kursora – tylko zdarzenia testowe (w wersji dla użytkownika zawsze false).</summary>
#if DEBUG
    internal static bool TestSynthetic;
#else
    private const bool TestSynthetic = false;
#endif

#if DEBUG
    /// <summary>Do testów: efekt kliknięcia i podpowiedź klawiszy bez prawdziwej myszy/klawiatury.</summary>
    internal void TestClick(int x, int y) => EffectWindow.Ripple(Color.FromRgb(0x58, 0x8B, 0xFF), x, y, Scale(x, y));
    internal void TestKeys(string text) => _keys?.ShowKeys(text);
    internal void TestMoveHighlight(int x, int y) => MoveHighlight(x, y, wake: true);
    internal bool HooksInstalled => _mouseHook != IntPtr.Zero || _keyHook != IntPtr.Zero;
#endif

    public static bool AnyEnabled(AppSettings s) => s.EffectCursor || s.EffectClicks || s.EffectKeys;

    public void Start()
    {
        var hmod = GetModuleHandle(null);
        if (_settings.EffectCursor)
        {
            _highlight = EffectWindow.Highlight(ParseColor(_settings.HighlightColor), Math.Clamp(_settings.HighlightOpacity, 10, 60) / 100.0);
            _highlight.Show();
            if (GetCursorPos(out var p)) { _lastX = p.X; _lastY = p.Y; MoveHighlight(p.X, p.Y, wake: false); } // na start niewidoczne
            _idle.Tick += (_, _) => { _idle.Stop(); _highlight?.FadeTo(0, 300); };
            // pozycja co klatkę renderowania (bez wygładzania) – z rzeczywistej pozycji kursora, nie z surowych ruchów myszy
            System.Windows.Media.CompositionTarget.Rendering += OnFrame;
        }
        if (_settings.EffectClicks && !TestSynthetic)
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hmod, 0);
        if (_settings.EffectKeys)
        {
            _keys = new KeyWindow(_region, _settings.KeyPosition);
            if (!TestSynthetic) _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, hmod, 0);
        }
    }

    // ---------- mysz ----------

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        // callback na wątku UI (tam założono hak) – tylko szybkie operacje
        if (code >= 0 && !_disposed)
        {
            int msg = wParam.ToInt32();
            if (_settings.EffectClicks && msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam); // tylko przy kliknięciu, nie przy każdym ruchu myszy
                var color = msg switch
                {
                    WM_RBUTTONDOWN => Color.FromRgb(0xFF, 0x8A, 0x1E),
                    WM_MBUTTONDOWN => Color.FromRgb(0x3B, 0xD1, 0x6F),
                    _ => Color.FromRgb(0x58, 0x8B, 0xFF),
                };
                int x = m.pt.X, y = m.pt.Y;
                Application.Current.Dispatcher.BeginInvoke(() => { if (!_disposed) EffectWindow.Ripple(color, x, y, Scale(x, y)); });
            }
        }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public POINT pt; }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);

    private int _lastX = int.MinValue, _lastY = int.MinValue;
    private bool _cursorHidden;

    /// <summary>
    /// Co klatkę: znacznik dokładnie tam, gdzie jest kursor. Gdy kursor jest ukryty (gra, np. Minecraft, chowa go
    /// i centruje mysz) – znacznika nie pokazujemy, bo nie ma czego podświetlać (efekty kliknięć działają dalej).
    /// </summary>
    private void OnFrame(object? sender, EventArgs e)
    {
        if (_disposed || _highlight == null || TestSynthetic) return;
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci)) return;
        if ((ci.flags & 1) == 0) // CURSOR_SHOWING nie ustawione = kursor ukryty
        {
            if (!_cursorHidden) { _cursorHidden = true; _idle.Stop(); _highlight.FadeTo(0, 120); }
            return;
        }
        _cursorHidden = false;
        if (ci.pt.X == _lastX && ci.pt.Y == _lastY) return;
        _lastX = ci.pt.X; _lastY = ci.pt.Y;
        MoveHighlight(ci.pt.X, ci.pt.Y, wake: true);
    }

    /// <summary>Podświetlenie widać tylko w ruchu: pojawia się (120 ms), a po ~0,6 s bezruchu znika (300 ms).</summary>
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromMilliseconds(600) };

    private void MoveHighlight(int x, int y, bool wake)
    {
        if (_highlight == null) return;
        int size = (int)Math.Round(Math.Clamp(_settings.HighlightSize, 16, 160) * Scale(x, y));
        _highlight.MoveTo(x - size / 2, y - size / 2, size);
        if (!wake) return;
        _highlight.FadeTo(1, 120);
        _idle.Stop();
        _idle.Start();
    }

    private IntPtr _lastMon;
    private double _lastScale = 1;

    /// <summary>Skala DPI monitora pod danym punktem (per-monitor).</summary>
    private double Scale(int x, int y)
    {
        var mon = MonitorFromPoint(new POINT { X = x, Y = y }, 2);
        if (mon != _lastMon)
        {
            _lastMon = mon;
            _lastScale = GetDpiForMonitor(mon, 0, out var dx, out _) == 0 ? dx / 96.0 : 1;
        }
        return _lastScale;
    }

    // ---------- klawiatura ----------

    private IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_disposed)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool up = msg is WM_KEYUP or WM_SYSKEYUP;
            int vk = (int)k.vkCode;
            switch (vk)
            {
                // modyfikatory: stan czytany w Describe() wprost z systemu (GetAsyncKeyState) – nie „zawiesza się”
                // po Win+L, Ctrl+Alt+Del czy oknie UAC, kiedy puszczenie klawisza nie dociera do haka
                case 0x10 or 0xA0 or 0xA1 or 0x11 or 0xA2 or 0xA3 or 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C: break;
                default:
                    if (up) _held.Remove(vk);
                    // przytrzymany klawisz (autopowtarzanie bez puszczenia) nie liczy się jako kolejne naciśnięcie
                    else if (down && _held.Add(vk))
                    {
                        var text = Describe(vk);
                        if (text != null) Application.Current.Dispatcher.BeginInvoke(() => { if (!_disposed) _keys?.ShowKeys(text); });
                    }
                    break;
            }
        }
        return CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    /// <summary>Tekst do pokazania albo null (prywatność: bez modyfikatora pokazujemy tylko klawisze specjalne).</summary>
    private string? Describe(int vk) => DescribeKey(vk, _settings);

    internal static string? DescribeKey(int vk, AppSettings _settings)
    {
        bool lctrl = Pressed(0xA2), rctrl = Pressed(0xA3), lalt = Pressed(0xA4), ralt = Pressed(0xA5);
        bool shift = Pressed(0xA0) || Pressed(0xA1), win = Pressed(0x5B) || Pressed(0x5C);
        // AltGr (prawy Alt w polskim układzie) = system dokleja sztuczny lewy Ctrl. AltGr + litera to zwykły znak (ą, ę, ś…),
        // a nie skrót – traktujemy go jak pisanie (prywatność: nie pokazujemy go bez „Pokazuj wszystkie klawisze”).
        bool altGr = ralt && lctrl && !rctrl && !lalt;
        bool _ctrl = (lctrl || rctrl) && !altGr, _alt = (lalt || ralt) && !altGr, _shift = shift, _win = win;
        // nasz skrót nagrywania (stop) nie pokazuje się na końcu nagrania
        uint mods = (uint)((_alt ? 1 : 0) | (_ctrl ? 2 : 0) | (_shift ? 4 : 0) | (_win ? 8 : 0));
        if (vk == _settings.HotkeyKey && mods == _settings.HotkeyModifiers) return null;
        if (vk == _settings.ReplayHotkeyKey && mods == _settings.ReplayHotkeyModifiers) return null;
        bool withModifier = _ctrl || _alt || _win;
        string? special = vk switch
        {
            0x0D => "Enter", 0x1B => "Esc", 0x09 => "Tab", 0x08 => "Backspace", 0x2E => "Delete", 0x2D => "Insert",
            0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓",
            0x24 => "Home", 0x23 => "End", 0x21 => "PgUp", 0x22 => "PgDn", 0x2C => "PrtSc",
            >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
            _ => null,
        };
        string? name = special ?? vk switch
        {
            0x20 => "Spacja",
            >= 0x30 and <= 0x39 => ((char)vk).ToString(),
            >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            >= 0x60 and <= 0x69 => "Num " + (vk - 0x60),
            0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/", 0xC0 => "`",
            0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
            _ => KeyInterop.KeyFromVirtualKey(vk) is var key && key != Key.None ? key.ToString() : null,
        };
        if (name == null) return null;
        if (!withModifier && special == null && !_settings.EffectShowAllKeys) return null;

        var parts = new List<string>();
        if (_ctrl) parts.Add("Ctrl");
        if (_alt) parts.Add("Alt");
        if (_win) parts.Add("Win");
        if (_shift && (withModifier || special != null || _settings.EffectShowAllKeys)) parts.Add("Shift");
        parts.Add(name);
        return string.Join(" + ", parts);
    }

    private static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Color.FromRgb(0xFF, 0xD4, 0x00); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        if (_keyHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyHook); _keyHook = IntPtr.Zero; }
        System.Windows.Media.CompositionTarget.Rendering -= OnFrame;
        _idle.Stop();
        _highlight?.Close();
        _keys?.Close();
    }

    // ================= okna efektów =================

    /// <summary>Małe przezroczyste okno „przezroczyste dla myszy”, zawsze na wierzchu, widoczne na nagraniu.</summary>
    private sealed class EffectWindow : Window
    {
        private EffectWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -10000; Top = -10000; Width = 10; Height = 10;
            SourceInitialized += (_, _) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(h, Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            };
        }

        /// <param name="opacity">Widoczność wypełnienia 0,1–0,6; cienka obwódka trochę mocniej.</param>
        public static EffectWindow Highlight(Color color, double opacity)
        {
            var w = new EffectWindow();
            byte fill = (byte)Math.Round(255 * opacity);
            byte ring = (byte)Math.Round(255 * Math.Min(1, opacity + 0.13));
            w.Content = new Ellipse
            {
                Fill = new SolidColorBrush(Color.FromArgb(fill, color.R, color.G, color.B)),
                Stroke = new SolidColorBrush(Color.FromArgb(ring, color.R, color.G, color.B)),
                StrokeThickness = 1,
                Opacity = 0,
            };
            return w;
        }

        private double _target = -1;

        /// <summary>Płynne pojawianie / znikanie (bez ponownego startu, gdy już zmierza do tej wartości).</summary>
        public void FadeTo(double value, int ms)
        {
            if (Content is not UIElement el || Math.Abs(_target - value) < 0.001) return;
            _target = value;
            el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(value, TimeSpan.FromMilliseconds(ms)));
        }

        /// <summary>Pozycja i rozmiar w pikselach fizycznych (zawartość rozciąga się do okna).</summary>
        public void MoveTo(int x, int y, int size)
        {
            var h = new WindowInteropHelper(this).Handle;
            if (h != IntPtr.Zero)
                Native.SetWindowPos(h, Native.HWND_TOPMOST, x, y, size, size, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        }

        /// <summary>Rozchodzący się, zanikający pierścień w miejscu kliknięcia (~350 ms).</summary>
        public static void Ripple(Color color, int x, int y, double scale)
        {
            var w = new EffectWindow();
            var ring = new Ellipse
            {
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.FromArgb(50, color.R, color.G, color.B)),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(0.25, 0.25),
            };
            w.Content = ring;
            int size = (int)Math.Round(64 * scale);
            w.Loaded += (_, _) =>
            {
                w.MoveTo(x - size / 2, y - size / 2, size);
                var dur = TimeSpan.FromMilliseconds(360);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var grow = new DoubleAnimation(0.25, 1, dur) { EasingFunction = ease };
                ((ScaleTransform)ring.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, grow);
                ((ScaleTransform)ring.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, grow);
                var fade = new DoubleAnimation(1, 0, dur) { EasingFunction = ease };
                fade.Completed += (_, _) => w.Close();
                ring.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            w.Show();
        }
    }

    /// <summary>
    /// Napisy z naciśniętymi klawiszami w nagrywanym obszarze (domyślnie ~18% wysokości nad dolną krawędzią).
    /// Ten sam skrót naciśnięty ponownie, gdy napis jeszcze widać → licznik „×2”, „×3”; inny skrót → nowy napis (maks. 3).
    /// Każdy napis znika po ~1,5 s.
    /// </summary>
    private sealed class KeyWindow : Window
    {
        private const int MaxPills = 3;
        private readonly CaptureRegion _region;
        private readonly string _position;
        private readonly StackPanel _stack = new();
        private sealed record Pill(Border Border, TextBlock Text, string Combo, DispatcherTimer Timer) { public int Count; }
        private readonly List<Pill> _pills = new();

        public KeyWindow(CaptureRegion region, string position)
        {
            _region = region;
            _position = position;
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
            MinWidth = 10; MinHeight = 10;
            Content = _stack;
            SourceInitialized += (_, _) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(h, Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            };
            SizeChanged += (_, _) => Place();
            Show();
        }

        public void ShowKeys(string combo)
        {
            var last = _pills.LastOrDefault();
            if (last != null && last.Combo == combo)
            {
                last.Count++;
                last.Text.Text = $"{combo}  ×{last.Count}";
                Restart(last);
                return;
            }
            if (_pills.Count >= MaxPills) Remove(_pills[0]);

            var text = new TextBlock { Text = combo, Foreground = Brushes.White, FontSize = 22, FontWeight = FontWeights.SemiBold };
            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(225, 0x16, 0x17, 0x1C)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(160, 0x58, 0x65, 0xF2)),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 8, 18, 9),
                Margin = new Thickness(0, 3, 0, 3),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = text,
            };
            var pill = new Pill(border, text, combo, new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) }) { Count = 1 };
            pill.Timer.Tick += (_, _) =>
            {
                pill.Timer.Stop();
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(300));
                fade.Completed += (_, _) => { if (pill.Border.Opacity < 0.05) Remove(pill); };
                pill.Border.BeginAnimation(OpacityProperty, fade);
            };
            _pills.Add(pill);
            _stack.Children.Add(border);
            Restart(pill);
            Place();
        }

        private static void Restart(Pill p)
        {
            p.Border.BeginAnimation(OpacityProperty, null);
            p.Border.Opacity = 1;
            p.Timer.Stop();
            p.Timer.Start();
        }

        private void Remove(Pill p)
        {
            p.Timer.Stop();
            _pills.Remove(p);
            _stack.Children.Remove(p.Border);
        }

        /// <summary>Pozycja w nagrywanym obszarze: „Dol” (wyżej nad dolną krawędzią), „Srodek” albo „Gora”.</summary>
        private void Place()
        {
            var h = new WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return;
            var dpi = VisualTreeHelper.GetDpi(this);
            int w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
            int hh = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
            int x = _region.X + (_region.Width - w) / 2;
            double s = dpi.DpiScaleY;
            var m = _region.Monitor;
            int y;
            switch (_position)
            {
                case "Gora": // ~8% wysokości od góry, min. 60 px
                    y = _region.Y + Math.Max((int)(_region.Height * 0.08), (int)Math.Round(60 * s));
                    break;
                case "Srodek":
                    y = _region.Y + (_region.Height - hh) / 2;
                    break;
                default:
                    if (_region.Bottom > m.WorkBottom && m.WorkBottom > _region.Y)
                        y = m.WorkBottom - hh - (int)Math.Round(16 * s); // obszar zachodzi na pasek zadań – tuż nad paskiem
                    else
                        y = _region.Bottom - hh - Math.Max((int)(_region.Height * 0.06), (int)Math.Round(70 * s)); // ~6%, min. 70 px
                    break;
            }
            y = Math.Clamp(y, _region.Y + 4, Math.Max(_region.Y + 4, _region.Bottom - hh - 4));
            Native.SetWindowPos(h, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        }
    }}
