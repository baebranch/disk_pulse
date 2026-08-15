using DiskPulse.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskPulse.App;

public sealed class ScanNodeEventArgs(ScanNode node) : EventArgs
{
    public ScanNode Node { get; } = node;
}

public sealed class RadialChart : FrameworkElement
{
    public static readonly DependencyProperty RootProperty = DependencyProperty.Register(
        nameof(Root), typeof(ScanNode), typeof(RadialChart),
        new FrameworkPropertyMetadata(null, (control, _) => ((RadialChart)control).InvalidateVisual()));

    public ScanNode? Root { get => (ScanNode?)GetValue(RootProperty); set => SetValue(RootProperty, value); }
    public object SyncRoot { get; set; } = new();
    public event EventHandler<ScanNodeEventArgs>? NodeInvoked;

    private const double MaximumRingThickness = 58;
    private IReadOnlyList<Segment> _segments = [];
    private Segment? _hovered;
    private readonly ToolTip _hoverTip;
    private readonly Brush[] _palette = [Brushes.SteelBlue, Brushes.MediumSeaGreen, Brushes.MediumOrchid,
        Brushes.Goldenrod, Brushes.IndianRed, Brushes.Teal, Brushes.CornflowerBlue];

    public RadialChart()
    {
        _hoverTip = new ToolTip
        {
            Placement = PlacementMode.Mouse,
            PlacementTarget = this,
            StaysOpen = true,
            IsHitTestVisible = false
        };
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var root = Root;
        var size = Math.Min(ActualWidth, ActualHeight) - 28;
        if (root is null || size <= 0) { DrawMessage(dc, "Scan a drive to map its storage"); return; }

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var outer = size / 2;
        var inner = Math.Max(54, outer * .20);
        List<Segment> segments = [];
        long rootSize, fileCount, directoryCount;

        lock (SyncRoot)
        {
            rootSize = root.SizeBytes; fileCount = root.FileCount; directoryCount = root.DirectoryCount;
            var levels = Math.Clamp(MaxDepth(root) - 1, 1, 12);
            var ringThickness = Math.Min((outer - inner) / levels, MaximumRingThickness);
            BuildSegments(root.Children, segments, inner, ringThickness,
                0, Math.PI * 2, Math.Max(1, root.SizeBytes), 0, levels);
        }

        _segments = segments;
        if (_hovered is not null && !segments.Any(s => SameSegment(s, _hovered)))
            _hovered = null;

        foreach (var segment in segments)
            DrawArc(dc, center, segment.InnerRadius, segment.OuterRadius, segment.Start, segment.Sweep,
                ColorFor(segment.Depth, segment.ColorIndex), _hovered is not null && SameSegment(segment, _hovered));

        var centerBrush = FindBrush("SurfaceAltBrush", SystemColors.ControlBrush);
        var borderBrush = FindBrush("BorderBrush", SystemColors.ActiveBorderBrush);
        dc.DrawEllipse(centerBrush, new Pen(borderBrush, 1), center, inner - 3, inner - 3);
        DrawCentered(dc, ByteText(rootSize), center, 20, FontWeights.SemiBold, -8);
        DrawCentered(dc, "TOTAL", center, 11, FontWeights.Normal, -29);
        DrawCentered(dc, $"{fileCount:N0} files · {directoryCount:N0} folders", center, 11, FontWeights.Normal, 15);
    }

