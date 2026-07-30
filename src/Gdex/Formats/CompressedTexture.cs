using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Gdex.Formats;

/// <summary>Image encoding to use when a payload has to be decoded and re-encoded.</summary>
public enum ImageOutputFormat
{
    /// <summary>Lossless WebP. Smaller than PNG and what the downstream dataset pipeline consumes.</summary>
    Webp,

    /// <summary>PNG. Neutral and universally readable.</summary>
    Png,
}

/// <summary>Godot's <c>Image::Format</c> values, as stored in a <c>GST2</c> texture.</summary>
public enum GodotImageFormat
{
    L8 = 0, LA8 = 1, R8 = 2, RG8 = 3, RGB8 = 4, RGBA8 = 5,
    RGBA4444 = 6, RGB565 = 7,
    RF = 8, RGF = 9, RGBF = 10, RGBAF = 11, RH = 12, RGH = 13, RGBH = 14, RGBAH = 15, RGBE9995 = 16,
    DXT1 = 17, DXT3 = 18, DXT5 = 19, RGTC_R = 20, RGTC_RG = 21,
    BPTC_RGBA = 22, BPTC_RGBF = 23, BPTC_RGBFU = 24,
}

/// <summary>How the pixel payload is stored inside a <c>GST2</c> container.</summary>
public enum GodotDataFormat { Image = 0, Png = 1, Webp = 2, BasisUniversal = 3 }

/// <summary>The parsed <c>GST2</c> header.</summary>
/// <param name="Width">True image width. Block-compressed payloads are padded larger.</param>
/// <param name="StoredWidth">Payload width, rounded up to the compression block size.</param>
public sealed record CompressedTextureHeader(
    int Version,
    int Width,
    int Height,
    uint Flags,
    GodotDataFormat DataFormat,
    int StoredWidth,
    int StoredHeight,
    int MipmapCount,
    GodotImageFormat Format,
    int PayloadOffset,
    int PayloadLength);

/// <summary>
/// Decodes Godot's <c>.ctex</c> (<c>CompressedTexture2D</c>) to PNG.
/// </summary>
/// <remarks>
/// Header layout, verified against Godot's <c>scene/resources/compressed_texture.cpp</c> and against
/// the real packs:
/// <code>
///  0  "GST2"
///  4  version           u32
///  8  width, height     u32 x2   true image size
/// 16  flags             u32
/// 20  mipmap limit      u32
/// 24  reserved          u32 x3
/// 36  data format       u32      0 = raw, 1 = PNG, 2 = WebP, 3 = Basis
/// 40  stored w, h       u16 x2   padded up to the block size
/// 44  mipmap count      u32
/// 48  image format      u32      Image::Format
/// 52  payload
/// </code>
/// Two traps live here. PNG/WebP payloads are preceded by a <c>u32</c> length while raw payloads are
/// not — reading a length that is not there yields block data interpreted as a huge size. And the
/// stored size is block-aligned, so a 3440x1613 BC7 texture is stored as 3440x1616; decoding without
/// the final crop leaves junk rows along the bottom edge.
/// </remarks>
public static class CompressedTexture
{
    private const int HeaderSize = 52;
    private static readonly byte[] MagicBytes = "GST2"u8.ToArray();

