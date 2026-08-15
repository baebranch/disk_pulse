using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

var outputPath = args.Length > 0 ? args[0] : "DiskPulse.App/Assets/app.ico";
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
var slices = new (float Sweep, Color Color)[]
{
    (92f, Color.FromArgb(255, 70, 130, 180)),   // SteelBlue
    (58f, Color.FromArgb(255, 60, 179, 113)),   // MediumSeaGreen
    (46f, Color.FromArgb(255, 186, 85, 211)),   // MediumOrchid
    (40f, Color.FromArgb(255, 218, 165, 32)),   // Goldenrod
    (34f, Color.FromArgb(255, 205, 92, 92)),    // IndianRed
    (90f, Color.FromArgb(255, 100, 149, 237)),  // CornflowerBlue
};

var bitmaps = sizes.Select(size => Render(size)).ToList();
SaveIcon(bitmaps, outputPath);
foreach (var bmp in bitmaps) bmp.Dispose();
Console.WriteLine($"Wrote {Path.GetFullPath(outputPath)}");

Bitmap Render(int size)
{
    var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    g.Clear(Color.Transparent);

    var pad = size * 0.06f;
    var rect = new RectangleF(pad, pad, size - pad * 2, size - pad * 2);

    // Rounded backing tile so the icon reads clearly on light and dark taskbars.
    using var bgPath = RoundedRect(new RectangleF(0, 0, size, size), size * 0.22f);
    using var bgBrush = new LinearGradientBrush(new PointF(0, 0), new PointF(size, size), Color.FromArgb(255, 32, 34, 40), Color.FromArgb(255, 18, 19, 24));
    g.FillPath(bgBrush, bgPath);

    float start = -90f;
    foreach (var (sweep, color) in slices)
    {
        using var brush = new SolidBrush(color);
        g.FillPie(brush, rect, start, sweep);
        start += sweep;
    }

    using var holePen = new Pen(Color.FromArgb(255, 24, 25, 30), Math.Max(1f, size * 0.02f));
    var holeSize = rect.Width * 0.34f;
    var hole = new RectangleF(rect.X + (rect.Width - holeSize) / 2, rect.Y + (rect.Height - holeSize) / 2, holeSize, holeSize);
    using var holeBrush = new SolidBrush(Color.FromArgb(255, 24, 25, 30));
    g.FillEllipse(holeBrush, hole);
    g.DrawEllipse(holePen, hole);

    return bmp;
}

GraphicsPath RoundedRect(RectangleF bounds, float radius)
{
    var path = new GraphicsPath();
    var diameter = radius * 2;
    path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
    path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
    path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
    path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
    path.CloseFigure();
    return path;
}

void SaveIcon(List<Bitmap> images, string path)
{
    using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
    using var writer = new BinaryWriter(fs);
    writer.Write((short)0); writer.Write((short)1); writer.Write((short)images.Count);

    var pngData = images.Select(bmp => { using var ms = new MemoryStream(); bmp.Save(ms, ImageFormat.Png); return ms.ToArray(); }).ToList();
    var headerSize = 6 + images.Count * 16;
    var offset = headerSize;
    for (var i = 0; i < images.Count; i++)
    {
        var size = images[i].Width;
        writer.Write((byte)(size >= 256 ? 0 : size));
        writer.Write((byte)(size >= 256 ? 0 : size));
        writer.Write((byte)0); writer.Write((byte)0);
        writer.Write((short)1); writer.Write((short)32);
        writer.Write(pngData[i].Length); writer.Write(offset);
        offset += pngData[i].Length;
    }
    foreach (var data in pngData) writer.Write(data);
}
