using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

class IconBuilder
{
    static Bitmap Render(Image artwork, int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(artwork, 0, 0, size, size);
        }
        return bitmap;
    }

    static void WriteIcon(Image artwork, string directory)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        var images = new List<byte[]>();
        foreach (int size in sizes)
        {
            using (var rendered = Render(artwork, size))
            using (var buffer = new MemoryStream())
            {
                rendered.Save(buffer, ImageFormat.Png);
                images.Add(buffer.ToArray());
                if (size == 256) rendered.Save(Path.Combine(directory, "karina.png"), ImageFormat.Png);
            }
        }
        using (var writer = new BinaryWriter(File.Create(Path.Combine(directory, "karina.ico"))))
        {
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                byte dimension = (byte)(sizes[i] % 256);
                writer.Write(dimension);
                writer.Write(dimension);
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(images[i].Length);
                writer.Write(offset);
                offset += images[i].Length;
            }
            foreach (var bytes in images) writer.Write(bytes);
        }
    }

    static void WriteWizardArtwork(Image artwork, string directory)
    {
        using (var small = new Bitmap(56, 56, PixelFormat.Format24bppRgb))
        using (var graphics = Graphics.FromImage(small))
        using (var icon = Render(artwork, 52))
        {
            graphics.Clear(Color.White);
            graphics.DrawImage(icon, 2, 2);
            small.Save(Path.Combine(directory, "wizard-small.bmp"), ImageFormat.Bmp);
        }
        using (var banner = new Bitmap(164, 314, PixelFormat.Format24bppRgb))
        using (var graphics = Graphics.FromImage(banner))
        using (var background = new LinearGradientBrush(new Rectangle(0, 0, 164, 314), Color.FromArgb(62, 18, 83), Color.FromArgb(31, 24, 46), 90))
        using (var icon = Render(artwork, 96))
        using (var title = new Font("Segoe UI", 23, FontStyle.Bold))
        using (var format = new StringFormat { Alignment = StringAlignment.Center })
        {
            graphics.FillRectangle(background, 0, 0, 164, 314);
            graphics.DrawImage(icon, 34, 49);
            graphics.DrawString("Karina", title, Brushes.White, new RectangleF(0, 157, 164, 40), format);
            banner.Save(Path.Combine(directory, "wizard-large.bmp"), ImageFormat.Bmp);
        }
    }

    static void Main(string[] args)
    {
        string assets = args[0];
        string launcher = args[1];
        Directory.CreateDirectory(Path.GetDirectoryName(launcher));
        using (var artwork = Image.FromFile(Path.Combine(assets, "karina-source.png")))
        {
            WriteIcon(artwork, assets);
            WriteWizardArtwork(artwork, assets);
            using (var bitmap = Render(artwork, 432)) bitmap.Save(launcher, ImageFormat.Png);
        }
    }
}