    public static bool LooksLikeCompressedTexture(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[..4].SequenceEqual(MagicBytes);

    public static CompressedTextureHeader ParseHeader(ReadOnlySpan<byte> data)
    {
        if (!LooksLikeCompressedTexture(data))
            throw new GdexException("not a Godot compressed texture: missing the GST2 magic");
        if (data.Length < HeaderSize + 4)
            throw new GdexException("truncated compressed texture: header is incomplete");

        int version = ReadInt32(data, 4);
        int width = ReadInt32(data, 8);
        int height = ReadInt32(data, 12);
        uint flags = (uint)ReadInt32(data, 16);
        var dataFormat = (GodotDataFormat)ReadInt32(data, 36);
        int storedWidth = ReadUInt16(data, 40);
        int storedHeight = ReadUInt16(data, 42);
        int mipmaps = ReadInt32(data, 44);
        var format = (GodotImageFormat)ReadInt32(data, 48);

        int payloadOffset;
        int payloadLength;

        if (dataFormat is GodotDataFormat.Png or GodotDataFormat.Webp)
        {
            // Length-prefixed: the first mipmap's byte count precedes the payload.
            payloadLength = ReadInt32(data, HeaderSize);
            payloadOffset = HeaderSize + 4;
        }
        else
        {
            payloadOffset = HeaderSize;
            payloadLength = data.Length - HeaderSize;
        }

        if (payloadOffset + payloadLength > data.Length)
            payloadLength = Math.Max(0, data.Length - payloadOffset);

        if (width <= 0) width = storedWidth;
        if (height <= 0) height = storedHeight;

        return new CompressedTextureHeader(
            version, width, height, flags, dataFormat,
            storedWidth, storedHeight, mipmaps, format, payloadOffset, payloadLength);
    }

    /// <summary>Decodes a <c>.ctex</c> payload to PNG bytes.</summary>
    public static byte[] ToPng(ReadOnlySpan<byte> data)
    {
        var header = ParseHeader(data);
        using var image = Decode(data, header);
        using var output = new MemoryStream();
        image.SaveAsPng(output);
        return output.ToArray();
    }

    /// <summary>
    /// Converts a <c>.ctex</c> payload to an image file, preserving the stored encoding when Godot
    /// already wrapped a standard container.
    /// </summary>
    /// <remarks>
    /// Most of a Godot pack's textures are WebP or PNG streams with a <c>GST2</c> header bolted on
    /// front. Decoding those only to re-encode them would spend CPU to lose quality — and if the
    /// consumer wants WebP, a WebP-to-PNG-to-WebP round trip is two lossy generations to arrive back
    /// where it started. So those payloads are handed through byte-for-byte and the extension follows
    /// the stored format.
    ///
    /// Block-compressed and raw payloads have no embedded container, so they must be decoded; those
    /// are encoded to <paramref name="preferred"/>, defaulting to lossless WebP.
    /// </remarks>
    public static (byte[] Bytes, string Extension) ToImageFile(
        ReadOnlySpan<byte> data, ImageOutputFormat preferred = ImageOutputFormat.Webp)
    {
        var header = ParseHeader(data);

        if (header.DataFormat is GodotDataFormat.Png or GodotDataFormat.Webp)
        {
            byte[] passthrough = data.Slice(header.PayloadOffset, header.PayloadLength).ToArray();
            string extension = header.DataFormat == GodotDataFormat.Png ? ".png" : ".webp";
            return (passthrough, extension);
        }

        using var image = Decode(data, header);
        return (Encode(image, preferred), preferred == ImageOutputFormat.Png ? ".png" : ".webp");
    }

    /// <summary>Encodes a decoded image, using lossless WebP so a decode never loses data.</summary>
    public static byte[] Encode(Image<Rgba32> image, ImageOutputFormat format)
    {
        using var output = new MemoryStream();

        if (format == ImageOutputFormat.Png)
        {
            image.SaveAsPng(output);
        }
        else
        {
            image.SaveAsWebp(output, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
        }

        return output.ToArray();
    }

    public static Image<Rgba32> Decode(ReadOnlySpan<byte> data, CompressedTextureHeader header)
    {
        var payload = data.Slice(header.PayloadOffset, header.PayloadLength);

        switch (header.DataFormat)
        {
            case GodotDataFormat.Png:
            case GodotDataFormat.Webp:
                // ImageSharp handles both containers; Godot only wraps them.
                return Image.Load<Rgba32>(payload.ToArray());

            case GodotDataFormat.BasisUniversal:
                throw new GdexException(
                    "Basis Universal textures are not supported (no target game uses them)");

            case GodotDataFormat.Image:
                return DecodeRaw(payload, header);

            default:
                throw new GdexException($"unknown texture data format {(int)header.DataFormat}");
        }
    }

    private static Image<Rgba32> DecodeRaw(ReadOnlySpan<byte> payload, CompressedTextureHeader header)
    {
        int storedWidth = Math.Max(header.StoredWidth, 1);
        int storedHeight = Math.Max(header.StoredHeight, 1);

        Image<Rgba32> image = TryMapBlockFormat(header.Format, out var compression)
            ? DecodeBlockCompressed(payload, storedWidth, storedHeight, compression)
            : DecodeUncompressed(payload, storedWidth, storedHeight, header.Format);

        // The payload is block-aligned; trim back to the real image size.
        if (header.Width < storedWidth || header.Height < storedHeight)
        {
            int cropWidth = Math.Clamp(header.Width, 1, storedWidth);
            int cropHeight = Math.Clamp(header.Height, 1, storedHeight);
            image.Mutate(context => context.Crop(new Rectangle(0, 0, cropWidth, cropHeight)));
        }

        return image;
    }

    private static Image<Rgba32> DecodeBlockCompressed(
        ReadOnlySpan<byte> payload, int width, int height, CompressionFormat compression)
    {
        var decoder = new BcDecoder();
        ColorRgba32[] pixels;
        try
        {
            pixels = decoder.DecodeRaw(payload.ToArray(), width, height, compression);
        }
        catch (Exception ex)
        {
            throw new GdexException($"failed to decode {compression} block data: {ex.Message}");
        }

        var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                int rowStart = y * width;
                for (int x = 0; x < row.Length; x++)
                {
                    var pixel = pixels[rowStart + x];
                    row[x] = new Rgba32(pixel.r, pixel.g, pixel.b, pixel.a);
                }
            }
        });

