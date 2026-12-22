using Forms = System.Windows.Forms;

namespace Nagrywarka;

/// <summary>Ikona w zasobniku (obok zegara) – program działa w tle, skrót działa przy zamkniętym oknie.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _recordItem;

    /// <summary>Aktualny skrót nagrywania w menu i podpowiedzi ikony.</summary>
    public void SetHotkey(string label)
    {
        _recordItem.Text = $"Nowe nagranie ({label})";
        _hotkey = label;
        UpdateTip();
    }

    private string _hotkey = "Ctrl+Shift+R";
    private string? _replay;
    private readonly Forms.ToolStripMenuItem _replayItem;

    /// <summary>Powtórka aktywna (np. „Ctrl+Win+R (30 s)”) albo null = wyłączona.</summary>
    public void SetReplay(string? label)
    {
        _replay = label;
        _replayItem.Visible = label != null;
        if (label != null) _replayItem.Text = $"Zapisz powtórkę – {label}";
        UpdateTip();
    }

    // 1.8.1: sam dźwięk
    private readonly Forms.ToolStripMenuItem _soundItem, _soundReplayItem;
    private string? _soundReplay;
    private bool _soundRecording;

    /// <summary>Trwa nagrywanie dźwięku → pozycja zmienia się na „Zatrzymaj”.</summary>
    public void SetSoundRecording(bool on)
    {
        _soundRecording = on;
        _soundItem.Text = on ? "Zatrzymaj nagrywanie dźwięku (zapisz MP3)" : "Nagraj dźwięk";
        UpdateTip();
    }

    /// <summary>Powtórka dźwięku aktywna (np. „Ctrl+Win+A (1 min)”) albo null.</summary>
    public void SetSoundReplay(string? label)
    {
        _soundReplay = label;
        _soundReplayItem.Visible = label != null;
        if (label != null) _soundReplayItem.Text = $"Zapisz powtórkę dźwięku – {label}";
        UpdateTip();
    }

    private void UpdateTip()
    {
        var tip = $"Nagrywarka – {_hotkey}" + (_replay != null ? $"\nPowtórka aktywna: {_replay}" : "")
            + (_soundReplay != null ? $"\nPowtórka dźwięku: {_soundReplay}" : "") + (_soundRecording ? "\nNagrywam dźwięk…" : "");
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    private Forms.ToolStripMenuItem? _recentItem;

    /// <summary>Pozycja „Ostatnie nagranie” widoczna, gdy jest jakiś gotowy plik.</summary>
    public void SetRecentAvailable(bool any)
    {
        if (_recentItem != null) _recentItem.Visible = any;
    }

    public TrayIcon(Action onOpen, Action onRecord, Action onCheckUpdates, Action onExit, Action? onReplay = null,
        Action? onRecentCopy = null, Action? onRecentShow = null, Action? onRecentSave = null, Action? onSound = null, Action? onSoundReplay = null)
    {
        System.Drawing.Icon icon;
        try
        {
            // ikona z zasobów (.ico z wieloma rozmiarami) – rozmiar wg DPI zasobnika
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/nagrywarka.ico"));
            using var stream = res?.Stream;
            icon = stream != null
                ? new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize)
                : System.Drawing.SystemIcons.Application;
        }
        catch { icon = System.Drawing.SystemIcons.Application; }

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new Forms.ToolStripProfessionalRenderer(new DarkMenuColors()) { RoundedEdges = false },
            BackColor = System.Drawing.Color.FromArgb(0x23, 0x24, 0x2B),
            ForeColor = System.Drawing.Color.FromArgb(0xE8, 0xE9, 0xED),
            ShowImageMargin = false,
        };
        _recordItem = (Forms.ToolStripMenuItem)menu.Items.Add("Nowe nagranie (Ctrl+Shift+R)", null, (_, _) => onRecord());
        _replayItem = (Forms.ToolStripMenuItem)menu.Items.Add("Zapisz powtórkę", null, (_, _) => onReplay?.Invoke());
        _replayItem.Visible = false;
        _soundItem = (Forms.ToolStripMenuItem)menu.Items.Add("Nagraj dźwięk", null, (_, _) => onSound?.Invoke());
        _soundReplayItem = (Forms.ToolStripMenuItem)menu.Items.Add("Zapisz powtórkę dźwięku", null, (_, _) => onSoundReplay?.Invoke());
        _soundReplayItem.Visible = false;
        if (onRecentCopy != null)
        {
            _recentItem = new Forms.ToolStripMenuItem("Ostatnie nagranie");
            _recentItem.DropDownItems.Add("Kopiuj do schowka", null, (_, _) => onRecentCopy());
            _recentItem.DropDownItems.Add("Pokaż w folderze", null, (_, _) => onRecentShow?.Invoke());
            _recentItem.DropDownItems.Add("Zapisz jako…", null, (_, _) => onRecentSave?.Invoke());
            _recentItem.DropDown.Renderer = menu.Renderer;
            _recentItem.DropDown.BackColor = menu.BackColor;
            _recentItem.DropDown.ForeColor = menu.ForeColor;
            ((Forms.ToolStripDropDownMenu)_recentItem.DropDown).ShowImageMargin = false;
            _recentItem.Visible = false;
            menu.Items.Add(_recentItem);
        }
        menu.Items.Add("Otwórz Nagrywarkę", null, (_, _) => onOpen());
        menu.Items.Add("Sprawdź aktualizacje", null, (_, _) => onCheckUpdates());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Zakończ", null, (_, _) => onExit());

        _icon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "Nagrywarka – Ctrl+Shift+R",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) onOpen();
        };
    }

    public void ShowBalloon(string text) =>
        _icon.ShowBalloonTip(5000, "Nagrywarka działa w tle", text, Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        var ic = _icon.Icon;
        _icon.Dispose();
        if (ic != null && !ReferenceEquals(ic, System.Drawing.SystemIcons.Application)) ic.Dispose();
    }
}

/// <summary>Ciemne kolory menu ikony w zasobniku (jak reszta programu).</summary>
internal sealed class DarkMenuColors : Forms.ProfessionalColorTable
{
    private static readonly System.Drawing.Color Bg = System.Drawing.Color.FromArgb(0x23, 0x24, 0x2B);
    private static readonly System.Drawing.Color Hover = System.Drawing.Color.FromArgb(0x33, 0x35, 0x4A);
    private static readonly System.Drawing.Color Line = System.Drawing.Color.FromArgb(0x2A, 0x2B, 0x33);
    public override System.Drawing.Color ToolStripDropDownBackground => Bg;
    public override System.Drawing.Color MenuBorder => Line;
    public override System.Drawing.Color MenuItemBorder => Hover;
    public override System.Drawing.Color MenuItemSelected => Hover;
    public override System.Drawing.Color MenuItemSelectedGradientBegin => Hover;
    public override System.Drawing.Color MenuItemSelectedGradientEnd => Hover;
    public override System.Drawing.Color SeparatorDark => Line;
    public override System.Drawing.Color SeparatorLight => Line;
    public override System.Drawing.Color ImageMarginGradientBegin => Bg;
    public override System.Drawing.Color ImageMarginGradientMiddle => Bg;
    public override System.Drawing.Color ImageMarginGradientEnd => Bg;
}