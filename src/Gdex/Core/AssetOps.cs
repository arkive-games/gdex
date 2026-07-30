using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gdex.Formats;

namespace Gdex.Core;

/// <summary>Single-asset operations shared by every frontend (CLI, <c>serve</c>, <c>mcp</c>).</summary>
public static class AssetOps
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Renders one asset for reading. Godot ships scenes and resources as text, so those come back
    /// verbatim; binary formats are summarised as JSON describing what they hold.
    /// </summary>
    public static string Preview(PckFile pack, string virtualPath, int maxBytes = 100_000)
    {
        var entry = ResolveEntry(pack, virtualPath);
        byte[] data = pack.Read(entry, Math.Max(maxBytes, 64));

        if (CompressedTexture.LooksLikeCompressedTexture(data))
        {
            var header = CompressedTexture.ParseHeader(data);
            return JsonSerializer.Serialize(new JsonObject
            {
                ["path"] = entry.Path,
                ["kind"] = "CompressedTexture2D",
                ["size"] = entry.Size,
                ["width"] = header.Width,
                ["height"] = header.Height,
                ["storedWidth"] = header.StoredWidth,
                ["storedHeight"] = header.StoredHeight,
                ["dataFormat"] = header.DataFormat.ToString(),
                ["imageFormat"] = header.Format.ToString(),
                ["mipmaps"] = header.MipmapCount,
                ["hint"] = "use preview-texture / preview_texture to decode this to PNG",
            }, Indented);
        }

        if (GodotImage.LooksLikeGodotImage(data))
        {
            var (format, payload) = GodotImage.Extract(data);
            return JsonSerializer.Serialize(new JsonObject
            {
                ["path"] = entry.Path,
                ["kind"] = "Image",
                ["size"] = entry.Size,
                ["format"] = format,
                ["payloadBytes"] = payload.Length,
                ["hint"] = "use preview-texture / preview_texture to decode this to PNG",
            }, Indented);
        }

        if (LooksLikeText(data))
        {
            string text = Encoding.UTF8.GetString(data);
            return entry.Size > data.Length
                ? text + $"\n\n... truncated at {data.Length} of {entry.Size} bytes"
                : text;
        }

        return JsonSerializer.Serialize(new JsonObject
        {
            ["path"] = entry.Path,
            ["kind"] = "binary",
            ["size"] = entry.Size,
            ["head"] = Convert.ToHexString(data.AsSpan(0, Math.Min(64, data.Length))),
        }, Indented);
    }

    /// <summary>Decodes a texture asset to a PNG on disk and returns the path written.</summary>
    public static string PreviewTexture(PckFile pack, string virtualPath, string? outputPath)
    {
        var entry = ResolveEntry(pack, virtualPath);
        byte[] data = pack.Read(entry);

        byte[] png = CompressedTexture.LooksLikeCompressedTexture(data) ? CompressedTexture.ToPng(data)
            : GodotImage.LooksLikeGodotImage(data) ? GodotImage.ToPng(data)
            : throw new GdexException($"{entry.Path} is not a Godot texture or image blob");

        // Collision-free default: two concurrent previews of different assets must not fight over
        // one temp file.
        string target = outputPath ?? Path.Combine(
            Path.GetTempPath(),
            $"gdex-{Path.GetFileNameWithoutExtension(entry.Path)}-{Guid.NewGuid():N}.png");

        string? directory = Path.GetDirectoryName(Path.GetFullPath(target));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        File.WriteAllBytes(target, png);
        return target;
    }

    /// <summary>
    /// Finds an entry, retrying with the common Godot extensions when the caller omitted one.
    /// </summary>
    private static PckEntry ResolveEntry(PckFile pack, string virtualPath)
    {
        if (pack.TryGet(virtualPath, out var entry)) return entry;

        foreach (string extension in new[] { ".tres", ".tscn", ".json", ".ctex", ".png", ".import" })
        {
            if (pack.TryGet(virtualPath + extension, out var guessed)) return guessed;
        }

        throw new GdexException($"no such asset in the pack: {virtualPath}");
    }

    /// <summary>
    /// Heuristic: treat a payload as text when it decodes as UTF-8 with no NUL bytes. Godot's
    /// <c>.tres</c>/<c>.tscn</c>/<c>.json</c> are all plain text, so this covers most of a pack.
    /// </summary>
    private static bool LooksLikeText(ReadOnlySpan<byte> data)
    {
        int sampleLength = Math.Min(data.Length, 4096);
        for (int i = 0; i < sampleLength; i++)
        {
            if (data[i] == 0) return false;
        }

        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data[..sampleLength]);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
