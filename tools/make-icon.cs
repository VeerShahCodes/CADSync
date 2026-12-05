// Draws the CADSync icon (same design as src/CADSync.App/icon.svg) and writes
// src/CADSync.App/CADSync.ico plus website/img/cadsync-icon-256.png.
// Run from the repo root:  dotnet run tools/make-icon.cs
// Colours: FRC Team 589 Falkon Robotics navy #1A4586 and light blue #6D9EEB.
#:property TargetFramework=net10.0-windows
#:property UseWindowsForms=true
#:property PublishAot=false

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

var navy = ColorTranslator.FromHtml("#1A4586");
var light = ColorTranslator.FromHtml("#6D9EEB");

Bitmap Master()
{
    var bmp = new Bitmap(256, 256, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.Clear(Color.Transparent);

    using (var bg = RoundRect(new RectangleF(8, 8, 240, 240), 52))
    using (var b = new SolidBrush(navy)) g.FillPath(b, bg);

    using (var pen = new Pen(light, 22) { StartCap = LineCap.Round, EndCap = LineCap.Round })
    {
        var circle = new RectangleF(128 - 72, 128 - 72, 144, 144);
        g.DrawArc(pen, circle, 188, 128);
        g.DrawArc(pen, circle, 8, 128);
    }
    using (var b = new SolidBrush(light))
    {
        g.FillPolygon(b, new PointF[] { new(206, 52), new(204, 104), new(156, 88) });
        g.FillPolygon(b, new PointF[] { new(50, 204), new(52, 152), new(100, 168) });
    }

    using var edge = new Pen(navy, 5) { LineJoin = LineJoin.Round };
    void Face(string hex, params PointF[] pts)
    {
        using var b = new SolidBrush(ColorTranslator.FromHtml(hex));
        g.FillPolygon(b, pts);
        g.DrawPolygon(edge, pts);
    }
    Face("#FFFFFF", new(128, 92), new(162, 111), new(128, 130), new(94, 111));
    Face("#D9D9D9", new(94, 111), new(128, 130), new(128, 168), new(94, 149));
    Face("#B7C9E8", new(162, 111), new(128, 130), new(128, 168), new(162, 149));
    return bmp;
}

GraphicsPath RoundRect(RectangleF r, float rad)
{
    var p = new GraphicsPath();
    float d = rad * 2;
    p.AddArc(r.X, r.Y, d, d, 180, 90);
    p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
    p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
    p.CloseFigure();
    return p;
}

byte[] Png(Bitmap master, int size)
{
    using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using (var g = Graphics.FromImage(bmp))
    {
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(master, 0, 0, size, size);
    }
    using var ms = new MemoryStream();
    bmp.Save(ms, ImageFormat.Png);
    return ms.ToArray();
}

using var master = Master();
int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
var images = sizes.Select(s => Png(master, s)).ToArray();

// .ico = header + directory + PNG images (supported since Windows Vista)
using (var fs = File.Create("src/CADSync.App/CADSync.ico"))
using (var w = new BinaryWriter(fs))
{
    w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
    int offset = 6 + 16 * sizes.Length;
    for (int i = 0; i < sizes.Length; i++)
    {
        w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
        w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
        w.Write((byte)0); w.Write((byte)0);
        w.Write((short)1); w.Write((short)32);
        w.Write(images[i].Length); w.Write(offset);
        offset += images[i].Length;
    }
    foreach (var img in images) w.Write(img);
}
if (Directory.Exists("website/img"))
    File.WriteAllBytes("website/img/cadsync-icon-256.png", images[^1]);
Console.WriteLine("Wrote src/CADSync.App/CADSync.ico");
