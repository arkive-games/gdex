using System.Text;

namespace Gdex.Core;

/// <summary>One file recorded in a pack's directory.</summary>
/// <param name="Path">Virtual path, normalised without the <c>res://</c> prefix.</param>
/// <param name="Offset">Raw offset as stored; resolve through <see cref="PckDirectory.DataOffset"/>.</param>
public sealed record PckEntry(string Path, long Offset, long Size, byte[] Md5, uint Flags)
{
    /// <summary>Godot's per-file <c>PACK_FILE_ENCRYPTED</c>.</summary>
    public bool Encrypted => (Flags & PckReader.FileEncrypted) != 0;
}

/// <summary>A parsed pack directory: the header fields plus every entry.</summary>
public sealed record PckDirectory(
    int FormatVersion,
    int GodotMajor,
    int GodotMinor,
    int GodotPatch,
    uint PackFlags,
    long FileBase,
    IReadOnlyList<PckEntry> Entries)
{
    /// <summary>Godot's <c>PACK_DIR_ENCRYPTED</c>: the directory itself is AES-encrypted.</summary>
    public bool DirectoryEncrypted => (PackFlags & PckReader.DirEncrypted) != 0;

    /// <summary>
    /// Godot's <c>PACK_REL_FILEBASE</c>: entry offsets are relative to <see cref="FileBase"/>
    /// rather than absolute. Getting this wrong shifts every payload by <c>FileBase</c> bytes and
    /// still "reads" plausible-looking data, so it is covered by a dedicated regression test.
    /// </summary>
    public bool RelativeFileBase => (PackFlags & PckReader.RelFileBase) != 0;

    /// <summary>The absolute offset of an entry's payload in the containing stream.</summary>
    public long DataOffset(PckEntry entry) => RelativeFileBase ? FileBase + entry.Offset : entry.Offset;

    public string GodotVersion => $"{GodotMajor}.{GodotMinor}.{GodotPatch}";
}

/// <summary>
/// Parser for Godot's <c>GDPC</c> pack container. Pure: everything works against a
/// <see cref="Stream"/>, so tests drive it with synthetic packs and never need a game.
/// </summary>
/// <remarks>
/// Format versions: 1 = Godot 3, 2 = Godot 4.0-4.3, 3 = Godot 4.4+ (moved the directory to an
/// arbitrary offset recorded in the header, which is why v3 carries a directory pointer and the
/// earlier versions do not).
/// </remarks>
public static class PckReader
{
    public const uint Magic = 0x43504447; // "GDPC" little-endian
    public const uint DirEncrypted = 1 << 0;
    public const uint RelFileBase = 1 << 1;
    public const uint FileEncrypted = 1 << 0;

    /// <summary>Reads the directory of a pack whose header starts at <paramref name="headerStart"/>.</summary>
    public static PckDirectory ReadDirectory(Stream stream, long headerStart = 0)
    {
        var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        stream.Position = headerStart;

        if (reader.ReadUInt32() != Magic)
            throw new GdexException("not a Godot pack: missing the GDPC magic");

        int formatVersion = reader.ReadInt32();
        if (formatVersion is not (2 or 3))
            throw new GdexException(
                $"unsupported pack format version {formatVersion} (this build handles 2 and 3, i.e. Godot 4.x)");

        int major = reader.ReadInt32();
        int minor = reader.ReadInt32();
        int patch = reader.ReadInt32();
        uint packFlags = reader.ReadUInt32();
        long fileBase = reader.ReadInt64();

        if ((packFlags & DirEncrypted) != 0)
            throw new GdexException(
                "the pack directory is encrypted; gdex has no key support (no target game needs it yet)");

        // v3 stores the directory anywhere in the file and points at it here. v2 always places the
        // directory immediately after the 16 reserved words that follow the header.
        long directoryStart;
        if (formatVersion >= 3)
        {
            directoryStart = headerStart + reader.ReadInt64();
        }
        else
        {
            for (int i = 0; i < 16; i++) reader.ReadUInt32(); // reserved
            directoryStart = stream.Position;
        }

        stream.Position = directoryStart;
        int count = reader.ReadInt32();
        if (count < 0)
            throw new GdexException($"pack directory declares a negative file count ({count})");

        var entries = new List<PckEntry>(count);
        for (int i = 0; i < count; i++)
        {
            int pathLength = reader.ReadInt32();
            if (pathLength is < 0 or > 4096)
                throw new GdexException($"pack entry {i} declares an implausible path length ({pathLength})");

            // Godot pads the stored path with NULs up to a 4-byte boundary.
            string path = Encoding.UTF8.GetString(reader.ReadBytes(pathLength)).TrimEnd('\0');
            long offset = reader.ReadInt64();
            long size = reader.ReadInt64();
            byte[] md5 = reader.ReadBytes(16);
            uint flags = reader.ReadUInt32();

            entries.Add(new PckEntry(NormalisePath(path), offset, size, md5, flags));
        }

        return new PckDirectory(formatVersion, major, minor, patch, packFlags, fileBase, entries);
    }

    /// <summary>
    /// Locates the pack header in <paramref name="stream"/>: offset 0 for a standalone
    /// <c>.pck</c>, or via the trailing footer for a pack embedded in an executable.
    /// </summary>
    public static long FindHeaderStart(Stream stream)
    {
        var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        stream.Position = 0;
        if (stream.Length >= 4 && reader.ReadUInt32() == Magic) return 0;

        // Embedded pack: Godot writes [pack][u64 embedded size][u32 magic] at the very end.
        if (stream.Length < 12)
            throw new GdexException("file is too small to be a Godot pack");

        stream.Position = stream.Length - 4;
        if (reader.ReadUInt32() != Magic)
            throw new GdexException(
                "not a Godot pack: no GDPC magic at the start (standalone) or the end (embedded)");

        stream.Position = stream.Length - 12;
        long embeddedSize = reader.ReadInt64();
        long headerStart = stream.Length - 12 - embeddedSize;
        if (headerStart < 0)
            throw new GdexException("embedded pack footer declares a size larger than the file");

        stream.Position = headerStart;
        if (reader.ReadUInt32() != Magic)
            throw new GdexException("embedded pack footer points at a location without the GDPC magic");

        return headerStart;
    }

    /// <summary>Strips the <c>res://</c> prefix so one canonical form is used throughout.</summary>
    public static string NormalisePath(string path)
    {
        const string prefix = "res://";
        string trimmed = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
        return trimmed.Replace('\\', '/').TrimStart('/');
    }
}
