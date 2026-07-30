namespace Gdex.Core;

/// <summary>
/// An open pack: the parsed directory plus payload access. Reads are serialised on one
/// <see cref="FileStream"/>, so a single instance is safe to share across concurrent callers
/// (the <c>serve</c> and <c>mcp</c> frontends both do).
/// </summary>
public sealed class PckFile : IDisposable
{
    private readonly FileStream _stream;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PckEntry> _byPath;

    private PckFile(string packPath, FileStream stream, PckDirectory directory)
    {
        PackPath = packPath;
        _stream = stream;
        Directory = directory;
        _byPath = directory.Entries.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
    }

    public string PackPath { get; }
    public PckDirectory Directory { get; }
    public IReadOnlyList<PckEntry> Entries => Directory.Entries;

    public static PckFile Open(string packPath)
    {
        if (!File.Exists(packPath))
            throw new GdexException($"pack not found: {packPath}");

        var stream = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            long headerStart = PckReader.FindHeaderStart(stream);
            var directory = PckReader.ReadDirectory(stream, headerStart);
            return new PckFile(packPath, stream, directory);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public bool TryGet(string virtualPath, out PckEntry entry) =>
        _byPath.TryGetValue(PckReader.NormalisePath(virtualPath), out entry!);

    public PckEntry Get(string virtualPath) =>
        TryGet(virtualPath, out var entry)
            ? entry
            : throw new GdexException($"no such asset in the pack: {virtualPath}");

    /// <summary>Reads an entry's payload. <paramref name="maxBytes"/> caps a preview read.</summary>
    public byte[] Read(PckEntry entry, int maxBytes = int.MaxValue)
    {
        if (entry.Encrypted)
            throw new GdexException(
                $"{entry.Path} is encrypted; gdex has no key support (no target game needs it yet)");

        int length = (int)Math.Min(entry.Size, maxBytes);
        var buffer = new byte[length];

        lock (_gate)
        {
            _stream.Position = Directory.DataOffset(entry);
            _stream.ReadExactly(buffer, 0, length);
        }

        return buffer;
    }

    public byte[] Read(string virtualPath, int maxBytes = int.MaxValue) => Read(Get(virtualPath), maxBytes);

    public void Dispose() => _stream.Dispose();
}
