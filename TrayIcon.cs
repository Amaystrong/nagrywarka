using Forms = System.Windows.Forms;

namespace Nagrywarka;

/// <summary>Ikona w zasobniku (obok zegara) – program działa w tle, skrót działa przy zamkniętym oknie.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;

    public TrayIcon(Action onOpen, Action onRecord, Action onCheckUpdates, Action onExit)
    {
        System.Drawing.Icon icon;
        try
        {
            icon = (Environment.ProcessPath is { } p ? System.Drawing.Icon.ExtractAssociatedIcon(p) : null)
                   ?? System.Drawing.SystemIcons.Application;
        }
        catch { icon = System.Drawing.SystemIcons.Application; }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Nowe nagranie (Ctrl+Shift+R)", null, (_, _) => onRecord());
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
