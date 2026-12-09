using DiskPulse.Sync;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace DiskPulse.App.Tests;

public sealed class SyncViewRenderingTests
{
    [Fact]
    public void ReadOnlyProgressRow_RendersWithoutTwoWayBindingFailure()
    {
        WpfTest.Run(() =>
        {
                var view = new SyncView();
                var list = Assert.IsType<ListView>(view.FindName("PlanList"));
                var summary = Assert.IsType<TextBlock>(view.FindName("PlanSummaryText"));
                var header = Assert.IsType<Grid>(summary.Parent);
                Assert.Equal(2, header.ColumnDefinitions.Count);
                Assert.True(summary.Margin.Right >= 24);

                var queueDiscovery = typeof(SyncView).GetMethod(
                    "QueueDiscovery", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var drainActivityRows = typeof(SyncView).GetMethod(
                    "DrainActivityRows", BindingFlags.Instance | BindingFlags.NonPublic)!;
                for (var index = 0; index < 600; index++)
                {
                    queueDiscovery.Invoke(view,
                    [
                        new SyncDiscovery(SyncInventorySide.Source, $"folder\\file-{index}.txt",
                            index, index + 1, index + 1)
                    ]);
                }
                drainActivityRows.Invoke(view, [500, true]);
                Assert.Equal(500, list.Items.Count);

                list.ItemsSource = new[] { new ReadOnlyProgressRow() };

                view.Measure(new Size(1200, 800));
                view.Arrange(new Rect(0, 0, 1200, 800));
                view.UpdateLayout();
        });
    }

    private sealed class ReadOnlyProgressRow
    {
        public string Action => "Copy new file";
        public string RelativePath => "large-file.bin";
        public string Size => "1.0 GB";
        public string Result => "Copying · 50%";
        public bool HasProgress => true;
        public double ProgressValue => 50;
    }
}