    private static void BuildSegments(IReadOnlyList<ScanNode> nodes, List<Segment> result, double inner,
        double width, double start, double sweep, long parentSize, int depth, int maxDepth)
    {
        if (depth >= maxDepth || nodes.Count == 0 || width < 3) return;
        var sorted = nodes.OrderByDescending(node => node.SizeBytes).ToList();
        var visible = sorted.Take(28).ToList();
        var cursor = start;

        for (var index = 0; index < visible.Count; index++)
        {
            var node = visible[index];
            var span = sweep * node.SizeBytes / Math.Max(1d, parentSize);
            if (span > .004)
            {
                result.Add(new Segment(node, node.Name, node.FullPath, node.IsDirectory, node.SizeBytes,
                    node.SizeBytes / Math.Max(1d, parentSize), inner + depth * width,
                    inner + (depth + 1) * width - 1, cursor, span, depth, index));
            }
            if (node.IsDirectory && span > .02)
                BuildSegments(node.Children, result, inner, width, cursor, span, node.SizeBytes, depth + 1, maxDepth);
            cursor += span;
        }

        var remainderSize = sorted.Skip(28).Sum(node => node.SizeBytes);
        if (remainderSize <= 0) return;
        var remainderSpan = sweep * remainderSize / Math.Max(1d, parentSize);
        if (remainderSpan > .004)
            result.Add(new Segment(null, "Other items", string.Empty, false, remainderSize,
                remainderSize / Math.Max(1d, parentSize), inner + depth * width,
                inner + (depth + 1) * width - 1, cursor, remainderSpan, depth, visible.Count));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        var hit = HitTestSegment(position);

        if (_hovered is not null && hit is not null && SameSegment(_hovered, hit))
        {
            if (!_hoverTip.IsOpen) ShowHoverTip(hit);
            InvalidateVisual();
            return;
        }
        if (_hovered is null && hit is null) return;

        _hovered = hit;
        Cursor = hit?.Node is { IsDirectory: true } ? Cursors.Hand : Cursors.Arrow;
        if (hit is null) _hoverTip.IsOpen = false;
        else ShowHoverTip(hit);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered is null) return;
        _hovered = null; Cursor = Cursors.Arrow;
        _hoverTip.IsOpen = false;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var hit = HitTestSegment(e.GetPosition(this));
        if (hit?.Node is { IsDirectory: true } node)
        {
            e.Handled = true;
            NodeInvoked?.Invoke(this, new ScanNodeEventArgs(node));
        }
    }

    private void ShowHoverTip(Segment segment)
    {
        // Open programmatically because the pointer is already over the retained-drawing control
        // when a segment is discovered; WPF's delayed ToolTip service will not reliably restart.
        _hoverTip.Content = $"{segment.Name}\n{ByteText(segment.SizeBytes)}";
        if (_hoverTip.IsOpen) _hoverTip.IsOpen = false;
        _hoverTip.IsOpen = true;
    }

    private Segment? HitTestSegment(Point point)
    {
        var dx = point.X - ActualWidth / 2;
        var dy = point.Y - ActualHeight / 2;
        var radius = Math.Sqrt(dx * dx + dy * dy);
        var angle = Math.Atan2(dy, dx) + Math.PI / 2;
        if (angle < 0) angle += Math.PI * 2;

        return _segments.FirstOrDefault(segment => radius >= segment.InnerRadius && radius <= segment.OuterRadius &&
            (segment.Sweep >= Math.PI * 2 - .001 || angle >= segment.Start - .0001 && angle <= segment.Start + segment.Sweep + .0001));
    }

    private void DrawHoverLabel(DrawingContext dc, string name, Point pointer)
    {
        var text = new FormattedText(name, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), 12,
            FindBrush("TextBrush", SystemColors.WindowTextBrush), VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = 280,
            Trimming = TextTrimming.CharacterEllipsis
        };

        var width = Math.Min(280, text.WidthIncludingTrailingWhitespace) + 16;
        var height = text.Height + 12;
        var x = Math.Min(pointer.X + 14, ActualWidth - width - 5);
        var y = pointer.Y + 14;
        if (y + height > ActualHeight - 5) y = pointer.Y - height - 14;
        x = Math.Max(5, x); y = Math.Max(5, y);

        var bounds = new Rect(x, y, width, height);
        dc.DrawRoundedRectangle(FindBrush("SurfaceAltBrush", SystemColors.ControlBrush),
            new Pen(FindBrush("BorderBrush", SystemColors.ActiveBorderBrush), 1), bounds, 4, 4);
        dc.DrawText(text, new Point(bounds.X + 8, bounds.Y + 6));
    }

    private static bool SameSegment(Segment left, Segment right) =>
        ReferenceEquals(left.Node, right.Node) && left.Depth == right.Depth && Math.Abs(left.Start - right.Start) < .0001;

    private static int MaxDepth(ScanNode node, int remaining = 13)
    {
        if (remaining == 0 || !node.IsDirectory || node.Children.Count == 0) return 1;
        return 1 + node.Children.Max(child => MaxDepth(child, remaining - 1));
    }

    private Brush ColorFor(int depth, int index)
    {
        var color = ((SolidColorBrush)_palette[index % _palette.Length]).Color;
        var factor = 1 - Math.Min(.52, depth * .10);
        var brush = new SolidColorBrush(Color.FromRgb((byte)(color.R * factor),
            (byte)(color.G * factor), (byte)(color.B * factor)));
        brush.Freeze(); return brush;
    }

    private void DrawArc(DrawingContext dc, Point center, double inner, double outer, double start,
        double sweep, Brush fill, bool highlighted)
    {
        var a = start - Math.PI / 2;
        Point P(double radius, double angle) => new(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(P(outer, a), true, true);
            if (sweep >= Math.PI * 2 - .001)
            {
                context.ArcTo(P(outer, a + Math.PI), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, true);
                context.ArcTo(P(outer, a + Math.PI * 2), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, true);
                context.LineTo(P(inner, a + Math.PI * 2), true, true);
                context.ArcTo(P(inner, a + Math.PI), new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, true);
                context.ArcTo(P(inner, a), new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, true);
            }
            else
            {
                var b = a + sweep;
                var large = sweep > Math.PI;
                context.ArcTo(P(outer, b), new Size(outer, outer), 0, large, SweepDirection.Clockwise, true, true);
                context.LineTo(P(inner, b), true, true);
                context.ArcTo(P(inner, a), new Size(inner, inner), 0, large, SweepDirection.Counterclockwise, true, true);
            }
        }
        geometry.Freeze();
        var pen = highlighted
            ? new Pen(FindBrush("AccentBrush", Brushes.DodgerBlue), 2.5)
            : new Pen(FindBrush("AppBackgroundBrush", SystemColors.WindowBrush), .65);
        dc.DrawGeometry(fill, pen, geometry);
    }

    private void DrawMessage(DrawingContext dc, string text) =>
        DrawCentered(dc, text, new Point(ActualWidth / 2, ActualHeight / 2), 15, FontWeights.Normal, 0);

    private void DrawCentered(DrawingContext dc, string text, Point center, double size, FontWeight weight, double offset)
    {
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), size,
            FindBrush("TextBrush", SystemColors.WindowTextBrush), VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { TextAlignment = TextAlignment.Center };
        dc.DrawText(formatted, new Point(center.X, center.Y + offset - formatted.Height / 2));
    }

    private Brush FindBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public static string ByteText(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes; var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:N1} {units[unit]}";
    }

    private sealed record Segment(ScanNode? Node, string Name, string FullPath, bool IsDirectory,
        long SizeBytes, double ParentFraction, double InnerRadius, double OuterRadius,
        double Start, double Sweep, int Depth, int ColorIndex);
}