        return image;
    }

    private static Image<Rgba32> DecodeUncompressed(
        ReadOnlySpan<byte> payload, int width, int height, GodotImageFormat format)
    {
        int bytesPerPixel = BytesPerPixel(format);

        long required = (long)width * height * bytesPerPixel;
        if (payload.Length < required)
            throw new GdexException(
                $"truncated {format} payload: {payload.Length} bytes, expected {required}");

        // Copied to the heap because a span cannot be captured by the row-accessor delegate.
        byte[] pixels = payload.ToArray();

        var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    row[x] = ReadPixel(pixels, (y * width + x) * bytesPerPixel, format);
                }
            }
        });

        return image;
    }

    private static int BytesPerPixel(GodotImageFormat format) => format switch
    {
        GodotImageFormat.L8 or GodotImageFormat.R8 => 1,
        GodotImageFormat.LA8 or GodotImageFormat.RG8 => 2,
        GodotImageFormat.RGB8 => 3,
        GodotImageFormat.RGBA8 => 4,
        GodotImageFormat.RGBA4444 or GodotImageFormat.RGB565 => 2,
        GodotImageFormat.RH => 2,
        GodotImageFormat.RGH => 4,
        GodotImageFormat.RGBH => 6,
        GodotImageFormat.RGBAH => 8,
        GodotImageFormat.RF => 4,
        GodotImageFormat.RGF => 8,
        GodotImageFormat.RGBF => 12,
        GodotImageFormat.RGBAF => 16,
        GodotImageFormat.RGBE9995 => 4,
        _ => throw new GdexException($"unsupported uncompressed texture format {format}"),
    };

    /// <summary>
    /// Converts one stored pixel to 8-bit RGBA.
    /// </summary>
    /// <remarks>
    /// The float and half-float formats are high dynamic range, so values above 1.0 are clamped
    /// rather than tone-mapped. PNG cannot carry HDR anyway, and a predictable clamp beats an
    /// invented curve for assets a dataset pipeline reads.
    /// </remarks>
    private static Rgba32 ReadPixel(byte[] data, int offset, GodotImageFormat format)
    {
        switch (format)
        {
            case GodotImageFormat.L8:
                return new Rgba32(data[offset], data[offset], data[offset], 255);
            case GodotImageFormat.R8:
                return new Rgba32(data[offset], 0, 0, 255);
            case GodotImageFormat.LA8:
                return new Rgba32(data[offset], data[offset], data[offset], data[offset + 1]);
            case GodotImageFormat.RG8:
                return new Rgba32(data[offset], data[offset + 1], 0, 255);
            case GodotImageFormat.RGB8:
                return new Rgba32(data[offset], data[offset + 1], data[offset + 2], 255);
            case GodotImageFormat.RGBA8:
                return new Rgba32(data[offset], data[offset + 1], data[offset + 2], data[offset + 3]);

            case GodotImageFormat.RGB565:
            {
                ushort packed = BitConverter.ToUInt16(data, offset);
                byte r = (byte)((packed >> 11 & 0x1F) * 255 / 31);
                byte g = (byte)((packed >> 5 & 0x3F) * 255 / 63);
                byte b = (byte)((packed & 0x1F) * 255 / 31);
                return new Rgba32(r, g, b, 255);
            }

            case GodotImageFormat.RGBA4444:
            {
                ushort packed = BitConverter.ToUInt16(data, offset);
                byte r = (byte)((packed >> 12 & 0xF) * 17);
                byte g = (byte)((packed >> 8 & 0xF) * 17);
                byte b = (byte)((packed >> 4 & 0xF) * 17);
                byte a = (byte)((packed & 0xF) * 17);
                return new Rgba32(r, g, b, a);
            }

            case GodotImageFormat.RH:
                return new Rgba32(Half(data, offset), 0, 0, 255);
            case GodotImageFormat.RGH:
                return new Rgba32(Half(data, offset), Half(data, offset + 2), 0, 255);
            case GodotImageFormat.RGBH:
                return new Rgba32(
                    Half(data, offset), Half(data, offset + 2), Half(data, offset + 4), 255);
            case GodotImageFormat.RGBAH:
                return new Rgba32(
                    Half(data, offset), Half(data, offset + 2),
                    Half(data, offset + 4), Half(data, offset + 6));

            case GodotImageFormat.RF:
                return new Rgba32(Single(data, offset), 0, 0, 255);
            case GodotImageFormat.RGF:
                return new Rgba32(Single(data, offset), Single(data, offset + 4), 0, 255);
            case GodotImageFormat.RGBF:
                return new Rgba32(
                    Single(data, offset), Single(data, offset + 4), Single(data, offset + 8), 255);
            case GodotImageFormat.RGBAF:
                return new Rgba32(
                    Single(data, offset), Single(data, offset + 4),
                    Single(data, offset + 8), Single(data, offset + 12));

            case GodotImageFormat.RGBE9995:
            {
                // Shared-exponent format: 9-bit mantissas with a common 5-bit exponent, bias 15,
                // and an implicit 9-bit mantissa scale.
                uint packed = BitConverter.ToUInt32(data, offset);
                int exponent = (int)(packed >> 27 & 0x1F);
                float scale = MathF.Pow(2f, exponent - 15 - 9);
                return new Rgba32(
                    ClampToByte((packed & 0x1FF) * scale),
                    ClampToByte((packed >> 9 & 0x1FF) * scale),
                    ClampToByte((packed >> 18 & 0x1FF) * scale),
                    255);
            }

            default:
                throw new GdexException($"unsupported uncompressed texture format {format}");
        }
    }

    private static byte Half(byte[] data, int offset) =>
        ClampToByte((float)BitConverter.ToHalf(data, offset));

    private static byte Single(byte[] data, int offset) =>
        ClampToByte(BitConverter.ToSingle(data, offset));

    private static byte ClampToByte(float value) =>
        float.IsNaN(value) ? (byte)0 : (byte)Math.Clamp(value * 255f + 0.5f, 0f, 255f);

    private static bool TryMapBlockFormat(GodotImageFormat format, out CompressionFormat compression)
    {
        compression = format switch
        {
            GodotImageFormat.DXT1 => CompressionFormat.Bc1,
            GodotImageFormat.DXT3 => CompressionFormat.Bc2,
            GodotImageFormat.DXT5 => CompressionFormat.Bc3,
            GodotImageFormat.RGTC_R => CompressionFormat.Bc4,
            GodotImageFormat.RGTC_RG => CompressionFormat.Bc5,
            GodotImageFormat.BPTC_RGBA => CompressionFormat.Bc7,
            GodotImageFormat.BPTC_RGBF => CompressionFormat.Bc6S,
            GodotImageFormat.BPTC_RGBFU => CompressionFormat.Bc6U,
            _ => CompressionFormat.Unknown,
        };

        return compression != CompressionFormat.Unknown;
    }

    private static int ReadInt32(ReadOnlySpan<byte> data, int offset) =>
        BitConverter.ToInt32(data.Slice(offset, 4));

    private static int ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        BitConverter.ToUInt16(data.Slice(offset, 2));
}
