using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gdex.Config;

/// <summary>Optional per-game model mining: reflecting a shipped managed assembly for its data.</summary>
public sealed class ModelsConfig
{
    /// <summary>Which game-specific miner to run. Currently only <c>sts2</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>Directory holding the game assembly and its dependencies.</summary>
    public string AssemblyDir { get; set; } = "";

    /// <summary>File name of the assembly to reflect, inside <see cref="AssemblyDir"/>.</summary>
    public string Assembly { get; set; } = "";
}

/// <summary>One game.</summary>
public sealed class Profile
{
    /// <summary>The <c>.pck</c>, or an executable with a pack embedded in it.</summary>
    public string Pck { get; set; } = "";

    /// <summary>Root that <c>export</c> writes its tree into.</summary>
    public string OutputDir { get; set; } = "";

    /// <summary>Virtual-path prefixes to export; empty means the whole pack.</summary>
    public List<string> ExportRoots { get; set; } = [];

    /// <summary>Overrides <see cref="Core.OutputPaths.DefaultExcludedExtensions"/> when set.</summary>
    public List<string>? ExcludeExtensions { get; set; }

    /// <summary>
    /// Encoding for textures that must be decoded: <c>webp</c> (default, lossless) or <c>png</c>.
    /// Payloads Godot merely wrapped are always passed through in their stored encoding regardless.
    /// </summary>
    public string? TextureFormat { get; set; }

    /// <summary>Optional managed-assembly mining step.</summary>
    public ModelsConfig? Models { get; set; }

    /// <summary>Optional JSON file whose contents are copied into the export's <c>meta.json</c>.</summary>
    public string? VersionFile { get; set; }

    public Formats.ImageOutputFormat ParseTextureFormat() =>
        (TextureFormat ?? "webp").ToLowerInvariant() switch
        {
            "webp" or "" => Formats.ImageOutputFormat.Webp,
            "png" => Formats.ImageOutputFormat.Png,
            _ => throw new GdexException(
                $"unknown textureFormat '{TextureFormat}' (supported: webp, png)"),
        };
}

/// <summary>The <c>profiles.json</c> document.</summary>
public sealed class ProfilesConfig
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public Dictionary<string, Profile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public string SourcePath { get; private set; } = "";

    public IEnumerable<string> Names => Profiles.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

    public Profile Get(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new GdexException("no profile given: pass --profile <name>");

        if (!Profiles.TryGetValue(name, out var profile))
            throw new GdexException(
                $"unknown profile '{name}'; {SourcePath} defines: {string.Join(", ", Names)}");

        if (string.IsNullOrWhiteSpace(profile.Pck))
            throw new GdexException($"profile '{name}' has no 'pck' path");

        return profile;
    }

    /// <summary>
    /// Loads the config. Resolution order, first match wins: <paramref name="explicitPath"/>, the
    /// <c>GDEX_PROFILES</c> environment variable, <c>./profiles.json</c>, then a
    /// <c>profiles.json</c> beside the executable — so an installed binary works from any directory.
    /// </summary>
    public static ProfilesConfig Load(string? explicitPath = null)
    {
        string path = Resolve(explicitPath);

        ProfilesConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<ProfilesConfig>(File.ReadAllText(path), Options);
        }
        catch (JsonException ex)
        {
            throw new GdexException($"{path} is not valid JSON: {ex.Message}");
        }

        if (config is null)
            throw new GdexException($"{path} is empty");

        config.SourcePath = path;
        return config;
    }

    private static string Resolve(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath)
                ? explicitPath
                : throw new GdexException($"config not found: {explicitPath}");
        }

        string? fromEnvironment = Environment.GetEnvironmentVariable("GDEX_PROFILES");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return File.Exists(fromEnvironment)
                ? fromEnvironment
                : throw new GdexException($"GDEX_PROFILES points at a missing file: {fromEnvironment}");
        }

        string local = Path.Combine(Directory.GetCurrentDirectory(), "profiles.json");
        if (File.Exists(local)) return local;

        string beside = Path.Combine(AppContext.BaseDirectory, "profiles.json");
        if (File.Exists(beside)) return beside;

        throw new GdexException(
            "no profiles.json found. Copy profiles.example.json to profiles.json, or set GDEX_PROFILES / pass --config.");
    }
}
