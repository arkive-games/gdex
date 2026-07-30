using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Gdex.Config;
using Gdex.Core;
using Gdex.Games;

namespace Gdex.Mcp;

/// <summary>
/// The MCP tool surface. Every tool but <c>profiles</c> takes a profile name, so one server covers
/// every configured game.
/// </summary>
[McpServerToolType]
public sealed class GdexMcpTools(ProfilesConfig config, PackManager packs)
{
    [McpServerTool(Name = "profiles")]
    [Description("List configured game profiles (use these names as the 'profile' argument of every other tool).")]
    public string Profiles() =>
        new JsonArray([.. config.Names.Select(name => (JsonNode)new JsonObject
        {
            ["name"] = name,
            ["pck"] = config.Profiles[name].Pck,
        })]).ToJsonString();

    [McpServerTool(Name = "pack_info")]
    [Description("Report a pack's format version, Godot version, flags and file count.")]
    public string PackInfo([Description("Game profile name")] string profile)
    {
        var pack = packs.Mount(profile);
        return new JsonObject
        {
            ["pck"] = pack.PackPath,
            ["formatVersion"] = pack.Directory.FormatVersion,
            ["godotVersion"] = pack.Directory.GodotVersion,
            ["relativeFileBase"] = pack.Directory.RelativeFileBase,
            ["fileCount"] = pack.Entries.Count,
            ["encryptedFileCount"] = pack.Entries.Count(e => e.Encrypted),
        }.ToJsonString();
    }

    [McpServerTool(Name = "list_dir")]
    [Description("List children of a virtual pack directory. Directories end with '/'.")]
    public string ListDir(
        [Description("Game profile name")] string profile,
        [Description("Virtual directory path; empty string for the root")] string path = "")
    {
        var pack = packs.Mount(profile);
        return string.Join("\n", VfsQuery.ListDirectory(pack.Entries, path).Select(child => child.Name));
    }

    [McpServerTool(Name = "search_paths")]
    [Description("Search all virtual paths of a game (case-insensitive substring, glob with * or ?, or regex). Returns matches plus total count.")]
    public string SearchPaths(
        [Description("Game profile name")] string profile,
        [Description("Substring, glob, or regex pattern")] string pattern,
        [Description("Interpret pattern as regex")] bool regex = false,
        [Description("Max matches returned")] int limit = 200)
    {
        var pack = packs.Mount(profile);
        var result = VfsQuery.Search(pack.Entries, pattern, regex, limit);
        return $"total: {result.TotalMatches}\n" + string.Join("\n", result.Paths);
    }

    [McpServerTool(Name = "preview_asset")]
    [Description("Read one asset. Godot scenes and resources (.tscn/.tres/.json) come back as text; binary formats come back as JSON describing them.")]
    public string PreviewAsset(
        [Description("Game profile name")] string profile,
        [Description("Virtual asset path; a missing extension is guessed")] string asset,
        // Lower than the CLI default: tool results land in an agent's context window.
        [Description("Truncate output beyond this many bytes")] int maxBytes = 100_000)
    {
        var pack = packs.Mount(profile);
        return AssetOps.Preview(pack, asset, maxBytes);
    }

    [McpServerTool(Name = "preview_texture")]
    [Description("Decode a texture asset to a PNG file on disk and return the file path (read the file to view it).")]
    public string PreviewTexture(
        [Description("Game profile name")] string profile,
        [Description("Virtual asset path of the texture")] string asset,
        [Description("PNG output file path; default: a temp file")] string? outPath = null)
    {
        var pack = packs.Mount(profile);
        return AssetOps.PreviewTexture(pack, asset, outPath);
    }

    [McpServerTool(Name = "export_assets")]
    [Description("Batch export a pack to the profile's outputDir (res:// tree mirrored, textures decoded to PNG). With no 'only', exports the profile's configured exportRoots.")]
    public string ExportAssets(
        [Description("Game profile name")] string profile,
        [Description("Optional list of virtual path prefixes to restrict the export")] string[]? only = null)
    {
        var summary = ExportRunner.Run(packs.Mount(profile), config.Get(profile), only);
        string failures = summary.Failed == 0
            ? ""
            : $"\nfailures ({summary.Failed}):\n" + string.Join("\n", summary.Failures.Take(20));

        return summary + failures;
    }

    [McpServerTool(Name = "mine_models")]
    [Description("Mine the game's managed assembly for its dataset (cards, relics, monsters, …) and return it as JSON. Runs in an isolated child process.")]
    public string MineModels(
        [Description("Game profile name")] string profile,
        [Description("Also write the result to <outputDir>/models.json")] bool write = false)
    {
        var gameProfile = config.Get(profile);
        if (gameProfile.Models is null)
            throw new GdexException($"profile '{profile}' has no 'models' section to mine");

        string json = ModelMiner.MineIsolated(profile, config.SourcePath);

        if (!write) return json;

        string path = ModelMiner.Write(json, gameProfile.OutputDir);
        return $"models: {json.Length:N0} bytes -> {path}";
    }
}

public static class McpHost
{
    public static async Task<int> RunAsync(ProfilesConfig config, CancellationToken cancellationToken)
    {
        var builder = Host.CreateApplicationBuilder();

        // stdout carries the MCP protocol, so every log line must go to stderr.
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton<PackManager>();
        builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<GdexMcpTools>();

        await builder.Build().RunAsync(cancellationToken);
        return 0;
    }
}
