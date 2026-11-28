using System.Windows;
using CastScreen.Localization;
using Forms = System.Windows.Forms;

namespace CastScreen.Core;

/// <summary>
/// 系统托盘图标：设置窗口在播放时被隐藏后，从这里重新打开（双击 / 单击图标，或右键菜单）。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _show;
    private readonly Forms.ToolStripMenuItem _exit;

    public TrayIcon(Action showSettings, Action exit)
    {
        var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        using var stream = res!.Stream;
        _show = new Forms.ToolStripMenuItem("", null, (_, _) => showSettings());
        _exit = new Forms.ToolStripMenuItem("", null, (_, _) => exit());
        _show.Font = new System.Drawing.Font(_show.Font, System.Drawing.FontStyle.Bold);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.AddRange([_show, new Forms.ToolStripSeparator(), _exit]);

        _icon = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize),
            Text = "CastScreen",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) showSettings(); };
        UpdateTexts();
        Loc.Changed += UpdateTexts;
    }

    private void UpdateTexts()
    {
        _show.Text = Loc.T("Tray.Show");
        _exit.Text = Loc.T("Tray.Exit");
    }

    public void Dispose()
    {
        Loc.Changed -= UpdateTexts;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
