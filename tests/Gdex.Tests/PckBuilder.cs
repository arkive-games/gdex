using System.Text;
using Gdex.Core;

namespace Gdex.Tests;

/// <summary>
/// Builds synthetic Godot packs in memory so the reader can be tested without a game installed.
/// </summary>
/// <remarks>
/// Mirrors the layout upstream's <c>pck_packer.cpp</c> writes: magic, format version, engine version,
/// flags, files base, then (for format 3) a directory pointer, then sixteen reserved words.
/// </remarks>
public static class PckBuilder
{
    public sealed record Entry(string Path, byte[] Data, uint Flags = 0);

    /// <summary>
    /// Writes a pack.
    /// </summary>
    /// <param name="formatVersion">2 places the directory after the header; 3 points at it.</param>
    /// <param name="relativeFileBase">
    /// Sets <c>PACK_REL_FILEBASE</c>, making entry offsets relative to the files base rather than
    /// absolute.
    /// </param>
    /// <param name="fileBasePadding">Bytes of padding before the file data, exercising a non-zero base.</param>
    /// <param name="embedInHost">Wraps the pack in a host payload with the trailing footer Godot uses.</param>
    public static byte[] Build(
        IEnumerable<Entry> entries,
        int formatVersion = 3,
        bool relativeFileBase = true,
        int fileBasePadding = 16,
        bool embedInHost = false,
        uint extraPackFlags = 0)
    {
        var items = entries.ToList();
        uint packFlags = extraPackFlags | (relativeFileBase ? PckReader.RelFileBase : 0u);

        using var body = new MemoryStream();
        var writer = new BinaryWriter(body, Encoding.UTF8);

        writer.Write(PckReader.Magic);
        writer.Write(formatVersion);
        writer.Write(4); // engine major
        writer.Write(5); // engine minor
        writer.Write(1); // engine patch
        writer.Write(packFlags);

        long fileBaseField = body.Position;
        writer.Write(0L); // files base, patched below

        long directoryField = 0;
        if (formatVersion >= 3)
        {
            directoryField = body.Position;
            writer.Write(0L); // directory offset, patched below
        }

        for (int i = 0; i < 16; i++) writer.Write(0u); // reserved

        // Format 2 stores the directory immediately after the reserved words, ahead of the data.
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        long fileBase;

        if (formatVersion == 2)
        {
            long directoryStart = body.Position;
            WriteDirectory(writer, items, _ => 0); // sized placeholder
            fileBase = body.Position + fileBasePadding;

            writer.Write(new byte[fileBasePadding]);
            foreach (var item in items)
            {
                offsets[item.Path] = body.Position;
                writer.Write(item.Data);
            }

            body.Position = directoryStart;
            WriteDirectory(writer, items, path => Resolve(offsets[path], fileBase, relativeFileBase));
        }
        else
        {
            fileBase = body.Position + fileBasePadding;
            writer.Write(new byte[fileBasePadding]);

            foreach (var item in items)
            {
                offsets[item.Path] = body.Position;
                writer.Write(item.Data);
            }

            long directoryStart = body.Position;
            WriteDirectory(writer, items, path => Resolve(offsets[path], fileBase, relativeFileBase));

            body.Position = directoryField;
            writer.Write(directoryStart);
        }

        body.Position = fileBaseField;
        writer.Write(fileBase);
        writer.Flush();

        byte[] pack = body.ToArray();
        if (!embedInHost) return pack;

        // Embedded layout: [host bytes][pack][u64 pack length][magic].
        using var host = new MemoryStream();
        var hostWriter = new BinaryWriter(host, Encoding.UTF8);
        hostWriter.Write(Encoding.ASCII.GetBytes("MZ-not-really-an-executable"));
        hostWriter.Write(pack);
        hostWriter.Write((long)pack.Length);
        hostWriter.Write(PckReader.Magic);
        hostWriter.Flush();
        return host.ToArray();
    }

    private static long Resolve(long absoluteOffset, long fileBase, bool relativeFileBase) =>
        relativeFileBase ? absoluteOffset - fileBase : absoluteOffset;

    private static void WriteDirectory(
        BinaryWriter writer, List<Entry> items, Func<string, long> offsetOf)
    {
        writer.Write(items.Count);

        foreach (var item in items)
        {
            byte[] path = Encoding.UTF8.GetBytes(item.Path);

            // Godot pads the stored path with NULs to a 4-byte boundary.
            int padded = (path.Length + 3) / 4 * 4;
            writer.Write(padded);
            writer.Write(path);
            writer.Write(new byte[padded - path.Length]);

            writer.Write(offsetOf(item.Path));
            writer.Write((long)item.Data.Length);
            writer.Write(new byte[16]); // md5, unused by the reader
            writer.Write(item.Flags);
        }
    }
}
