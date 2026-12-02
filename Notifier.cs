using WF = System.Windows.Forms;

using static CurveScope.L10n;

namespace CurveScope;

/// <summary>
/// 通知領域のアイコンと Windows の通知。最小化したときは通知領域に入り、見守りを続ける。
/// </summary>
public sealed class Notifier : IDisposable
{
    readonly WF.NotifyIcon _icon;
    public event Action Open;
    public event Action Quit;
    WF.ToolStripMenuItem _open, _exit;
    /// <summary>The menu in the current language</summary>
    public void Relabel() { try { _open.Text = T("Open CurveScope"); _exit.Text = T("Exit CurveScope"); } catch { } }

    public Notifier()
    {
        System.Drawing.Icon ico = null;
        try
        {
            var s = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/CurveScope.ico"))?.Stream;
            if (s != null) ico = new System.Drawing.Icon(s);
        }
        catch { }
        _icon = new WF.NotifyIcon { Icon = ico ?? System.Drawing.SystemIcons.Application, Text = "CurveScope", Visible = true };
        var menu = new WF.ContextMenuStrip();
        _open = (WF.ToolStripMenuItem)menu.Items.Add(T("Open CurveScope"), null, (_, _) => Open?.Invoke());
        _exit = (WF.ToolStripMenuItem)menu.Items.Add(T("Exit CurveScope"), null, (_, _) => Quit?.Invoke());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => Open?.Invoke();
        _icon.BalloonTipClicked += (_, _) => Open?.Invoke();
    }

    public void Show(string title, string text, bool warning = false)
    {
        try { _icon.ShowBalloonTip(8000, title, text, warning ? WF.ToolTipIcon.Warning : WF.ToolTipIcon.Info); } catch { }
    }

    public void SetStatus(string text)
    {
        try { _icon.Text = text.Length > 63 ? text[..63] : text; } catch { }
    }

    public void Dispose()
    {
        try { _icon.Visible = false; _icon.Dispose(); } catch { }
    }
}
