using Gdex.Core;

namespace Gdex.Tests;

public class OutputPathsTests
{
    private static readonly HashSet<string> NoExclusions = new(StringComparer.OrdinalIgnoreCase);

    private static PckEntry Entry(string path, uint flags = 0) => new(path, 0, 10, new byte[16], flags);

    private static ImportMap MapOf(params (string Descriptor, string Derived)[] pairs)
    {
        var entries = pairs.Select(pair => Entry(pair.Descriptor)).ToList();
        var byPath = pairs.ToDictionary(
            pair => pair.Descriptor,
            pair => $"[remap]\n\nimporter=\"texture\"\npath=\"res://{pair.Derived}\"\n");

        return ImportMap.Build(entries, entry => byPath[entry.Path]);
    }

    [Fact]
    public void MirrorsTextAssetsVerbatim()
    {
        var plan = OutputPaths.Plan(Entry("localization/eng/cards.json"), ImportMap.Empty, NoExclusions);

        Assert.Equal(ExportKind.Text, plan.Kind);
        Assert.Equal("localization/eng/cards.json", plan.RelativePath);
    }

    /// <summary>
    /// The one deliberate departure from mirroring: a derived artifact is written at the source path
    /// its <c>.import</c> descriptor identifies, not under Godot's hashed import cache.
    /// </summary>
    [Fact]
    public void PlacesDerivedTexturesAtTheirSourcePath()
    {
        var map = MapOf(("images/ui/lock.png.import", ".godot/imported/lock.png-abc123.ctex"));
        var plan = OutputPaths.Plan(
            Entry(".godot/imported/lock.png-abc123.ctex"), map, NoExclusions);

        Assert.Equal(ExportKind.Texture, plan.Kind);
        Assert.Equal("images/ui/lock.png", plan.RelativePath);
    }

    [Fact]
    public void PlacesPlatformVariantsOfOneSourceAtTheSamePath()
    {
        var map = MapOf(
            ("images/bg.png.import", ".godot/imported/bg.png-abc123.bptc.ctex"),
            ("images/other.png.import", ".godot/imported/other.png-def456.s3tc.ctex"));

        var bptc = OutputPaths.Plan(Entry(".godot/imported/bg.png-abc123.bptc.ctex"), map, NoExclusions);
        var s3tc = OutputPaths.Plan(Entry(".godot/imported/other.png-def456.s3tc.ctex"), map, NoExclusions);

        Assert.Equal("images/bg.png", bptc.RelativePath);
        Assert.Equal("images/other.png", s3tc.RelativePath);
    }

    [Fact]
    public void SkipsDerivedArtifactsWithNoDescriptor()
    {
        var plan = OutputPaths.Plan(
            Entry(".godot/imported/orphan.png-abc123.ctex"), ImportMap.Empty, NoExclusions);

        Assert.Equal(ExportKind.Skip, plan.Kind);
        Assert.Contains("descriptor", plan.SkipReason);
    }

    [Fact]
    public void SkipsEngineCachesButKeepsTheScriptClassCache()
    {
        var cache = OutputPaths.Plan(Entry(".godot/uid_cache.bin"), ImportMap.Empty, NoExclusions);
        Assert.Equal(ExportKind.Skip, cache.Kind);

        var classes = OutputPaths.Plan(
            Entry(".godot/global_script_class_cache.cfg"), ImportMap.Empty, NoExclusions);
        Assert.NotEqual(ExportKind.Skip, classes.Kind);
    }

    [Fact]
    public void SkipsEncryptedEntries()
    {
        var plan = OutputPaths.Plan(
            Entry("data/secret.json", PckReader.FileEncrypted), ImportMap.Empty, NoExclusions);

        Assert.Equal(ExportKind.Skip, plan.Kind);
        Assert.Equal("encrypted", plan.SkipReason);
    }

    [Fact]
    public void SkipsExcludedExtensions()
    {
        var plan = OutputPaths.Plan(
            Entry("audio/music.bank"), ImportMap.Empty, OutputPaths.DefaultExcludedExtensions);

        Assert.Equal(ExportKind.Skip, plan.Kind);
    }

    /// <summary>.dpitex is a compressed binary resource, not a GST2 texture, so it is copied.</summary>
    [Fact]
    public void TreatsDpiTexturesAsRawRatherThanTextures()
    {
        var map = MapOf(("images/logo.svg.import", ".godot/imported/logo.svg-abc123.dpitex"));
        var plan = OutputPaths.Plan(Entry(".godot/imported/logo.svg-abc123.dpitex"), map, NoExclusions);

        Assert.Equal(ExportKind.Raw, plan.Kind);
    }

    [Theory]
    [InlineData("images/ui/lock.png", ".webp", "images/ui/lock.webp")]
    [InlineData("lock.png", ".png", "lock.png")]
    [InlineData("a/b/c.svg", ".webp", "a/b/c.webp")]
    public void ReplacesExtensions(string path, string extension, string expected) =>
        Assert.Equal(expected, OutputPaths.ReplaceExtension(path, extension));

    /// <summary>
    /// Pack paths are attacker-controlled data. A traversal sequence must be refused rather than
    /// allowed to write outside the export root.
    /// </summary>
    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("nested/../../escaped.txt")]
    public void RefusesToWriteOutsideTheOutputRoot(string relativePath)
    {
        string root = Path.Combine(Path.GetTempPath(), "gdex-tests-root");
        Assert.Throws<GdexException>(() => OutputPaths.Resolve(root, relativePath));
    }

    [Fact]
    public void ResolvesPathsInsideTheOutputRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "gdex-tests-root");
        string resolved = OutputPaths.Resolve(root, "images/ui/lock.webp");

        Assert.StartsWith(Path.GetFullPath(root), resolved);
        Assert.EndsWith("lock.webp", resolved);
    }
}
