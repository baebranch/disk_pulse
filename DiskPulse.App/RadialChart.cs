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
        new FrameworkPropertyMetadata(null, (control, _) => ((RadialChart)control).OnRootChanged()));

    public ScanNode? Root { get => (ScanNode?)GetValue(RootProperty); set => SetValue(RootProperty, value); }
    public object SyncRoot { get; set; } = new();
    public event EventHandler<ScanNodeEventArgs>? NodeInvoked;

    private const double MaximumRingThickness = 58;
    private IReadOnlyList<Segment> _segments = [];
    private IReadOnlyList<RootSlice> _rootSlices = [];
    private double _rootPieRadius;
    private Segment? _hovered;
    private RootPieHit? _hoveredRoot;
    private bool _useDarkPalette;
    private readonly ToolTip _hoverTip;
    private static readonly Color[] LightPalette =
    [
        Color.FromRgb(91, 155, 213), Color.FromRgb(112, 173, 138), Color.FromRgb(166, 123, 197),
        Color.FromRgb(224, 168, 75), Color.FromRgb(217, 122, 122), Color.FromRgb(79, 169, 165),
        Color.FromRgb(127, 167, 227)
    ];
    private static readonly Color[] DarkPalette =
    [
        Color.FromRgb(70, 130, 180), Color.FromRgb(60, 179, 113), Color.FromRgb(186, 85, 211),
        Color.FromRgb(218, 165, 32), Color.FromRgb(205, 92, 92), Color.FromRgb(0, 128, 128),
        Color.FromRgb(100, 149, 237)
    ];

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

    private void OnRootChanged()
    {
        // Input can arrive before WPF schedules the next render. Discard geometry from the
        // previous root immediately so it can never navigate to or open a stale path.
        _segments = [];
        _rootSlices = [];
        _rootPieRadius = 0;
        _hovered = null;
        _hoveredRoot = null;
        _hoverTip.IsOpen = false;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _useDarkPalette = TryFindResource("IsDarkTheme") is true;
        var root = Root;
        var size = Math.Min(ActualWidth, ActualHeight) - 28;
        if (root is null || size <= 0) { DrawMessage(dc, "Scan a drive to map its storage"); return; }

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var outer = size / 2;
        var inner = Math.Max(54, outer * .20);
        List<Segment> segments = [];
        List<RootSlice> rootSlices = [];

        lock (SyncRoot)
        {
            var levels = Math.Clamp(MaxDepth(root) - (root.IsAggregateRoot ? 2 : 1), 1, 12);
            var ringThickness = Math.Min((outer - inner) / levels, MaximumRingThickness);

            if (root.IsAggregateRoot)
            {
                BuildAggregateSegments(root.Children, segments, rootSlices, inner, ringThickness, levels);
            }
            else
            {
                var fullSweep = Math.PI * 2;
                var usedSweep = DriveContentSweep(root, fullSweep);
                rootSlices.Add(new RootSlice(root.Name, 0, fullSweep, usedSweep,
                    DriveUsedBytes(root), root.DriveFreeBytes, 0));
                // The unused capacity remains blank in the map rings. The capacity pie beneath
                // makes that same free area explicit with a lighter root-colour slice.
                BuildSegments(root.Children, segments, inner, ringThickness,
                    0, usedSweep, Math.Max(1, root.SizeBytes), 0, levels);
            }
        }

        _segments = segments;
        _rootSlices = rootSlices;
        _rootPieRadius = inner - 3;
        if (_hovered is not null && !segments.Any(s => SameSegment(s, _hovered)))
            _hovered = null;

        foreach (var segment in segments)
            DrawArc(dc, center, segment.InnerRadius, segment.OuterRadius, segment.Start, segment.Sweep,
                ColorFor(segment.Depth, segment.ColorIndex), _hovered is not null && SameSegment(segment, _hovered));

        DrawRootCapacityPie(dc, center, inner - 3, rootSlices);
        if (root.IsAggregateRoot) DrawRootDividers(dc, center, outer, rootSlices);
    }

    private static void BuildAggregateSegments(IReadOnlyList<ScanNode> roots, List<Segment> result,
        List<RootSlice> rootSlices, double inner, double width, int maxDepth)
    {
        if (roots.Count == 0 || width < 3) return;

        var totalWeight = roots.Sum(root => (double)VisualWeight(root));
        var cursor = 0d;
        for (var index = 0; index < roots.Count; index++)
        {
            var root = roots[index];
            var fullSweep = Math.PI * 2 * VisualWeight(root) / totalWeight;
            var usedSweep = DriveContentSweep(root, fullSweep);
            rootSlices.Add(new RootSlice(root.Name, cursor, fullSweep, usedSweep,
                DriveUsedBytes(root), root.DriveFreeBytes, index));

            if (root.IsDirectory && usedSweep > .02)
                BuildSegments(root.Children, result, inner, width, cursor, usedSweep,
                    Math.Max(1, root.SizeBytes), 0, maxDepth);

            cursor += fullSweep;
        }
    }

    private static long VisualWeight(ScanNode node) => Math.Max(1, node.DriveTotalBytes ?? node.SizeBytes);

    private static double DriveContentSweep(ScanNode node, double fullSweep)
    {
        if (node.DriveTotalBytes is not { } total || node.DriveFreeBytes is not { } free || total <= 0)
            return fullSweep;

        var used = Math.Clamp(total - free, 0, total);
        return fullSweep * used / total;
    }

    private static long DriveUsedBytes(ScanNode node)
    {
        if (node.DriveTotalBytes is not { } total || node.DriveFreeBytes is not { } free)
            return node.SizeBytes;
        return Math.Clamp(total - free, 0, total);
    }

    private void DrawRootCapacityPie(DrawingContext dc, Point center, double radius, IReadOnlyList<RootSlice> slices)
    {
        if (radius <= 0 || slices.Count == 0) return;
        var border = new Pen(FindBrush("BorderBrush", SystemColors.ActiveBorderBrush), 1.2);

        foreach (var slice in slices)
        {
            var usedSweep = Math.Clamp(slice.UsedSweep, 0, slice.Sweep);
            if (usedSweep > .0001)
                DrawPieSlice(dc, center, radius, slice.Start, usedSweep, RootUsedColor(slice.ColorIndex), border);

            var freeSweep = slice.Sweep - usedSweep;
            if (freeSweep > .0001)
                DrawPieSlice(dc, center, radius, slice.Start + usedSweep, freeSweep, RootFreeColor(slice.ColorIndex), border);
        }

        if (slices.Count > 1) DrawRootLabels(dc, center, radius, slices);
    }

    private void DrawRootDividers(DrawingContext dc, Point center, double outerRadius, IReadOnlyList<RootSlice> slices)
    {
        var pen = new Pen(FindBrush("BorderBrush", SystemColors.ActiveBorderBrush), 1.7);
        foreach (var slice in slices)
        {
            var angle = slice.Start - Math.PI / 2;
            var end = new Point(center.X + outerRadius * Math.Cos(angle), center.Y + outerRadius * Math.Sin(angle));
            dc.DrawLine(pen, center, end);
        }
    }

    private void DrawRootLabels(DrawingContext dc, Point center, double radius, IReadOnlyList<RootSlice> slices)
    {
        foreach (var slice in slices)
        {
            var labelSweep = slice.UsedSweep > .12 ? slice.UsedSweep : slice.Sweep;
            if (labelSweep * radius < 28) continue;

            var labelStart = slice.UsedSweep > .12 ? slice.Start : slice.Start + slice.UsedSweep;
            var angle = labelStart + labelSweep / 2 - Math.PI / 2;
            var point = new Point(center.X + radius * .54 * Math.Cos(angle), center.Y + radius * .54 * Math.Sin(angle));
            var maxWidth = Math.Max(24, Math.Min(radius * .95, labelSweep * radius * .7));
            var labelFill = slice.UsedSweep > .12
                ? RootUsedColor(slice.ColorIndex)
                : RootFreeColor(slice.ColorIndex);
            var labelForeground = ContrastingTextColor(labelFill);
            var text = new FormattedText(slice.Name, System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), 9, labelForeground,
                VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                MaxTextWidth = maxWidth,
                Trimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center
            };
            dc.DrawText(text, new Point(point.X - maxWidth / 2, point.Y - text.Height / 2));
        }
    }

    private Brush RootUsedColor(int index) => AdjustColor(
        PaletteColor(index), _useDarkPalette ? .10 : .06, Colors.Black);

    private Brush RootFreeColor(int index) => AdjustColor(
        PaletteColor(index), _useDarkPalette ? .58 : .64,
        _useDarkPalette ? Colors.Black : Colors.White);

    private Color PaletteColor(int index)
    {
        var palette = _useDarkPalette ? DarkPalette : LightPalette;
        return palette[index % palette.Length];
    }

    private static Brush ContrastingTextColor(Brush fill)
    {
        if (fill is not SolidColorBrush solid) return Brushes.White;
        var color = solid.Color;
        var brightness = color.R * .299 + color.G * .587 + color.B * .114;
        return brightness >= 155 ? Brushes.Black : Brushes.White;
    }

    private static Brush AdjustColor(Color source, double amount, Color target)
    {
        byte Mix(byte value, byte targetValue) => (byte)Math.Round(value + (targetValue - value) * amount);
        var brush = new SolidColorBrush(Color.FromRgb(Mix(source.R, target.R), Mix(source.G, target.G), Mix(source.B, target.B)));
        brush.Freeze();
        return brush;
    }

    private static void DrawPieSlice(DrawingContext dc, Point center, double radius, double start, double sweep, Brush fill, Pen border)
    {
        if (sweep >= Math.PI * 2 - .001)
        {
            dc.DrawEllipse(fill, border, center, radius, radius);
            return;
        }

        var angle = start - Math.PI / 2;
        Point PointAt(double value) => new(center.X + radius * Math.Cos(value), center.Y + radius * Math.Sin(value));
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(center, true, true);
            context.LineTo(PointAt(angle), true, true);
            var end = angle + sweep;
            context.ArcTo(PointAt(end), new Size(radius, radius), 0, sweep > Math.PI,
                SweepDirection.Clockwise, true, true);
            context.LineTo(center, true, true);
        }
        geometry.Freeze();
        dc.DrawGeometry(fill, border, geometry);
    }

    private static void BuildSegments(IReadOnlyList<ScanNode> nodes, List<Segment> result, double inner,
        double width, double start, double sweep, long parentSize, int depth, int maxDepth)
    {
        if (depth >= maxDepth || nodes.Count == 0 || width < 3) return;
        var sorted = nodes.OrderByDescending(node => node.SizeBytes).ToList();
        var cursor = start;
        long otherSize = 0;
        var colorIndex = 0;

        // Bound the number of individually hit-testable slices, but never drop populated bytes
        // from the map. Anything too small to draw cleanly is folded into Other items instead.
        foreach (var node in sorted)
        {
            var span = sweep * node.SizeBytes / Math.Max(1d, parentSize);
            if (colorIndex >= 28 || span <= .004)
            {
                otherSize += node.SizeBytes;
                continue;
            }

            result.Add(new Segment(node, node.Name, node.FullPath, node.IsDirectory, node.SizeBytes,
                node.SizeBytes / Math.Max(1d, parentSize), inner + depth * width,
                inner + (depth + 1) * width - 1, cursor, span, depth, colorIndex));
            if (node.IsDirectory && span > .02)
                BuildSegments(node.Children, result, inner, width, cursor, span, node.SizeBytes, depth + 1, maxDepth);
            cursor += span;
            colorIndex++;
        }

        if (otherSize <= 0) return;
        var otherSpan = sweep * otherSize / Math.Max(1d, parentSize);
        if (otherSpan > .004)
            result.Add(new Segment(null, "Other items", string.Empty, false, otherSize,
                otherSize / Math.Max(1d, parentSize), inner + depth * width,
                inner + (depth + 1) * width - 1, cursor, otherSpan, depth, colorIndex));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        var segmentHit = HitTestSegment(position);

        if (segmentHit is not null)
        {
            if (_hovered is not null && SameSegment(_hovered, segmentHit))
            {
                if (!_hoverTip.IsOpen) ShowHoverTip(segmentHit);
                InvalidateVisual();
                return;
            }

            _hovered = segmentHit;
            _hoveredRoot = null;
            Cursor = segmentHit.Node is { IsDirectory: true } ? Cursors.Hand : Cursors.Arrow;
            ShowHoverTip(segmentHit);
            InvalidateVisual();
            return;
        }

        var rootHit = HitTestRootSlice(position);
        if (rootHit is not null)
        {
            if (_hoveredRoot is not null && _hoveredRoot == rootHit)
            {
                if (!_hoverTip.IsOpen) ShowRootHoverTip(rootHit);
                return;
            }

            _hovered = null;
            _hoveredRoot = rootHit;
            Cursor = Cursors.Arrow;
            ShowRootHoverTip(rootHit);
            InvalidateVisual();
            return;
        }

        if (_hovered is null && _hoveredRoot is null) return;
        _hovered = null;
        _hoveredRoot = null;
        Cursor = Cursors.Arrow;
        _hoverTip.IsOpen = false;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered is null && _hoveredRoot is null) return;
        _hovered = null;
        _hoveredRoot = null;
        Cursor = Cursors.Arrow;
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

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var hit = HitTestSegment(e.GetPosition(this));
        if (hit?.Node is not { IsDirectory: true } node || string.IsNullOrWhiteSpace(node.FullPath)) return;

        e.Handled = true;
        _hoverTip.IsOpen = false;
        var openItem = new MenuItem
        {
            Header = "Open in File Explorer",
            IsEnabled = System.IO.Directory.Exists(node.FullPath)
        };
        openItem.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        openItem.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = node.FullPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                DiskPulse.Core.AppLog.Error("Chart", $"Could not open {node.FullPath} in File Explorer", ex);
                MessageBox.Show($"Could not open the directory:\n{ex.Message}", "DiskPulse",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };

        var menu = new ContextMenu { PlacementTarget = this, Placement = PlacementMode.MousePoint };
        menu.SetResourceReference(Control.BackgroundProperty, "SurfaceBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
        menu.Items.Add(openItem);
        menu.IsOpen = true;
    }

    private void ShowHoverTip(Segment segment)
    {
        // Open programmatically because the pointer is already over the retained-drawing control
        // when a segment is discovered; WPF's delayed ToolTip service will not reliably restart.
        _hoverTip.Content = $"{segment.Name}\n{ByteText(segment.SizeBytes)}";
        if (_hoverTip.IsOpen) _hoverTip.IsOpen = false;
        _hoverTip.IsOpen = true;
    }

    private void ShowRootHoverTip(RootPieHit hit)
    {
        var slice = hit.Slice;
        _hoverTip.Content = slice.FreeBytes is { } freeBytes
            ? $"{slice.Name}\nUsed: {ByteText(slice.UsedBytes)}\nFree: {ByteText(freeBytes)}"
            : $"{slice.Name}\nScanned: {ByteText(slice.UsedBytes)}";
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
            ContainsAngle(segment.Start, segment.Sweep, angle));
    }

    private RootPieHit? HitTestRootSlice(Point point)
    {
        var dx = point.X - ActualWidth / 2;
        var dy = point.Y - ActualHeight / 2;
        if (dx * dx + dy * dy > _rootPieRadius * _rootPieRadius) return null;

        var angle = Math.Atan2(dy, dx) + Math.PI / 2;
        if (angle < 0) angle += Math.PI * 2;
        var slice = _rootSlices.FirstOrDefault(candidate => ContainsAngle(candidate.Start, candidate.Sweep, angle));
        if (slice is null) return null;

        var sliceAngle = angle - slice.Start;
        if (sliceAngle < 0) sliceAngle += Math.PI * 2;
        return new RootPieHit(slice, slice.FreeBytes is not null && sliceAngle > slice.UsedSweep);
    }

    private static bool ContainsAngle(double start, double sweep, double angle) =>
        sweep >= Math.PI * 2 - .001 || angle >= start - .0001 && angle <= start + sweep + .0001;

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
        var color = PaletteColor(index);
        if (_useDarkPalette)
            return AdjustColor(color, Math.Min(.14, depth * .018), Colors.White);

        var lightening = Math.Min(.38, .14 + depth * .035);
        return AdjustColor(color, lightening, Colors.White);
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
            ? new Pen(FindBrush("AccentBrush", SystemColors.HighlightBrush), 2.5)
            : new Pen(FindBrush("SurfaceBrush", SystemColors.WindowBrush), .65);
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

    private sealed record RootSlice(string Name, double Start, double Sweep, double UsedSweep,
        long UsedBytes, long? FreeBytes, int ColorIndex);
    private sealed record RootPieHit(RootSlice Slice, bool IsFree);

    private sealed record Segment(ScanNode? Node, string Name, string FullPath, bool IsDirectory,
        long SizeBytes, double ParentFraction, double InnerRadius, double OuterRadius,
        double Start, double Sweep, int Depth, int ColorIndex);
}
