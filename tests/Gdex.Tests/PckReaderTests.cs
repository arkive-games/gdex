using System.Text;
using Gdex.Core;

namespace Gdex.Tests;

public class PckReaderTests
{
    private static readonly PckBuilder.Entry[] SampleEntries =
    [
        new("images/ui/lock.png", Encoding.UTF8.GetBytes("FIRST-PAYLOAD")),
        new("data/cards.json", Encoding.UTF8.GetBytes("{\"second\":true}")),
        new("deep/nested/dir/notes.md", Encoding.UTF8.GetBytes("# third")),
    ];

    private static byte[] Read(PckDirectory directory, Stream stream, PckEntry entry)
    {
        stream.Position = directory.DataOffset(entry);
        var buffer = new byte[entry.Size];
        stream.ReadExactly(buffer);
        return buffer;
    }

    [Fact]
    public void ReadsHeaderFields()
    {
        using var stream = new MemoryStream(PckBuilder.Build(SampleEntries));
        var directory = PckReader.ReadDirectory(stream);

        Assert.Equal(3, directory.FormatVersion);
        Assert.Equal("4.5.1", directory.GodotVersion);
        Assert.True(directory.RelativeFileBase);
        Assert.False(directory.DirectoryEncrypted);
        Assert.Equal(3, directory.Entries.Count);
    }

    /// <summary>
    /// The regression test that matters most. <c>PACK_REL_FILEBASE</c> is set unconditionally by
    /// modern Godot, and ignoring it shifts every payload by the files base — which still reads
    /// plausible-looking bytes instead of failing, so only a content assertion catches it.
    /// </summary>
    [Fact]
    public void ResolvesOffsetsRelativeToFileBase()
    {
        using var stream = new MemoryStream(
            PckBuilder.Build(SampleEntries, relativeFileBase: true, fileBasePadding: 112));
        var directory = PckReader.ReadDirectory(stream);

        Assert.True(directory.RelativeFileBase);
        Assert.NotEqual(0, directory.FileBase);

        foreach (var (entry, expected) in directory.Entries.Zip(SampleEntries))
            Assert.Equal(expected.Data, Read(directory, stream, entry));
    }

    [Fact]
    public void ResolvesAbsoluteOffsetsWhenFlagIsClear()
    {
        using var stream = new MemoryStream(
            PckBuilder.Build(SampleEntries, relativeFileBase: false, fileBasePadding: 64));
        var directory = PckReader.ReadDirectory(stream);

        Assert.False(directory.RelativeFileBase);

        foreach (var (entry, expected) in directory.Entries.Zip(SampleEntries))
            Assert.Equal(expected.Data, Read(directory, stream, entry));
    }

    [Fact]
    public void ReadsFormatVersionTwoWhereDirectoryPrecedesData()
    {
        using var stream = new MemoryStream(PckBuilder.Build(SampleEntries, formatVersion: 2));
        var directory = PckReader.ReadDirectory(stream);

        Assert.Equal(2, directory.FormatVersion);
        Assert.Equal(3, directory.Entries.Count);

        foreach (var (entry, expected) in directory.Entries.Zip(SampleEntries))
            Assert.Equal(expected.Data, Read(directory, stream, entry));
    }

    [Fact]
    public void FindsPackEmbeddedInAHostExecutable()
    {
        using var stream = new MemoryStream(PckBuilder.Build(SampleEntries, embedInHost: true));

        long headerStart = PckReader.FindHeaderStart(stream);
        Assert.True(headerStart > 0);

        var directory = PckReader.ReadDirectory(stream, headerStart);
        Assert.Equal(3, directory.Entries.Count);
    }

    [Fact]
    public void FindsHeaderAtOffsetZeroForAStandalonePack()
    {
        using var stream = new MemoryStream(PckBuilder.Build(SampleEntries));
        Assert.Equal(0, PckReader.FindHeaderStart(stream));
    }

    [Fact]
    public void RejectsAFileThatIsNotAPack()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("this is not a Godot pack at all"));
        Assert.Throws<GdexException>(() => PckReader.FindHeaderStart(stream));
    }

    [Fact]
    public void RejectsAnUnsupportedFormatVersion()
    {
        using var stream = new MemoryStream(PckBuilder.Build(SampleEntries, formatVersion: 99));
        var error = Assert.Throws<GdexException>(() => PckReader.ReadDirectory(stream));
        Assert.Contains("99", error.Message);
    }

    [Fact]
    public void RejectsAnEncryptedDirectoryWithAClearMessage()
    {
        using var stream = new MemoryStream(
            PckBuilder.Build(SampleEntries, extraPackFlags: PckReader.DirEncrypted));

        var error = Assert.Throws<GdexException>(() => PckReader.ReadDirectory(stream));
        Assert.Contains("encrypted", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FlagsPerFileEncryption()
    {
        var entries = new PckBuilder.Entry[]
        {
            new("plain.txt", Encoding.UTF8.GetBytes("plain")),
            new("secret.txt", Encoding.UTF8.GetBytes("cipher"), PckReader.FileEncrypted),
        };

        using var stream = new MemoryStream(PckBuilder.Build(entries));
        var directory = PckReader.ReadDirectory(stream);

        Assert.False(directory.Entries[0].Encrypted);
        Assert.True(directory.Entries[1].Encrypted);
    }

    [Theory]
    [InlineData("res://images/ui/lock.png", "images/ui/lock.png")]
    [InlineData("images/ui/lock.png", "images/ui/lock.png")]
    [InlineData("res://", "")]
    [InlineData("images\\ui\\lock.png", "images/ui/lock.png")]
    [InlineData("/images/lock.png", "images/lock.png")]
    public void NormalisesPaths(string input, string expected) =>
        Assert.Equal(expected, PckReader.NormalisePath(input));

    /// <summary>Godot 4.4 dropped the res:// prefix from stored paths; both forms must resolve.</summary>
    [Fact]
    public void ReadsPathsStoredWithTheResPrefix()
    {
        var entries = new[] { new PckBuilder.Entry("res://data/cards.json", Encoding.UTF8.GetBytes("[]")) };
        using var stream = new MemoryStream(PckBuilder.Build(entries));

        var directory = PckReader.ReadDirectory(stream);
        Assert.Equal("data/cards.json", directory.Entries[0].Path);
    }
}
