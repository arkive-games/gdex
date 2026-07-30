namespace Gdex.Core;

/// <summary>How an entry should be turned into a file on disk.</summary>
public enum ExportKind
{
    /// <summary>A compressed texture (<c>.ctex</c>) to decode to PNG.</summary>
    Texture,

    /// <summary>A Godot image blob (<c>.image</c>, <c>GDIM</c>) to decode to PNG.</summary>
    Image,

    /// <summary>Already text (<c>.tres</c>, <c>.tscn</c>, <c>.json</c>, …) — copy verbatim.</summary>
    Text,

    /// <summary>Anything else — copy verbatim.</summary>
    Raw,

    /// <summary>Deliberately not exported.</summary>
    Skip,
}

/// <summary>What to do with one pack entry: the on-disk relative path and the conversion to apply.</summary>
public sealed record ExportPlan(ExportKind Kind, string? RelativePath, string? SkipReason)
{
    public static ExportPlan Skipped(string reason) => new(ExportKind.Skip, null, reason);
}

/// <summary>
/// Decides where each pack entry lands on disk. Pure — no I/O — so the whole layout contract is
/// unit-testable without a game installed.
/// </summary>
public static class OutputPaths
{
    /// <summary>Text formats Godot ships as-is; no conversion, just a copy.</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tres", ".tscn", ".json", ".md", ".cfg", ".txt", ".csv", ".xml", ".yml", ".yaml",
        ".gdshader", ".gdshaderinc", ".import", ".remap", ".tpsheet", ".spatlas", ".atlas",
        ".godot", ".gdextension",
    };

    /// <summary>
    /// Bulky media that no dataset pipeline reads. Excluded unless a profile asks for it — for
    /// STS2 these three account for ~630 MB of a 1.9 GB pack (fonts and FMOD banks).
    /// </summary>
    public static readonly HashSet<string> DefaultExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".fontdata", ".bank", ".mp3str", ".oggstr", ".sample", ".wav", ".mp3",
    };

    /// <summary>
    /// Plans one entry.
    /// </summary>
    /// <param name="importMap">Resolves derived <c>.godot/imported/</c> artifacts to their sources.</param>
    /// <param name="excludedExtensions">Extensions to skip; pass an empty set to export everything.</param>
    public static ExportPlan Plan(PckEntry entry, ImportMap importMap, ISet<string> excludedExtensions)
    {
        string path = entry.Path;
        string extension = Path.GetExtension(path);

        if (entry.Encrypted)
            return ExportPlan.Skipped("encrypted");

        if (excludedExtensions.Contains(extension))
            return ExportPlan.Skipped($"excluded extension {extension}");

        bool isDerived = path.StartsWith(".godot/imported/", StringComparison.OrdinalIgnoreCase);
        if (isDerived)
        {
            // Derived artifacts are placed at their source path, so the tree mirrors the project
            // rather than Godot's hashed import cache. Without a source we cannot place it at all.
            string? source = importMap.SourceOf(path);
            if (source is null)
                return ExportPlan.Skipped("derived artifact with no .import descriptor");

            // Image kinds keep the source path here; the exporter sets the final extension from
            // whatever the decoder produced, since a passed-through payload keeps its own encoding.
            return new ExportPlan(ClassifyByExtension(extension), source, null);
        }

        // Godot's own caches carry no project information worth mirroring, with one exception:
        // the script class cache names every script class in the project.
        if (path.StartsWith(".godot/", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith("global_script_class_cache.cfg", StringComparison.OrdinalIgnoreCase))
        {
            return ExportPlan.Skipped("engine cache");
        }

        // project.binary is Godot's binary ConfigFile (ECFG). It is the only such file in the packs
        // seen so far and holds project settings no dataset needs, so it is copied rather than
        // decoded — a Variant decoder for one 22 KB file would be speculative work.
        return new ExportPlan(ClassifyByExtension(extension), path, null);
    }

    private static ExportKind ClassifyByExtension(string extension) =>
        extension.ToLowerInvariant() switch
        {
            ".ctex" => ExportKind.Texture,
            ".image" => ExportKind.Image,
            // .dpitex is not a GST2 stream: it is a zstd-compressed binary Godot resource (RSCC)
            // holding DPI variants. Reading it needs a full binary-resource decoder, which one logo
            // file does not justify, so it is copied verbatim.
            _ when TextExtensions.Contains(extension) => ExportKind.Text,
            _ => ExportKind.Raw,
        };

    public static string ReplaceExtension(string path, string newExtension)
    {
        string directory = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        return directory.Length == 0 ? stem + newExtension : $"{directory}/{stem}{newExtension}";
    }

    /// <summary>
    /// Joins a planned relative path onto the export root, refusing anything that would escape it.
    /// Pack paths are attacker-controlled data; a <c>../</c> in one must not write outside the root.
    /// </summary>
    public static string Resolve(string outputRoot, string relativePath)
    {
        string full = Path.GetFullPath(Path.Combine(outputRoot, relativePath));
        string root = Path.GetFullPath(outputRoot);

        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw new GdexException($"refusing to write outside the output root: {relativePath}");

        return full;
    }
}
