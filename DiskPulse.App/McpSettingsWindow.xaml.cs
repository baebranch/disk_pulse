using DiskPulse.Mcp;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DiskPulse.App;

public partial class McpSettingsWindow : Window
{
    private readonly McpServerController _controller;
    private string _token;
    private bool _loading = true;

    internal McpSettingsWindow(McpServerController controller)
    {
        _controller = controller;
        InitializeComponent();
        WindowTheme.ApplyTitleBar(this);

        var settings = controller.Settings;
        _token = settings.Token.Length > 0 ? settings.Token : McpServerOptions.GenerateToken();
        EnableCheck.IsChecked = settings.Enabled;
        PortBox.Text = settings.Port.ToString();
        RequireTokenCheck.IsChecked = settings.RequireToken;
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

    /// <summary>Re-renders everything derived from the controls: token visibility and the sample configuration.</summary>
    private void Refresh()
    {
        var requireToken = RequireTokenCheck.IsChecked == true;
        TokenBox.Text = requireToken ? _token : "(no token required)";
        TokenBox.IsEnabled = requireToken;
        CopyTokenButton.IsEnabled = requireToken;
        RegenerateButton.IsEnabled = requireToken;
        CopiedText.Text = string.Empty;
        ConfigBox.Text = BuildSettings(validate: false).BuildClientConfiguration();
    }

    private McpSettings BuildSettings(bool validate)
    {
        var port = int.TryParse(PortBox.Text.Trim(), out var parsed) ? parsed : McpServerOptions.DefaultPort;
        if (validate && (port is < 1024 or > 65535 || !int.TryParse(PortBox.Text.Trim(), out _)))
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
            Port: port,
            RequireToken: RequireTokenCheck.IsChecked == true,
            Token: _token,
            AllowStartScans: AllowScansCheck.IsChecked == true,
            AllowedScanRoots: roots));
    }

    private void Regenerate_Click(object sender, RoutedEventArgs e)
    {
        _token = McpServerOptions.GenerateToken();
        Refresh();
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e) => CopyToClipboard(_token, "Token copied.");

    private void CopyConfig_Click(object sender, RoutedEventArgs e) =>
        CopyToClipboard(ConfigBox.Text, "Configuration copied.");

    private void CopyToClipboard(string text, string confirmation)
    {
        try
        {
            Clipboard.SetText(text);
            CopiedText.Text = confirmation;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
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
        if (settings.Enabled && !_controller.IsRunning)
        {
            ValidationText.Text = $"Settings saved, but the server could not start: {_controller.LastError}";
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
