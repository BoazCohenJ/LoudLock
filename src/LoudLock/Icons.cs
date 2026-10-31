using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;

namespace LoudLock;

/// <summary>Icons drawn at runtime: a speaker with a padlock, on a square colored by the current state.</summary>
internal static class Icons
{
    public static readonly Color Guarding = Color.FromArgb(0x1f, 0x6f, 0xd1);
    public static readonly Color JustActed = Color.FromArgb(0xd9, 0x7a, 0x06);
    public static readonly Color Paused = Color.FromArgb(0x89, 0x87, 0x81);

    public static Bitmap Draw(Color background, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        float s = size;
        using (var path = RoundedRect(new RectangleF(0.5f, 0.5f, s - 1, s - 1), s * 0.22f))
        using (var brush = new SolidBrush(background))
            g.FillPath(brush, path);

        // Speaker: a box and a cone.
        var speaker = new[]
        {
            new PointF(0.14f * s, 0.36f * s), new PointF(0.30f * s, 0.36f * s), new PointF(0.52f * s, 0.17f * s),
            new PointF(0.52f * s, 0.83f * s), new PointF(0.30f * s, 0.64f * s), new PointF(0.14f * s, 0.64f * s),
        };
        g.FillPolygon(Brushes.White, speaker);

        // Padlock: shackle and body, outlined in the background color so it reads over the speaker at 16 px.
        float bodyX = 0.50f * s, bodyY = 0.50f * s, bodyW = 0.38f * s, bodyH = 0.32f * s;
        using (var outline = new Pen(background, Math.Max(1.2f, s * 0.07f)))
        using (var shackle = new Pen(Color.White, Math.Max(1.2f, s * 0.075f)))
        {
            var arc = new RectangleF(bodyX + bodyW * 0.2f, bodyY - bodyH * 0.62f, bodyW * 0.6f, bodyH * 1.1f);
            g.DrawArc(outline, arc.X - s * 0.02f, arc.Y - s * 0.02f, arc.Width + s * 0.04f, arc.Height + s * 0.04f, 180, 180);
            g.DrawArc(shackle, arc, 180, 180);
            using var body = RoundedRect(new RectangleF(bodyX, bodyY, bodyW, bodyH), s * 0.05f);
            g.DrawPath(outline, body);
            g.FillPath(Brushes.White, body);
        }
        using (var hole = new SolidBrush(background))
            g.FillEllipse(hole, bodyX + bodyW / 2 - s * 0.04f, bodyY + bodyH * 0.32f, s * 0.08f, s * 0.08f);
        return bmp;
    }

    public static Icon Make(Color background, int size)
    {
        using var bmp = Draw(background, size);
        IntPtr handle = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        Native.DestroyIcon(handle);
        return icon;
    }

    public static Icon AppIcon(Size size)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("LoudLock.app.ico");
        return stream != null ? new Icon(stream, size) : SystemIcons.Application;
    }

    /// <summary>Writes app.ico (16-256 px, PNG-compressed entries) and PNGs for the website. Run once when the design changes.</summary>
    public static void Export(string folder)
    {
        Directory.CreateDirectory(folder);
        var sizes = new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var pngs = new List<byte[]>();
        foreach (int size in sizes)
        {
            using var bmp = Draw(Guarding, size);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            pngs.Add(ms.ToArray());
        }
        using (var ico = new BinaryWriter(File.Create(Path.Combine(folder, "app.ico"))))
        {
            ico.Write((short)0);
            ico.Write((short)1);
            ico.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                ico.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                ico.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                ico.Write((byte)0);
                ico.Write((byte)0);
                ico.Write((short)1);
                ico.Write((short)32);
                ico.Write(pngs[i].Length);
                ico.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var png in pngs) ico.Write(png);
        }
        foreach (int size in new[] { 64, 512 })
        {
            using var bmp = Draw(Guarding, size);
            bmp.Save(Path.Combine(folder, $"icon-{size}.png"), ImageFormat.Png);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
