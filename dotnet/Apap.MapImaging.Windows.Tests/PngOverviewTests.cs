using System.Drawing;
using System.Drawing.Imaging;

namespace Apap.MapImaging.Windows.Tests;

public sealed class PngOverviewTests
{
    [Theory]
    [InlineData(1024, 512, 512, 256)]
    [InlineData(128, 128, 128, 128)]
    public void KeepsTopDownPixelsWithoutEnlargingSmallMaps(int width, int height, int expectedWidth, int expectedHeight)
    {
        using var source = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.Blue);
            graphics.FillRectangle(Brushes.Red, 0, 0, width, height / 2);
        }
        using var bytes = new MemoryStream();
        source.Save(bytes, ImageFormat.Png);
        bytes.Position = 0;

        using var result = new MemoryStream(PngOverview.Render(bytes, width, height));
        using var image = new Bitmap(result);
        Assert.Equal(expectedWidth, image.Width);
        Assert.Equal(expectedHeight, image.Height);
        Assert.Equal(Color.Red.ToArgb(), image.GetPixel(image.Width / 2, image.Height / 4).ToArgb());
        Assert.Equal(Color.Blue.ToArgb(), image.GetPixel(image.Width / 2, image.Height * 3 / 4).ToArgb());
    }
}
