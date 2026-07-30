using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gdex.Config;
using Gdex.Formats;

namespace Gdex.Core;

/// <summary>Counts and failures from one export run.</summary>
public sealed record ExportSummary(
    int Text,
    int Textures,
    int Images,
    int Raw,
    int Skipped,
    IReadOnlyList<string> Failures,
    string OutputRoot)
{
    public int Failed => Failures.Count;

    public override string ToString() =>
        $"exported: {Text} text, {Textures} textures, {Images} images, {Raw} raw, " +
        $"{Skipped} skipped, {Failed} failed -> {OutputRoot}";
}

/// <summary>
/// Batch export: mirrors the pack's <c>res://</c> tree to disk, decoding textures on the way.
/// </summary>
/// <remarks>
/// The layout is a hard contract — a downstream dataset pipeline reads it — so it mirrors virtual
/// paths verbatim, with one deliberate exception documented on <see cref="OutputPaths"/>: derived
/// artifacts from <c>.godot/imported/</c> are written back at their source paths as PNG.
///
/// A single unreadable asset must never sink a 15,000-file run, so per-entry failures are collected
/// and reported rather than thrown; the caller turns a non-empty failure list into a non-zero exit.
/// </remarks>
public static class ExportRunner
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static ExportSummary Run(
        PckFile pack, Profile profile, IReadOnlyList<string>? only = null, TextWriter? log = null)
    {
        string outputRoot = string.IsNullOrWhiteSpace(profile.OutputDir)
            ? throw new GdexException("profile has no 'outputDir'")
            : Path.GetFullPath(profile.OutputDir);

        string resourceRoot = Path.Combine(outputRoot, "res");
        Directory.CreateDirectory(resourceRoot);

        var excluded = profile.ExcludeExtensions is { Count: > 0 }
            ? new HashSet<string>(profile.ExcludeExtensions, StringComparer.OrdinalIgnoreCase)
            : OutputPaths.DefaultExcludedExtensions;

        var textureFormat = profile.ParseTextureFormat();

        // Descriptors first: the import map is needed before any derived artifact can be placed.
        log?.WriteLine("building the import map...");
        var importMap = ImportMap.Build(
            pack.Entries.Where(e => ImportMap.IsDescriptor(e.Path)),
            entry => Encoding.UTF8.GetString(pack.Read(entry)));
        log?.WriteLine($"import map: {importMap.Count} derived artifacts resolved to source paths");

        var roots = (only is { Count: > 0 } ? only : profile.ExportRoots)
            .Select(PckReader.NormalisePath)
            .Where(root => root.Length > 0)
            .ToList();

        var selected = pack.Entries
            .Where(entry => roots.Count == 0 || MatchesAnyRoot(entry, importMap, roots))
            .ToList();

        int text = 0, textures = 0, images = 0, raw = 0, skipped = 0;
        var failures = new ConcurrentBag<string>();

        // Texture decoding dominates the wall clock (BC7 on multi-megapixel atlases), so entries are
        // converted in parallel; PckFile serialises the reads internally.
        Parallel.ForEach(selected, entry =>
        {
            var plan = OutputPaths.Plan(entry, importMap, excluded);
            if (plan.Kind == ExportKind.Skip || plan.RelativePath is null)
            {
                Interlocked.Increment(ref skipped);
                return;
            }

            try
            {
                string relativePath = plan.RelativePath;

                // Image kinds decide their own extension: a WebP or PNG payload that Godot merely
                // wrapped is written through unchanged, so the file must carry that encoding's name.
                if (plan.Kind is ExportKind.Texture or ExportKind.Image)
                {
                    var (bytes, extension) = plan.Kind == ExportKind.Texture
                        ? CompressedTexture.ToImageFile(pack.Read(entry), textureFormat)
                        : GodotImage.ToImageFile(pack.Read(entry), textureFormat);

                    string imagePath = OutputPaths.Resolve(
                        resourceRoot, OutputPaths.ReplaceExtension(relativePath, extension));
                    Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
                    File.WriteAllBytes(imagePath, bytes);

                    if (plan.Kind == ExportKind.Texture) Interlocked.Increment(ref textures);
                    else Interlocked.Increment(ref images);
                    return;
                }

                string destination = OutputPaths.Resolve(resourceRoot, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                switch (plan.Kind)
                {
                    case ExportKind.Text:
                        File.WriteAllBytes(destination, pack.Read(entry));
                        Interlocked.Increment(ref text);
                        break;

                    default:
                        File.WriteAllBytes(destination, pack.Read(entry));
                        Interlocked.Increment(ref raw);
                        break;
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{entry.Path}: {ex.Message}");
            }
        });

        WriteIndex(pack, outputRoot);
        WriteMeta(pack, profile, outputRoot);

        return new ExportSummary(
            text, textures, images, raw, skipped, failures.OrderBy(f => f).ToList(), outputRoot);
    }

    /// <summary>
    /// Tests an entry against the configured roots. A derived artifact is matched on its *source*
    /// path, so restricting the export to <c>images/</c> still yields the textures those images
    /// were imported into.
    /// </summary>
    private static bool MatchesAnyRoot(PckEntry entry, ImportMap importMap, List<string> roots)
    {
        string candidate = importMap.SourceOf(entry.Path) ?? entry.Path;
        return roots.Any(root => candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Writes the full pack directory, so the pipeline can see everything a pack holds.</summary>
    private static void WriteIndex(PckFile pack, string outputRoot)
    {
        var files = new JsonArray();
        foreach (var entry in pack.Entries.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase))
        {
            files.Add(new JsonObject
            {
                ["path"] = entry.Path,
                ["size"] = entry.Size,
                ["encrypted"] = entry.Encrypted,
            });
        }

        File.WriteAllText(
            Path.Combine(outputRoot, "index.json"),
            JsonSerializer.Serialize(new JsonObject { ["count"] = files.Count, ["files"] = files }, Indented));
    }

    /// <summary>
    /// Writes pack and game version stamps. The game version matters more than it would for a
    /// finished title: an early-access game repacks constantly, and a dataset built from an old
    /// export should be detectable as stale.
    /// </summary>
    private static void WriteMeta(PckFile pack, Profile profile, string outputRoot)
    {
        var meta = new JsonObject
        {
            ["pack"] = new JsonObject
            {
                ["path"] = pack.PackPath,
                ["formatVersion"] = pack.Directory.FormatVersion,
                ["godotVersion"] = pack.Directory.GodotVersion,
                ["packFlags"] = pack.Directory.PackFlags,
                ["relativeFileBase"] = pack.Directory.RelativeFileBase,
                ["fileCount"] = pack.Entries.Count,
            },
            ["exportedAtUtc"] = DateTime.UtcNow.ToString("O"),
        };

        if (!string.IsNullOrWhiteSpace(profile.VersionFile) && File.Exists(profile.VersionFile))
        {
            try
            {
                meta["game"] = JsonNode.Parse(File.ReadAllText(profile.VersionFile));
            }
            catch (JsonException)
            {
                meta["game"] = JsonValue.Create("unparseable version file");
            }
        }

        File.WriteAllText(
            Path.Combine(outputRoot, "meta.json"), JsonSerializer.Serialize(meta, Indented));
    }
}
