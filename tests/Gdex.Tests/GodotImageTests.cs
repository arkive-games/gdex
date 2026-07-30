using System.Text;
using Gdex.Formats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Gdex.Tests;

public class GodotImageTests
{
    /// <summary>Builds a <c>GDIM</c> blob: magic, a length-prefixed format name, then the payload.</summary>
    private static byte[] BuildGdim(string format, byte[] payload)
    {
        using var stream = new MemoryStream();
        var writer = new BinaryWriter(stream, Encoding.UTF8);

        writer.Write("GDIM"u8.ToArray());
        writer.Write(format.Length);
        writer.Write(Encoding.ASCII.GetBytes(format));
        writer.Write(payload);
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] EncodePng(int width, int height)
    {
        using var image = new Image<Rgba32>(width, height, Color.Teal);
        using var output = new MemoryStream();
        image.SaveAsPng(output);
        return output.ToArray();
    }

    [Fact]
    public void ExtractsTheFormatNameAndPayload()
    {
        byte[] payload = EncodePng(4, 4);
        var (format, extracted) = GodotImage.Extract(BuildGdim("png", payload));

        Assert.Equal("png", format);
        Assert.Equal(payload, extracted);
    }

    [Fact]
    public void PassesAPngPayloadThroughUntouched()
    {
        byte[] payload = EncodePng(5, 5);
        var (bytes, extension) = GodotImage.ToImageFile(BuildGdim("png", payload));

        Assert.Equal(".png", extension);
        Assert.Equal(payload, bytes);
    }

    [Fact]
    public void RecognisesTheMagic()
    {
        Assert.True(GodotImage.LooksLikeGodotImage(BuildGdim("png", EncodePng(2, 2))));
        Assert.False(GodotImage.LooksLikeGodotImage("GST2....."u8.ToArray()));
    }

    [Fact]
    public void RejectsAnImplausibleFormatNameLength()
    {
        using var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        writer.Write("GDIM"u8.ToArray());
        writer.Write(9999);
        writer.Write(new byte[8]);
        writer.Flush();

        Assert.Throws<GdexException>(() => GodotImage.Extract(stream.ToArray()));
    }

    [Fact]
    public void RejectsSomethingThatIsNotAnImageBlob() =>
        Assert.Throws<GdexException>(() => GodotImage.Extract("not an image blob"u8.ToArray()));
}
