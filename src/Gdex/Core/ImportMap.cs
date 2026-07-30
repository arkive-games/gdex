using System.Text.RegularExpressions;

namespace Gdex.Core;

/// <summary>
/// Maps Godot's derived import artifacts back to the source assets they came from.
/// </summary>
/// <remarks>
/// On export, Godot rewrites every asset reference to a hashed file under
/// <c>.godot/imported/</c> — for example <c>images/ui/lock.png</c> becomes
/// <c>.godot/imported/lock.png-f2a3c6….ctex</c>. That name keeps the basename but drops the source
/// directory, so a mirrored export tree cannot be rebuilt from the imported paths alone.
///
/// The <c>.import</c> files supply the missing half. The editor-only <c>[deps]</c> section (with
/// <c>source_file</c>/<c>dest_files</c>) is stripped on export, leaving just <c>[remap]</c> — but the
/// <c>.import</c> file's own path *is* the source path, and its <c>path=</c> / <c>path.&lt;variant&gt;=</c>
/// keys name the derived artifacts. Pairing the two reconstructs the mapping.
///
/// <c>.remap</c> files work identically for scripts (<c>x.gd</c> → <c>x.gdc</c>).
/// </remarks>
public sealed class ImportMap
{
    private static readonly Regex PathKey = new(
        """^\s*path(?:\.[A-Za-z0-9_]+)?\s*=\s*"([^"]+)"\s*$""",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private readonly Dictionary<string, string> _derivedToSource;

    private ImportMap(Dictionary<string, string> derivedToSource) => _derivedToSource = derivedToSource;

    public static ImportMap Empty { get; } = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public int Count => _derivedToSource.Count;

    /// <summary>The source asset a derived artifact came from, or <c>null</c> when unknown.</summary>
    public string? SourceOf(string derivedPath) =>
        _derivedToSource.TryGetValue(PckReader.NormalisePath(derivedPath), out var source) ? source : null;

    /// <summary>
    /// Builds the map from every <c>.import</c>/<c>.remap</c> entry in a pack.
    /// <paramref name="readText"/> supplies an entry's contents.
    /// </summary>
    public static ImportMap Build(IEnumerable<PckEntry> entries, Func<PckEntry, string> readText)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (!IsDescriptor(entry.Path)) continue;

            // "images/ui/lock.png.import" -> "images/ui/lock.png"
            string source = entry.Path[..entry.Path.LastIndexOf('.')];

            string text;
            try { text = readText(entry); }
            catch (GdexException) { continue; } // an unreadable descriptor must not sink the export

            foreach (var match in PathKey.Matches(text).Cast<Match>())
                map[PckReader.NormalisePath(match.Groups[1].Value)] = source;
        }

        return new ImportMap(map);
    }

    public static bool IsDescriptor(string path) =>
        path.EndsWith(".import", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".remap", StringComparison.OrdinalIgnoreCase);
}
