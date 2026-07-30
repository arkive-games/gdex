using System.Text;

namespace Gdex.Formats;

/// <summary>
/// Decodes Godot's <c>.image</c> blob (<c>GDIM</c>) — a length-prefixed format name followed by the
/// encoded image bytes, which are already a standard PNG or WebP stream.
/// </summary>
/// <remarks>
/// Layout: <c>"GDIM"</c>, a <c>u32</c> name length, that many bytes of format name (e.g. <c>png</c>),
/// then the payload verbatim. Used for assets the engine loads as raw images, such as mouse cursors.
/// </remarks>
public static class GodotImage
{
    private static readonly byte[] MagicBytes = "GDIM"u8.ToArray();

    public static bool LooksLikeGodotImage(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[..4].SequenceEqual(MagicBytes);

    /// <summary>Extracts the embedded image bytes and the format name Godot recorded.</summary>
    public static (string Format, byte[] Payload) Extract(ReadOnlySpan<byte> data)
    {
        if (!LooksLikeGodotImage(data))
            throw new GdexException("not a Godot image blob: missing the GDIM magic");

        int nameLength = BitConverter.ToInt32(data.Slice(4, 4));
        if (nameLength is < 0 or > 32 || 8 + nameLength > data.Length)
            throw new GdexException($"GDIM blob declares an implausible format-name length ({nameLength})");

        string format = Encoding.ASCII.GetString(data.Slice(8, nameLength));
        byte[] payload = data[(8 + nameLength)..].ToArray();
        return (format, payload);
    }

    /// <summary>Converts a <c>GDIM</c> blob to PNG bytes.</summary>
    public static byte[] ToPng(ReadOnlySpan<byte> data)
    {
        var (format, payload) = Extract(data);

        // Already PNG: hand back the payload untouched rather than re-encoding it.
        if (format.Equals("png", StringComparison.OrdinalIgnoreCase)) return payload;

        using var image = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(payload);
        return CompressedTexture.Encode(image, ImageOutputFormat.Png);
    }

    /// <summary>
    /// Converts a <c>GDIM</c> blob to an image file, passing the payload through when its stored
    /// encoding is already a standard container.
    /// </summary>
    public static (byte[] Bytes, string Extension) ToImageFile(
        ReadOnlySpan<byte> data, ImageOutputFormat preferred = ImageOutputFormat.Webp)
    {
        var (format, payload) = Extract(data);

        if (format.Equals("png", StringComparison.OrdinalIgnoreCase)) return (payload, ".png");
        if (format.Equals("webp", StringComparison.OrdinalIgnoreCase)) return (payload, ".webp");

        using var image = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(payload);
        return (CompressedTexture.Encode(image, preferred),
                preferred == ImageOutputFormat.Png ? ".png" : ".webp");
    }
}
