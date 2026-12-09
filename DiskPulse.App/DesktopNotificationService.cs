using DiskPulse.Core;
using Microsoft.Win32;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Media.Imaging;
using Windows.UI.Notifications;

namespace DiskPulse.App;

/// <summary>
/// Shows Windows toast notifications that stay in Notification Center (Win+N) until the user clears them.
///
/// DiskPulse ships as a portable EXE without an installer or package, so Windows does not know it as an app.
/// To get a named, iconed toast that persists, DiskPulse registers its own AppUserModelID for the current user at
/// <c>HKCU\Software\Classes\AppUserModelId\DiskPulse.App</c> (display name and icon only, no elevation needed) and
/// sends toasts under that ID. Clicking a toast while DiskPulse is running brings its window to the front.
/// The registration is refreshed on every start, so moving the EXE keeps working.
/// </summary>
internal sealed class DesktopNotificationService : IDisposable
{
    public const string AppUserModelId = "DiskPulse.App";
    private const string RegistrationKey = @"Software\Classes\AppUserModelId\" + AppUserModelId;

    private readonly Window _owner;
    private readonly ToastNotifier? _notifier;
    private bool _disposed;

    public DesktopNotificationService(Window owner)
    {
        _owner = owner;
        try
        {
            Register();
            _notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelId);
            LogSetting("Notifications ready");
        }
        catch (Exception ex)
        {
            AppLog.Error("Notifications", "Windows notifications are unavailable; completion messages will only appear in the title bar", ex);
        }
    }

    /// <summary>Shows a toast. It appears as a banner and then stays in Notification Center.</summary>
    public void Show(string title, string message)
    {
        if (_disposed) return;
        if (_notifier is null)
        {
            AppLog.Warn("Notifications", $"Notification not shown (notifications unavailable): {title}: {message}");
            return;
        }

        try
        {
            // Windows only reports a definite "disabled" for apps it fully knows; for a registry-registered app the
            // query throws, which means "unknown", so the toast is sent and Windows applies the user's settings.
            if (ReadSetting() is { } setting && setting != NotificationSetting.Enabled)
            {
                LogSetting($"Notification not shown: {title}");
                return;
            }

            var document = new Windows.Data.Xml.Dom.XmlDocument();
            document.LoadXml(
                "<toast launch=\"open\" activationType=\"foreground\">" +
                "<visual><binding template=\"ToastGeneric\">" +
                $"<text hint-maxLines=\"1\">{SecurityElement.Escape(title)}</text>" +
                $"<text>{SecurityElement.Escape(message)}</text>" +
                "</binding></visual></toast>");

            var toast = new ToastNotification(document) { Group = "diskpulse" };
            toast.Activated += Toast_Activated;
            toast.Failed += Toast_Failed;
            _notifier.Show(toast);
            AppLog.Info("Notifications", $"Notification shown: {title}: {message}");
        }
        catch (Exception ex)
        {
            AppLog.Error("Notifications", $"Could not show the notification '{title}'", ex);
        }
    }

    private void Toast_Activated(ToastNotification sender, object args)
    {
        AppLog.Info("Notifications", "Notification clicked; bringing DiskPulse to the front.");
        _owner.Dispatcher.BeginInvoke(() =>
        {
            if (_owner.WindowState == WindowState.Minimized) _owner.WindowState = WindowState.Normal;
            _owner.Show();
            _owner.Activate();
        });
    }

    private static void Toast_Failed(ToastNotification sender, ToastFailedEventArgs args) =>
        AppLog.Error("Notifications", $"Windows rejected a notification (HRESULT 0x{args.ErrorCode.HResult:X8})", args.ErrorCode);

    /// <summary>The user's notification setting for DiskPulse, or null when Windows cannot report it. Windows throws
    /// ERROR_NOT_FOUND (0x80070490) for apps registered only in the registry; toasts are still delivered.</summary>
    private NotificationSetting? ReadSetting()
    {
        try { return _notifier?.Setting; }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070490)) { return null; }
    }

    private void LogSetting(string context)
    {
        var setting = ReadSetting();
        var meaning = setting switch
        {
            NotificationSetting.Enabled => "enabled",
            NotificationSetting.DisabledForApplication => "turned off for DiskPulse in Windows Settings → System → Notifications",
            NotificationSetting.DisabledForUser => "turned off for all apps in Windows Settings → System → Notifications",
            NotificationSetting.DisabledByGroupPolicy => "turned off by group policy",
            NotificationSetting.DisabledByManifest => "turned off by the app registration",
            null => "managed by Windows (the setting cannot be read for an unpackaged app; toasts are sent and Windows " +
                    "applies Settings → System → Notifications)",
            _ => "unknown"
        };
        if (setting is null or NotificationSetting.Enabled) AppLog.Info("Notifications", $"{context}: notifications are {meaning}.");
        else AppLog.Warn("Notifications", $"{context}: notifications are {meaning}.");
    }

    /// <summary>Registers the display name and icon Windows shows on DiskPulse toasts and in Notification settings.</summary>
    private static void Register()
    {
        var iconPath = WriteIcon();
        using var key = Registry.CurrentUser.CreateSubKey(RegistrationKey, writable: true)
            ?? throw new InvalidOperationException($"Could not create HKCU\\{RegistrationKey}");
        key.SetValue("DisplayName", "DiskPulse");
        if (iconPath is not null) key.SetValue("IconUri", iconPath);
        key.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);
    }

    /// <summary>Saves the largest frame of the app icon as a PNG next to the other DiskPulse data, because the
    /// registration needs an image file on disk. A missing icon is logged; toasts still work without it.</summary>
    private static string? WriteIcon()
    {
        var path = Path.Combine(ScanCacheStore.StorageDirectory, "notification-icon.png");
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute))
                ?? throw new FileNotFoundException("The app icon resource is missing.");
            using var stream = resource.Stream;
            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var largest = decoder.Frames.OrderByDescending(frame => frame.PixelWidth).First();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(largest));

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            using (var file = File.Create(temporary)) encoder.Save(file);
            File.Move(temporary, path, true);
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Notifications", $"Could not write the notification icon {path}; toasts will show a generic icon", ex);
            return File.Exists(path) ? path : null;
        }
    }

    public void Dispose()
    {
        // Toasts are deliberately left in Notification Center after DiskPulse closes.
        _disposed = true;
    }
}
