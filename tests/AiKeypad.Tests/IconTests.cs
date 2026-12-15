using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace AiKeypad.Tests;

public class IconTests
{
    private static string Root => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    [Fact]
    public void OwnIconContainsAllRequiredSizesAndGreenWhiteArtwork()
    {
        using var file = File.OpenRead(Path.Combine(Root, "assets/AiKeypad.ico"));
        using var reader = new BinaryReader(file);
        Assert.Equal(0, reader.ReadUInt16()); Assert.Equal(1, reader.ReadUInt16());
        Assert.Equal(5, reader.ReadUInt16());
        foreach (var size in new[] { 16, 20, 24, 32, 48 })
        {
            Assert.Equal(size, reader.ReadByte()); Assert.Equal(size, reader.ReadByte());
            file.Position += 2;
            Assert.Equal(1, reader.ReadUInt16()); Assert.Equal(32, reader.ReadUInt16());
            var count = reader.ReadUInt32(); var offset = reader.ReadUInt32();
            var next = file.Position;
            file.Position = offset;
            using var png = new MemoryStream(reader.ReadBytes((int)count));
            var image = new PngBitmapDecoder(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Assert.Equal(size, image.PixelWidth); Assert.Equal(size, image.PixelHeight);
            var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[size * size * 4]; converted.CopyPixels(pixels, size * 4, 0);
            var green = false; var white = false;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 200) continue;
                green |= pixels[i + 1] > pixels[i + 2] + 30 && pixels[i + 1] > pixels[i] + 20;
                white |= pixels[i] > 235 && pixels[i + 1] > 235 && pixels[i + 2] > 235;
            }
            Assert.True(green); Assert.True(white); Assert.Equal(0, pixels[3]);
            file.Position = next;
        }
    }
    [Fact]
    public void ExecutableReferencesOwnApplicationIcon()
    {
        var project = XDocument.Load(Path.Combine(Root, "src/AiKeypad/AiKeypad.csproj"));
        Assert.Equal("../../assets/AiKeypad.ico", project.Descendants("ApplicationIcon").SingleOrDefault()?.Value);
    }
}
