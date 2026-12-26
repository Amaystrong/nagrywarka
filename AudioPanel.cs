using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Nagrywarka;

/// <summary>
/// 2.2.0: na pasku nagrywania (obraz i sam dźwięk): mały wskaźnik poziomu przy każdym źródle dźwięku i przełącznik
/// „Nagrywaj bez odsłuchu” (gdy dźwięk komputera to jedna aplikacja). Pasek nie trafia do nagrania. Odświeżany z zegara paska.
/// </summary>
public sealed class AudioPanel : StackPanel, IDisposable
{
    private sealed class Item
    {
        public AudioRecorder? Rec;
        public required string Label;
        public required TextBlock Icon, State;
        public required Rectangle Bar;
        public string LastState = "";
    }

    private static readonly Brush White = Brushes.White, Grey = new SolidColorBrush(Color.FromRgb(0x8A, 0x8D, 0x96)),
        Red = new SolidColorBrush(Color.FromRgb(0xFF, 0x4B, 0x55)), Green = new SolidColorBrush(Color.FromRgb(0x3B, 0xD1, 0x6F)),
        Accent = new SolidColorBrush(Color.FromRgb(0x6F, 0xA8, 0xFF));
    private const double BarH = 16;

    private readonly List<Item> _items = new();
    private readonly AudioRecorder? _appRec;
    private readonly string? _app;
    private readonly bool _replayHearsAll;
    private readonly Button? _quietBtn;
    private AppSilencer? _silencer;
    private bool _quiet;

    /// <summary>Tekst pod paskiem (null = schowany): stan „bez odsłuchu”, zmiana głośności przez użytkownika.</summary>
    public event Action<string?>? Note;
    public bool Quiet => _quiet;

    /// <param name="recs">nagrywane źródła</param>
    /// <param name="systemOff">dźwięk komputera wyłączony – przekreślony głośnik</param>
    /// <param name="replayHearsAll">powtórka nagrywa w tle cały komputer (nie usłyszy ściszonej aplikacji)</param>
    public AudioPanel(IReadOnlyList<AudioRecorder> recs, bool systemOff, bool replayHearsAll)
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(0, 0, 6, 0);
        _replayHearsAll = replayHearsAll;
        var sys = recs.FirstOrDefault(r => r.Kind != AudioTracks.Mic);
        if (sys != null) Add(sys, sys.App != null ? "\uE767" : "\uE7F4", sys.App != null ? $"Dźwięk aplikacji {sys.App}" : "Dźwięk komputera");
        else if (systemOff) Add(null, "\uE74F", "Dźwięk komputera wyłączony");
        foreach (var mic in recs.Where(r => r.Kind == AudioTracks.Mic)) Add(mic, "\uE720", "Mikrofon");

