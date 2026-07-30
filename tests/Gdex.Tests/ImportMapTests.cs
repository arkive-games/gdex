using Gdex.Core;

namespace Gdex.Tests;

public class ImportMapTests
{
    private static PckEntry Entry(string path) => new(path, 0, 10, new byte[16], 0);

    private static ImportMap Build(Dictionary<string, string> descriptors) =>
        ImportMap.Build(descriptors.Keys.Select(Entry), entry => descriptors[entry.Path]);

    /// <summary>Single-format imports use a bare <c>path=</c> key.</summary>
    [Fact]
    public void MapsASingleFormatImport()
    {
        var map = Build(new Dictionary<string, string>
        {
            ["addons/fmod/icons/bank_icon.svg.import"] = """
                [remap]

                importer="texture"
                type="CompressedTexture2D"
                uid="uid://o2chsr07oeqs"
                path="res://.godot/imported/bank_icon.svg-8de6c7bf.ctex"
                """,
        });

        Assert.Equal(
            "addons/fmod/icons/bank_icon.svg",
            map.SourceOf(".godot/imported/bank_icon.svg-8de6c7bf.ctex"));
    }

    /// <summary>Platform-specific imports use suffixed keys such as <c>path.bptc=</c>.</summary>
    [Fact]
    public void MapsPlatformSuffixedImportKeys()
    {
        var map = Build(new Dictionary<string, string>
        {
            ["animations/backgrounds/main_menu_bottom.png.import"] = """
                [remap]

                importer="texture"
                path.bptc="res://.godot/imported/main_menu_bottom.png-d7d4537c.bptc.ctex"
                path.s3tc="res://.godot/imported/main_menu_bottom.png-d7d4537c.s3tc.ctex"
                metadata={
                "imported_formats": ["s3tc_bptc", "etc2_astc"],
                "vram_texture": true
                }
                """,
        });

        Assert.Equal(2, map.Count);
        Assert.Equal(
            "animations/backgrounds/main_menu_bottom.png",
            map.SourceOf(".godot/imported/main_menu_bottom.png-d7d4537c.bptc.ctex"));
        Assert.Equal(
            "animations/backgrounds/main_menu_bottom.png",
            map.SourceOf(".godot/imported/main_menu_bottom.png-d7d4537c.s3tc.ctex"));
    }

    [Fact]
    public void MapsScriptRemaps()
    {
        var map = Build(new Dictionary<string, string>
        {
            ["src/gdscript/tool.gd.remap"] = """
                [remap]

                path="res://src/gdscript/tool.gdc"
                """,
        });

        Assert.Equal("src/gdscript/tool.gd", map.SourceOf("src/gdscript/tool.gdc"));
    }

    [Fact]
    public void IgnoresNonDescriptorEntries()
    {
        var map = ImportMap.Build([Entry("images/ui/lock.png")], _ => "irrelevant");
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void ReturnsNullForAnUnknownDerivedPath() =>
        Assert.Null(ImportMap.Empty.SourceOf(".godot/imported/whatever.ctex"));

    /// <summary>One unreadable descriptor must not abort building the whole map.</summary>
    [Fact]
    public void SurvivesAnUnreadableDescriptor()
    {
        var entries = new[] { Entry("broken.png.import"), Entry("good.png.import") };

        var map = ImportMap.Build(entries, entry => entry.Path.StartsWith("broken")
            ? throw new GdexException("unreadable")
            : """
              [remap]

              path="res://.godot/imported/good.png-abc.ctex"
              """);

        Assert.Equal("good.png", map.SourceOf(".godot/imported/good.png-abc.ctex"));
    }

    [Theory]
    [InlineData("images/lock.png.import", true)]
    [InlineData("src/tool.gd.remap", true)]
    [InlineData("images/lock.png", false)]
    [InlineData("data/cards.json", false)]
    public void IdentifiesDescriptors(string path, bool expected) =>
        Assert.Equal(expected, ImportMap.IsDescriptor(path));
}
