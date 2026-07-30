using System.Text.RegularExpressions;

namespace Gdex.Core;

/// <summary>One entry in a directory listing. Directories carry a trailing slash in <see cref="Name"/>.</summary>
public sealed record VfsChild(string Name, bool IsDirectory, long Size);

/// <summary>A capped search result, plus how many matches existed in total.</summary>
public sealed record VfsSearchResult(IReadOnlyList<string> Paths, int TotalMatches);

/// <summary>
/// Directory and search queries over a flat list of virtual paths. Pure — operates on strings, so
/// the whole query surface is unit-testable without a pack.
/// </summary>
public static class VfsQuery
{
    /// <summary>
    /// Lists the immediate children of <paramref name="directory"/> (use <c>""</c> for the root).
    /// Directories are collapsed to a single entry with a trailing slash and a size of -1.
    /// </summary>
    public static IReadOnlyList<VfsChild> ListDirectory(IEnumerable<PckEntry> entries, string directory)
    {
        string prefix = Normalise(directory);
        if (prefix.Length > 0) prefix += "/";

        var directories = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<VfsChild>();

        foreach (var entry in entries)
        {
            if (prefix.Length > 0 && !entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string remainder = entry.Path[prefix.Length..];
            if (remainder.Length == 0) continue;

            int slash = remainder.IndexOf('/');
            if (slash < 0)
                files.Add(new VfsChild(remainder, false, entry.Size));
            else
                directories.Add(remainder[..slash]);
        }

        var result = new List<VfsChild>(directories.Count + files.Count);
        result.AddRange(directories.Select(name => new VfsChild(name + "/", true, -1)));
        result.AddRange(files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>
    /// Finds paths matching <paramref name="pattern"/> — a case-insensitive substring by default,
    /// a glob when it contains <c>*</c> or <c>?</c>, or a regex when <paramref name="regex"/> is set.
    /// </summary>
    public static VfsSearchResult Search(
        IEnumerable<PckEntry> entries, string pattern, bool regex = false, int limit = 200)
    {
        Func<string, bool> matches;

        if (regex)
        {
            Regex compiled;
            try
            {
                compiled = new Regex(pattern, RegexOptions.IgnoreCase);
            }
            catch (ArgumentException ex)
            {
                throw new GdexException($"invalid regex '{pattern}': {ex.Message}");
            }

            matches = path => compiled.IsMatch(path);
        }
        else if (pattern.Contains('*') || pattern.Contains('?'))
        {
            var glob = new Regex(
                "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase);
            matches = path => glob.IsMatch(path);
        }
        else
        {
            matches = path => path.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }

        var hits = new List<string>();
        int total = 0;

        foreach (var entry in entries)
        {
            if (!matches(entry.Path)) continue;
            total++;
            if (hits.Count < limit) hits.Add(entry.Path);
        }

        return new VfsSearchResult(hits, total);
    }

    private static string Normalise(string directory) =>
        PckReader.NormalisePath(directory).TrimEnd('/');
}
