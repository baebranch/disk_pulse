using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;

namespace DiskPulse.App;

public partial class AboutWindow : Window
{
    internal AboutWindow(string mcpStatus)
    {
        InitializeComponent();
        WindowTheme.ApplyTitleBar(this);

        var version = (Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown").Split('+')[0];
        VersionText.Text = $"Version {version}";
        DetailsText.Text =
            $"Runtime: {RuntimeInformation.FrameworkDescription}\n" +
            $"Administrator mode: {(Elevation.IsElevated() ? "on" : "off")}\n" +
            $"MCP server: {mcpStatus}";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
