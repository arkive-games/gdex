using System.Text;
using Gdex.Formats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace Gdex.Tests;

public class CompressedTextureTests
{
    /// <summary>
    /// Builds a <c>GST2</c> container. Mirrors the layout Godot's
    /// <c>scene/resources/compressed_texture.cpp</c> writes.
    /// </summary>
    private static byte[] BuildCtex(
        GodotDataFormat dataFormat,
        GodotImageFormat imageFormat,
        int width,
        int height,
        byte[] payload,
        int? storedWidth = null,
        int? storedHeight = null)
    {
        using var stream = new MemoryStream();
        var writer = new BinaryWriter(stream, Encoding.UTF8);

        writer.Write("GST2"u8.ToArray());
        writer.Write(1);                                  // version
        writer.Write(width);                              // true width
        writer.Write(height);                             // true height
        writer.Write(0x0d000000);                         // flags
        writer.Write(uint.MaxValue);                      // mipmap limit
        writer.Write(0); writer.Write(0); writer.Write(0); // reserved
        writer.Write((int)dataFormat);
        writer.Write((ushort)(storedWidth ?? width));
        writer.Write((ushort)(storedHeight ?? height));
        writer.Write(0);                                  // mipmap count
        writer.Write((int)imageFormat);

        // Only the container formats carry a length prefix; raw payloads start immediately.
        if (dataFormat is GodotDataFormat.Png or GodotDataFormat.Webp) writer.Write(payload.Length);

        writer.Write(payload);
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] EncodeWebp(int width, int height, Rgba32 colour)
    {
        using var image = new Image<Rgba32>(width, height, colour);
        using var output = new MemoryStream();
        image.SaveAsWebp(output, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
        return output.ToArray();
    }

    [Fact]
    public void ParsesHeaderFields()
    {
        byte[] payload = EncodeWebp(8, 8, Color.Red);
        var header = CompressedTexture.ParseHeader(
            BuildCtex(GodotDataFormat.Webp, GodotImageFormat.RGBA8, 8, 8, payload));

        Assert.Equal(1, header.Version);
        Assert.Equal(8, header.Width);
        Assert.Equal(8, header.Height);
        Assert.Equal(GodotDataFormat.Webp, header.DataFormat);
        Assert.Equal(GodotImageFormat.RGBA8, header.Format);
        Assert.Equal(0, header.MipmapCount);
    }

    /// <summary>
    /// The length prefix exists for PNG/WebP and not for raw payloads. Getting this backwards reads
    /// block data as a length, which yields an absurd size rather than an obvious error.
    /// </summary>
    [Fact]
    public void PlacesContainerPayloadsAfterALengthPrefix()
    {
        byte[] payload = EncodeWebp(4, 4, Color.Blue);
        var header = CompressedTexture.ParseHeader(
            BuildCtex(GodotDataFormat.Webp, GodotImageFormat.RGBA8, 4, 4, payload));

        Assert.Equal(56, header.PayloadOffset);
        Assert.Equal(payload.Length, header.PayloadLength);
    }

    [Fact]
    public void PlacesRawPayloadsImmediatelyAfterTheHeader()
    {
        byte[] blocks = new byte[64]; // 8x8 of BC3 = 2x2 blocks x 16 bytes
        var header = CompressedTexture.ParseHeader(
            BuildCtex(GodotDataFormat.Image, GodotImageFormat.DXT5, 8, 8, blocks));

        Assert.Equal(52, header.PayloadOffset);
        Assert.Equal(blocks.Length, header.PayloadLength);
    }

    [Fact]
    public void DecodesAWrappedWebpPayload()
    {
        byte[] payload = EncodeWebp(6, 5, Color.Lime);
        byte[] ctex = BuildCtex(GodotDataFormat.Webp, GodotImageFormat.RGBA8, 6, 5, payload);

        using var image = CompressedTexture.Decode(ctex, CompressedTexture.ParseHeader(ctex));

        Assert.Equal(6, image.Width);
        Assert.Equal(5, image.Height);
    }

    /// <summary>
    /// Block-compressed payloads are stored padded up to the 4-pixel block grid. The decoded image
    /// must be cropped back, or every such texture carries junk rows along its edges.
    /// </summary>
    [Fact]
    public void CropsBlockAlignedPayloadsBackToTheTrueSize()
    {
        // A 5x5 image occupies an 8x8 BC3 payload: 2x2 blocks of 16 bytes.
        byte[] ctex = BuildCtex(
            GodotDataFormat.Image, GodotImageFormat.DXT5, 5, 5, new byte[64],
            storedWidth: 8, storedHeight: 8);

        var header = CompressedTexture.ParseHeader(ctex);
        Assert.Equal(8, header.StoredWidth);
        Assert.Equal(5, header.Width);

        using var image = CompressedTexture.Decode(ctex, header);
        Assert.Equal(5, image.Width);
        Assert.Equal(5, image.Height);
    }

    /// <summary>
    /// A payload Godot merely wrapped is handed back byte-for-byte. Re-encoding it would cost CPU to
    /// lose quality, and for a WebP-consuming pipeline would mean two lossy generations for nothing.
    /// </summary>
    [Fact]
    public void PassesWrappedWebpThroughUntouched()
    {
        byte[] payload = EncodeWebp(10, 10, Color.Orange);
        byte[] ctex = BuildCtex(GodotDataFormat.Webp, GodotImageFormat.RGBA8, 10, 10, payload);

        var (bytes, extension) = CompressedTexture.ToImageFile(ctex);

        Assert.Equal(".webp", extension);
        Assert.Equal(payload, bytes);
    }

    [Fact]
    public void PassesWrappedPngThroughUntouched()
    {
        using var source = new Image<Rgba32>(3, 3, Color.Purple);
        using var buffer = new MemoryStream();
        source.SaveAsPng(buffer);
        byte[] payload = buffer.ToArray();

        byte[] ctex = BuildCtex(GodotDataFormat.Png, GodotImageFormat.RGBA8, 3, 3, payload);
        var (bytes, extension) = CompressedTexture.ToImageFile(ctex);

        Assert.Equal(".png", extension);
        Assert.Equal(payload, bytes);
    }

    [Fact]
    public void EncodesDecodedPayloadsToTheRequestedFormat()
    {
        byte[] ctex = BuildCtex(GodotDataFormat.Image, GodotImageFormat.DXT5, 4, 4, new byte[16]);

        Assert.Equal(".webp", CompressedTexture.ToImageFile(ctex, ImageOutputFormat.Webp).Extension);
        Assert.Equal(".png", CompressedTexture.ToImageFile(ctex, ImageOutputFormat.Png).Extension);
    }

    [Theory]
    [InlineData(GodotImageFormat.L8, 1)]
    [InlineData(GodotImageFormat.LA8, 2)]
    [InlineData(GodotImageFormat.RGB8, 3)]
    [InlineData(GodotImageFormat.RGBA8, 4)]
    [InlineData(GodotImageFormat.RGBAH, 8)]
    [InlineData(GodotImageFormat.RGBAF, 16)]
    public void DecodesUncompressedPixelFormats(GodotImageFormat format, int bytesPerPixel)
    {
        byte[] ctex = BuildCtex(
            GodotDataFormat.Image, format, 4, 4, new byte[4 * 4 * bytesPerPixel]);

        using var image = CompressedTexture.Decode(ctex, CompressedTexture.ParseHeader(ctex));
        Assert.Equal(4, image.Width);
    }

    [Fact]
    public void ReportsATruncatedUncompressedPayload()
    {
        byte[] ctex = BuildCtex(GodotDataFormat.Image, GodotImageFormat.RGBA8, 16, 16, new byte[8]);

        var error = Assert.Throws<GdexException>(
            () => CompressedTexture.Decode(ctex, CompressedTexture.ParseHeader(ctex)));
        Assert.Contains("truncated", error.Message);
    }

    [Fact]
    public void RejectsSomethingThatIsNotATexture()
    {
        byte[] notATexture = "RSCC\0\0\0 compressed binary resource"u8.ToArray();

        Assert.False(CompressedTexture.LooksLikeCompressedTexture(notATexture));
        Assert.Throws<GdexException>(() => CompressedTexture.ParseHeader(notATexture));
    }

    [Fact]
    public void ReportsBasisUniversalAsUnsupportedRatherThanGuessing()
    {
        byte[] ctex = BuildCtex(
            GodotDataFormat.BasisUniversal, GodotImageFormat.RGBA8, 4, 4, new byte[32]);

        var error = Assert.Throws<GdexException>(
            () => CompressedTexture.Decode(ctex, CompressedTexture.ParseHeader(ctex)));
        Assert.Contains("Basis", error.Message);
    }
}
