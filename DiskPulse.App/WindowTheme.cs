using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DiskPulse.App;

/// <summary>Applies the current light/dark preference to the native title bar of secondary windows.</summary>
internal static class WindowTheme
{
    public static void ApplyTitleBar(Window window)
    {
        void Apply()
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            var dark = Application.Current.Resources["IsDarkTheme"] is true ? 1 : 0;
            if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Apply();
        else window.SourceInitialized += (_, _) => Apply();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int valueSize);
}
