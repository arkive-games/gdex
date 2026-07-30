using System.Text.Json.Nodes;
using Gdex.Config;
using Gdex.Core;
using Gdex.Games;

namespace Gdex.Serve;

/// <summary>
/// A JSON-lines request/response server on stdin/stdout covering every configured profile.
/// </summary>
/// <remarks>
/// One process serves all games: packs mount lazily on first use and stay cached, so a caller can
/// interleave requests across games without paying the mount cost repeatedly.
/// </remarks>
public sealed class ServeLoop(ProfilesConfig config)
{
    private readonly PackManager _packs = new(config);
    private bool _shutdown;

    public int Run(TextReader input, TextWriter output)
    {
        var handler = new RequestHandler(Execute);

        output.WriteLine("""{"ok":true,"result":"gdex serve ready - one JSON request per line"}""");
        output.Flush();

        while (!_shutdown && input.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            output.WriteLine(handler.Handle(line));
            output.Flush();
        }

        _packs.Dispose();
        return 0;
    }

    private JsonNode? Execute(string command, string? profileName, JsonNode? args)
    {
        if (command == "shutdown")
        {
            _shutdown = true;
            return JsonValue.Create("bye");
        }

        if (command == "profiles")
        {
            return new JsonArray([.. config.Names.Select(name => (JsonNode)new JsonObject
            {
                ["name"] = name,
                ["pck"] = config.Profiles[name].Pck,
            })]);
        }

        if (profileName is null)
            throw new GdexException($"command '{command}' requires 'profile'");

        var pack = _packs.Mount(profileName);

        return command switch
        {
            "info" => Info(pack),

            "list" => new JsonArray([.. VfsQuery
                .ListDirectory(pack.Entries, Text(args, "path") ?? "")
                .Select(child => (JsonNode)new JsonObject
                {
                    ["name"] = child.Name,
                    ["dir"] = child.IsDirectory,
                    ["size"] = child.Size,
                })]),

            "search" => Search(pack, args),

            "preview" => JsonValue.Create(AssetOps.Preview(
                pack,
                Text(args, "asset") ?? throw new GdexException("'asset' is required"),
                Number(args, "maxBytes") ?? 100_000)),

            "preview-texture" => JsonValue.Create(AssetOps.PreviewTexture(
                pack,
                Text(args, "asset") ?? throw new GdexException("'asset' is required"),
                Text(args, "out"))),

            "export" => Export(pack, config.Get(profileName), args),

            "models" => JsonNode.Parse(
                ModelMiner.MineIsolated(profileName, config.SourcePath)),

            _ => throw new GdexException(
                $"unknown command '{command}'. Commands: profiles, info, list, search, preview, " +
                "preview-texture, export, models, shutdown."),
        };
    }

    private static JsonNode Info(PckFile pack) => new JsonObject
    {
        ["pck"] = pack.PackPath,
        ["formatVersion"] = pack.Directory.FormatVersion,
        ["godotVersion"] = pack.Directory.GodotVersion,
        ["packFlags"] = pack.Directory.PackFlags,
        ["relativeFileBase"] = pack.Directory.RelativeFileBase,
        ["fileCount"] = pack.Entries.Count,
        ["encryptedFileCount"] = pack.Entries.Count(e => e.Encrypted),
    };

    private static JsonNode Search(PckFile pack, JsonNode? args)
    {
        var result = VfsQuery.Search(
            pack.Entries,
            Text(args, "pattern") ?? throw new GdexException("'pattern' is required"),
            args?["regex"]?.GetValue<bool>() ?? false,
            Number(args, "limit") ?? 200);

        return new JsonObject
        {
            ["total"] = result.TotalMatches,
            ["matches"] = new JsonArray([.. result.Paths.Select(p => (JsonNode)JsonValue.Create(p))]),
        };
    }

    private static JsonNode Export(PckFile pack, Profile profile, JsonNode? args)
    {
        var only = args?["only"] is JsonArray array
            ? array.Select(node => node!.GetValue<string>()).ToList()
            : null;

        var summary = ExportRunner.Run(pack, profile, only);

        return new JsonObject
        {
            ["text"] = summary.Text,
            ["textures"] = summary.Textures,
            ["images"] = summary.Images,
            ["raw"] = summary.Raw,
            ["skipped"] = summary.Skipped,
            ["failed"] = summary.Failed,
            ["failures"] = new JsonArray(
                [.. summary.Failures.Take(50).Select(f => (JsonNode)JsonValue.Create(f))]),
            ["outputRoot"] = summary.OutputRoot,
        };
    }

    private static string? Text(JsonNode? args, string key) => args?[key]?.GetValue<string>();
    private static int? Number(JsonNode? args, string key) => args?[key]?.GetValue<int>();
}
