using DiskPulse.Mcp;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DiskPulse.App;

public partial class McpSettingsWindow : Window
{
    private readonly McpServerController _controller;
    private bool _loading = true;

    internal McpSettingsWindow(McpServerController controller)
    {
        _controller = controller;
        InitializeComponent();
        WindowTheme.ApplyTitleBar(this);

        var settings = controller.Settings;
        EnableCheck.IsChecked = settings.Enabled;
        PortBox.Text = settings.Port.ToString();
        AllowScansCheck.IsChecked = settings.AllowStartScans;
        RootsBox.Text = string.Join(Environment.NewLine, settings.AllowedScanRoots ?? []);
        StatusText.Text = controller.StatusText;
        _loading = false;
        Refresh();
    }

    private void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) Refresh();
    }

    /// <summary>Re-renders the sample client configuration from the current controls.</summary>
    private void Refresh()
    {
        CopiedText.Text = string.Empty;
        ConfigBox.Text = BuildSettings(validate: false).BuildClientConfiguration();
    }

    private McpSettings BuildSettings(bool validate)
    {
        var portValid = int.TryParse(PortBox.Text.Trim(), out var port);
        if (validate && (!portValid || port is < 1024 or > 65535))
            throw new FormatException("Enter a port number between 1024 and 65535.");

        var roots = RootsBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
        if (validate)
        {
            foreach (var root in roots)
                if (!Path.IsPathFullyQualified(root))
                    throw new FormatException($"'{root}' is not an absolute folder path such as C:\\Users.");
        }

        return McpSettingsStore.Normalize(new McpSettings(
            Enabled: EnableCheck.IsChecked == true,
            Port: portValid ? port : McpServerOptions.DefaultPort,
            AllowStartScans: AllowScansCheck.IsChecked == true,
            AllowedScanRoots: roots));
    }

    private void CopyConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ConfigBox.Text);
            CopiedText.Text = "Configuration copied.";
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            DiskPulse.Core.AppLog.Warn("Mcp", "Could not copy the MCP configuration to the clipboard", ex);
            CopiedText.Text = "The clipboard is busy. Try again.";
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ValidationText.Text = string.Empty;
        McpSettings settings;
        try { settings = BuildSettings(validate: true); }
        catch (FormatException ex) { ValidationText.Text = ex.Message; return; }

        McpSettingsStore.Save(settings);
        _controller.Apply(settings);
        StatusText.Text = _controller.StatusText;

        // The settings are saved either way, but a server that cannot start should be explained
        // while the user is still looking at the port that caused it.
        DiskPulse.Core.AppLog.Info("Mcp", $"MCP settings saved: enabled {settings.Enabled}, port {settings.Port}.");
        if (settings.Enabled && !_controller.IsRunning)
        {
            ValidationText.Text = $"Settings saved, but the server could not start: {_controller.LastError}";
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
