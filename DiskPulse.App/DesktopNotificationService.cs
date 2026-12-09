using DrawingIcon = System.Drawing.Icon;
using Forms = System.Windows.Forms;

namespace DiskPulse.App;

internal sealed class DesktopNotificationService : IDisposable
{
    private readonly System.Windows.Window _owner;
    private Forms.NotifyIcon? _notifyIcon;
    private DrawingIcon? _ownedIcon;

    public DesktopNotificationService(System.Windows.Window owner)
    {
        _owner = owner;
        try
        {
            var resource = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (resource is not null)
            {
                using var sourceIcon = new DrawingIcon(resource.Stream);
                _ownedIcon = (DrawingIcon)sourceIcon.Clone();
            }
            _notifyIcon = new Forms.NotifyIcon
            {
                Text = "DiskPulse",
                Icon = _ownedIcon ?? System.Drawing.SystemIcons.Application,
                Visible = true
            };
            _notifyIcon.BalloonTipClicked += NotificationClicked;
        }
        catch (Exception ex)
        {
            DiskPulse.Core.AppLog.Error("Notifications", "Desktop notifications are unavailable; completion messages will only appear in the title bar", ex);
            Dispose();
        }
    }

    public void Show(string title, string message) =>
        _notifyIcon?.ShowBalloonTip(5000, title, message, Forms.ToolTipIcon.None);

    private void NotificationClicked(object? sender, EventArgs e) => _owner.Dispatcher.BeginInvoke(() =>
    {
        if (_owner.WindowState == System.Windows.WindowState.Minimized)
            _owner.WindowState = System.Windows.WindowState.Normal;
        _owner.Show();
        _owner.Activate();
    });

    public void Dispose()
    {
        if (_notifyIcon is not null)
        {
            _notifyIcon.BalloonTipClicked -= NotificationClicked;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }
}