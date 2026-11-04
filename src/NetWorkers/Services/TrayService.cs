using System.Drawing;
using System.IO;
using System.Windows.Forms;
using NetWorkers.Core;

namespace NetWorkers.Services;

/// <summary>Bildirim alanı (sistem tepsisi) simgesi. Uygulama kapatıldığında burada çalışmaya devam eder.</summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Icon _normal;
    private readonly ToolStripMenuItem _statusItem;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/networkers.ico"))!.Stream;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        ms.Position = 0;
        _normal = new Icon(ms, SystemInformation.SmallIconSize);

        var menu = new ContextMenuStrip { ShowImageMargin = false };
        _statusItem = new ToolStripMenuItem(AppPaths.AppName) { Enabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Aç", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("Çıkış", null, (_, _) => ExitRequested?.Invoke());

        _icon = new NotifyIcon
        {
            Icon = _normal,
            Text = AppPaths.AppName,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OpenRequested?.Invoke();
        };
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();
    }

    public void SetStatus(string? status)
    {
        var text = status != null ? $"{AppPaths.AppName} – {status}" : AppPaths.AppName;
        _icon.Text = text.Length > 63 ? text[..63] : text;
        _statusItem.Text = status ?? AppPaths.AppName;
    }

    public void ShowBalloon(string title, string text)
    {
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = string.IsNullOrEmpty(text) ? " " : text;
        _icon.ShowBalloonTip(4000);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _normal.Dispose();
    }
}