        if (sys != null)
        {
            _quietBtn = RecordingToolbar.MakeButton("\uE7F6", null, Color.FromRgb(0x2A, 0x2B, 0x33));
            if (sys.App is { } app && AppSilencer.Supported)
            {
                _appRec = sys; _app = app;
                _quietBtn.Click += (_, _) => SetQuiet(!_quiet);
            }
            else
            {
                _quietBtn.IsEnabled = false;
                _quietBtn.Opacity = 0.45;
            }
            ShowQuiet();
            Children.Add(_quietBtn);
        }
        Update();
    }

    private void Add(AudioRecorder? rec, string glyph, string label)
    {
        var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["IconFont"], FontSize = 14, Foreground = rec == null ? Grey : White, VerticalAlignment = VerticalAlignment.Center };
        var bar = new Rectangle { Width = 4, Height = 0, Fill = Green, VerticalAlignment = VerticalAlignment.Bottom };
        var track = new Border { Width = 4, Height = BarH, Background = new SolidColorBrush(Color.FromRgb(0x3A, 0x3B, 0x44)), CornerRadius = new CornerRadius(1), Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = bar, Visibility = rec == null ? Visibility.Collapsed : Visibility.Visible };
        var state = new TextBlock { FontSize = 11.5, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var box = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 4, 0), Background = Brushes.Transparent, ToolTip = label };
        box.Children.Add(icon); box.Children.Add(track); box.Children.Add(state);
        Children.Add(box);
        _items.Add(new Item { Rec = rec, Label = label, Icon = icon, State = state, Bar = bar });
    }

    /// <summary>Co ~200 ms z zegara paska.</summary>
    public void Update()
    {
        foreach (var it in _items)
        {
            if (it.Rec == null) continue;
            var (db, st, why) = it.Rec.Meter.Read();
            string key = st + (why ?? "");
            it.Bar.Height = st == AudioMeter.State.Playing ? Math.Clamp((db - AudioMeter.SilentDb) / -AudioMeter.SilentDb, 0.08, 1) * BarH : 0;
            if (key == it.LastState) continue;
            it.LastState = key;
            switch (st)
            {
                case AudioMeter.State.Playing:
                    it.Icon.Foreground = White; it.State.Visibility = Visibility.Collapsed;
                    ((FrameworkElement)it.Icon.Parent).ToolTip = it.Label + ": nagrywa się";
                    break;
                case AudioMeter.State.Silent:
                    it.Icon.Foreground = Grey; it.State.Text = "cisza"; it.State.Foreground = Grey; it.State.Visibility = Visibility.Visible;
                    ((FrameworkElement)it.Icon.Parent).ToolTip = it.Label + ": nagrywa się, ale teraz jest cisza";
                    break;
                default:
                    it.Icon.Foreground = Red; it.State.Text = "nie nagrywa"; it.State.Foreground = Red; it.State.Visibility = Visibility.Visible;
                    ((FrameworkElement)it.Icon.Parent).ToolTip = $"{it.Label}: nie nagrywa się ({why})";
                    Log.Write($"wskaźnik dźwięku: {it.Label} – nie nagrywa ({why})");
                    break;
            }
        }
    }

    private void SetQuiet(bool on)
    {
        if (_appRec == null || _app == null || on == _quiet) return;
        if (on)
        {
            int root = AppAudio.FindRootProcess(_app) ?? 0;
            var exe = Environment.ProcessPath;
            _silencer = new AppSilencer(root, _app, AppSilencer.DefaultMarkerPath,
                App.TestMode || exe == null ? null : $"\"{exe}\" --przywroc-powiadomienia");
            _silencer.UserTookOver += m => Dispatcher.BeginInvoke(() => TookOver(m));
            _appRec.Gain.SetTarget(1 / AppSilencer.Factor); // wzmocnienie rośnie dopiero, gdy ściszony dźwięk dotrze do nagrania
            _silencer.Start();
            _quiet = true;
            Log.Write(_silencer.LastAction);
        }
        else
        {
            _appRec.Gain.SetTarget(1); // najpierw w dół – nic nie wystrzeli
            _silencer?.Stop();
            Log.Write(_silencer?.LastAction ?? "");
            _silencer = null;
            _quiet = false;
        }
        ShowQuiet();
        Note?.Invoke(_quiet ? $"Bez odsłuchu: {_app} nagrywa się, ale prawie go nie słyszysz." + (_replayHearsAll ? " Powtórka w tym czasie go nie słyszy." : "") : null);
    }

    private void TookOver(string message)
    {
        _appRec?.Gain.SetTarget(1);
        Log.Write(_silencer?.LastAction ?? "");
        _silencer = null;
        _quiet = false;
        ShowQuiet();
        Note?.Invoke(message);
    }

    private void ShowQuiet()
    {
        if (_quietBtn == null) return;
        var panel = (StackPanel)_quietBtn.Content;
        ((TextBlock)panel.Children[0]).Foreground = _quiet ? Accent : White;
        if (panel.Children.Count == 1) panel.Children.Add(new TextBlock { Foreground = Accent, FontSize = 12.5, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var t = (TextBlock)panel.Children[1];
        t.Text = "bez odsłuchu";
        t.Visibility = _quiet ? Visibility.Visible : Visibility.Collapsed;
        _quietBtn.ToolTip = _appRec == null
            ? "Nagrywanie bez odsłuchu działa tylko, gdy nagrywasz dźwięk jednej aplikacji (nagrywanie okna albo aplikacja wybrana w „Skąd”). " +
              "Przy „Cały komputer” ściszyłoby wszystko, także grę."
            : _quiet
                ? $"Bez odsłuchu: dźwięk aplikacji {_app} nagrywa się w pełnej głośności, ale w głośnikach prawie go nie słychać. Kliknij, żeby znowu słyszeć."
                : $"Nagrywaj bez odsłuchu: {_app} nagrywa się, ale go nie słyszysz (np. gdy grasz). Po zakończeniu głośność wraca.";
    }

    internal bool TestToggleQuiet() { SetQuiet(!_quiet); return _quiet; }
    internal Button? TestQuietButton => _quietBtn;
    internal IEnumerable<(string Label, string State)> TestStates => _items.Select(i => (i.Label, i.State.Visibility == Visibility.Visible ? i.State.Text : i.Rec == null ? "wył." : "gra"));

    public void Dispose()
    {
        if (_quiet) SetQuiet(false);
        _silencer?.Dispose();
    }
}
