using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Apap.Maps;

namespace Apap.MapImaging.Windows;

public static class PngOverview
{
    public static byte[] Render(Stream stream, int width, int height)
    {
        try
        {
            using var source = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (source.RawFormat.Guid != ImageFormat.Png.Guid || source.Width != width || source.Height != height)
                throw new InvalidDataException("The decoded map does not match its PNG header.");

            var scale = Math.Min(1.0, MapOverviewCatalog.OverviewSize / (double)Math.Max(width, height));
            var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
            var targetHeight = Math.Max(1, (int)Math.Round(height * scale));
            using var resized = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(resized))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(source, new Rectangle(0, 0, targetWidth, targetHeight));
            }

            using var output = new MemoryStream();
            resized.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
        catch (ExternalException error)
        {
            throw new InvalidDataException("Windows could not create the map overview.", error);
        }
    }
}
