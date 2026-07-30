using Gdex.Core;

namespace Gdex.Tests;

public class VfsQueryTests
{
    private static readonly PckEntry[] Entries =
    [
        Entry("images/ui/lock.png", 100),
        Entry("images/ui/unlock.png", 200),
        Entry("images/cards/abrasive.webp", 300),
        Entry("localization/eng/cards.json", 400),
        Entry("project.binary", 500),
    ];

    private static PckEntry Entry(string path, long size) => new(path, 0, size, new byte[16], 0);

    [Fact]
    public void ListsRootChildrenAsDirectoriesAndFiles()
    {
        var children = VfsQuery.ListDirectory(Entries, "");

        Assert.Equal(
            ["images/", "localization/", "project.binary"],
            children.Select(child => child.Name));

        Assert.True(children[0].IsDirectory);
        Assert.False(children[^1].IsDirectory);
        Assert.Equal(500, children[^1].Size);
    }

    [Fact]
    public void ListsNestedDirectory()
    {
        var children = VfsQuery.ListDirectory(Entries, "images");
        Assert.Equal(["cards/", "ui/"], children.Select(child => child.Name));
    }

    [Fact]
    public void ListsLeafDirectoryFiles()
    {
        var children = VfsQuery.ListDirectory(Entries, "images/ui");

        Assert.Equal(["lock.png", "unlock.png"], children.Select(child => child.Name));
        Assert.All(children, child => Assert.False(child.IsDirectory));
    }

    [Theory]
    [InlineData("images")]
    [InlineData("images/")]
    [InlineData("res://images")]
    [InlineData("/images/")]
    public void AcceptsEquivalentDirectorySpellings(string directory) =>
        Assert.Equal(["cards/", "ui/"], VfsQuery.ListDirectory(Entries, directory).Select(c => c.Name));

    [Fact]
    public void ReturnsNothingForAnUnknownDirectory() =>
        Assert.Empty(VfsQuery.ListDirectory(Entries, "does/not/exist"));

    [Fact]
    public void SearchesBySubstringCaseInsensitively()
    {
        var result = VfsQuery.Search(Entries, "ABRASIVE");

        Assert.Equal(1, result.TotalMatches);
        Assert.Equal("images/cards/abrasive.webp", result.Paths[0]);
    }

    [Fact]
    public void SearchesByGlob()
    {
        var result = VfsQuery.Search(Entries, "images/ui/*.png");

        Assert.Equal(2, result.TotalMatches);
        Assert.DoesNotContain("images/cards/abrasive.webp", result.Paths);
    }

    [Fact]
    public void SearchesByRegex()
    {
        var result = VfsQuery.Search(Entries, @"\.(json|webp)$", regex: true);
        Assert.Equal(2, result.TotalMatches);
    }

    /// <summary>The cap limits what is returned, not what is counted, so callers can tell they truncated.</summary>
    [Fact]
    public void ReportsTotalMatchesBeyondTheLimit()
    {
        var result = VfsQuery.Search(Entries, "images", limit: 1);

        Assert.Single(result.Paths);
        Assert.Equal(3, result.TotalMatches);
    }

    [Fact]
    public void ReportsAnInvalidRegexAsAUserError()
    {
        var error = Assert.Throws<GdexException>(() => VfsQuery.Search(Entries, "([unclosed", regex: true));
        Assert.Contains("invalid regex", error.Message);
    }
}
