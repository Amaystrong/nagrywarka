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
        var tip = $"Nagrywarka – {label}";
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public TrayIcon(Action onOpen, Action onRecord, Action onCheckUpdates, Action onExit)
    {
        System.Drawing.Icon icon;
        try
        {
            // ikona z zasobów (.ico z wieloma rozmiarami) – rozmiar wg DPI zasobnika
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/nagrywarka.ico"));
            icon = res != null
                ? new System.Drawing.Icon(res.Stream, Forms.SystemInformation.SmallIconSize)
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
        _icon.Dispose();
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