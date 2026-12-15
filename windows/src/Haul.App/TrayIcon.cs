using System.Windows.Threading;
using Haul.Core;
using Haul.Core.App;
using Forms = System.Windows.Forms;

namespace Haul.App;

/// <summary>The icon next to the clock: live total speed, a menu, and Haul's notifications.</summary>
public sealed class TrayIcon : IDisposable
{
    readonly App _app;
    readonly Forms.NotifyIcon _icon;
    readonly DispatcherTimer _timer;
    readonly Forms.ToolStripMenuItem _dropItem;
    readonly Forms.ToolStripMenuItem _limiterToggle;
    readonly Forms.ToolStripMenuItem _limiterMenu;
    Action? _balloonClick;

    public TrayIcon(App app)
    {
        _app = app;
        System.Drawing.Icon icon;
        try
        {
            using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Haul.ico")).Stream;
            icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        catch (Exception) { icon = System.Drawing.SystemIcons.Application; }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Haul", null, (_, _) => app.ShowMain());
        menu.Items.Add("Add a link…", null, (_, _) => app.ShowAdd());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Pause all", null, (_, _) => app.Store.PauseAll());
        menu.Items.Add("Resume all", null, (_, _) => app.Store.ResumeAll());
        menu.Items.Add(new Forms.ToolStripSeparator());
        // IDM's "Speed limiter": a quick on/off plus presets for all downloads together.
        _limiterToggle = new Forms.ToolStripMenuItem("Speed limiter on", null, (_, _) => app.ToggleSpeedLimiter());
        menu.Items.Add(_limiterToggle);
        _limiterMenu = new Forms.ToolStripMenuItem("Speed limit");
        _limiterMenu.DropDownItems.Add("…");
        menu.Items.Add(_limiterMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        _dropItem = new Forms.ToolStripMenuItem("Show drop box", null, (_, _) => app.ToggleDropTarget());
        menu.Items.Add(_dropItem);
        menu.Items.Add("Settings…", null, (_, _) => app.ShowSettings());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit Haul", null, (_, _) => app.ExitHaul());
        menu.Opening += (_, _) =>
        {
            _dropItem.Checked = app.DropTargetVisible;
            var s = app.Settings.Current;
            _limiterToggle.Checked = s.TotalSpeedLimitKB > 0;
            _limiterToggle.Text = s.TotalSpeedLimitKB > 0
                ? $"Speed limiter on ({Format.Speed(s.TotalSpeedLimitKB * 1000.0)})"
                : $"Speed limiter on ({Format.Speed(s.LastTotalSpeedLimitKB * 1000.0)})";
            _limiterMenu.DropDownItems.Clear();
            foreach (var (label, kb, on) in app.SpeedLimiterChoices())
            {
                int value = kb;
                _limiterMenu.DropDownItems.Add(new Forms.ToolStripMenuItem(label, null, (_, _) => app.SetSpeedLimiter(value)) { Checked = on });
            }
        };
        menu.Items[0].Font = new System.Drawing.Font(menu.Items[0].Font, System.Drawing.FontStyle.Bold);

        _icon = new Forms.NotifyIcon { Icon = icon, Text = "Haul", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) app.ShowMain(); };
        _icon.BalloonTipClicked += (_, _) => { var a = _balloonClick; _balloonClick = null; a?.Invoke(); };
        _icon.BalloonTipClosed += (_, _) => _balloonClick = null;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => UpdateTooltip();
        _timer.Start();
    }

    void UpdateTooltip()
    {
        int running = _app.Store.RunningCount;
        double speed = _app.Store.TotalSpeed;
        int limit = _app.Settings.Current.TotalSpeedLimitKB;
        string text = (running == 0 ? "Haul — nothing downloading"
            : $"Haul — {Format.Speed(speed)}, {running} downloading") + (limit > 0 ? $" (limit {Format.Speed(limit * 1000.0)})" : "");
        _icon.Text = text.Length > 63 ? text[..63] : text; // Windows' limit
    }

    /// <summary>A Windows notification from the tray icon. <paramref name="onClick"/> runs if the user clicks it.</summary>
    public void Notify(string title, string text, bool error = false, Action? onClick = null)
    {
        _balloonClick = onClick;
        _icon.ShowBalloonTip(5000, title, string.IsNullOrWhiteSpace(text) ? " " : text,
            error ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    /// <summary>A link was copied: offer to download it.</summary>
    public void OfferLink(Uri url) =>
        Notify("Download this link?", $"{url.Host}{(url.AbsolutePath.Length > 1 ? url.AbsolutePath : "")}\nClick here to download it with Haul.",
            onClick: () => _app.ShowAdd(PendingAdd.From(url), bringToFront: true));

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }
}
