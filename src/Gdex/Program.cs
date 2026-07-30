using System.CommandLine;
using Gdex;
using Gdex.Config;
using Gdex.Core;
using Gdex.Formats;
using Gdex.Games;

var configOption = new Option<string?>("--config")
{
    Description = "Path to profiles.json (default: GDEX_PROFILES env, ./profiles.json, exe dir)",
    Recursive = true,
};
var profileOption = new Option<string>("--profile")
{
    Description = "Game profile name from profiles.json",
    Required = true,
};

var root = new RootCommand("gdex - Godot pack export & exploration");
root.Options.Add(configOption);

int Run(Func<int> action)
{
    try { return action(); }
    catch (GdexException e) { Console.Error.WriteLine($"error: {e.Message}"); return 1; }
    catch (Exception e)
    {
        Console.Error.WriteLine($"unexpected error: {e.GetType().Name}: {e.Message}");
        return 1;
    }
}

// ---- profiles --------------------------------------------------------------
var profilesCommand = new Command("profiles", "List the configured game profiles");
profilesCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    Console.WriteLine($"config: {config.SourcePath}");
    foreach (string name in config.Names)
        Console.WriteLine($"  {name,-12} {config.Profiles[name].Pck}");

    return 0;
}));
root.Subcommands.Add(profilesCommand);

// ---- doctor ----------------------------------------------------------------
var doctorCommand = new Command("doctor", "Mount a profile and decode sample assets to verify the setup");
doctorCommand.Options.Add(profileOption);
doctorCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    string profileName = parse.GetValue(profileOption)!;
    var profile = config.Get(profileName);
    using var packs = new PackManager(config);

    Console.WriteLine($"profile:  {profileName}");
    Console.WriteLine($"pck:      {profile.Pck}");

    var pack = packs.Mount(profileName);
    var directory = pack.Directory;
    Console.WriteLine($"mounted:  pck v{directory.FormatVersion}, Godot {directory.GodotVersion}, " +
                      $"{pack.Entries.Count:N0} files");
    Console.WriteLine($"flags:    0x{directory.PackFlags:x} " +
                      $"(relativeFileBase={directory.RelativeFileBase}, " +
                      $"dirEncrypted={directory.DirectoryEncrypted})");
    Console.WriteLine($"encrypted files: {pack.Entries.Count(e => e.Encrypted)}");

    int failures = 0;

    // Text probe: Godot ships scenes and resources as text, so these should read cleanly.
    foreach (var probe in pack.Entries
                 .Where(e => e.Path.EndsWith(".tres", StringComparison.OrdinalIgnoreCase) ||
                             e.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                 .OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                 .Take(2))
    {
        try
        {
            string preview = AssetOps.Preview(pack, probe.Path, 4096);
            Console.WriteLine($"text ok:  {probe.Path} ({preview.Length:N0} chars)");
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine($"text FAILED: {probe.Path}: {e.Message}");
        }
    }

    // Texture probe: one asset per storage/pixel-format pair actually present, so every decode path
    // the pack exercises gets covered rather than whichever happens to sort first.
    var byFormat = new Dictionary<string, PckEntry>(StringComparer.Ordinal);
    foreach (var entry in pack.Entries.Where(e =>
                 e.Path.EndsWith(".ctex", StringComparison.OrdinalIgnoreCase)))
    {
        try
        {
            var header = CompressedTexture.ParseHeader(pack.Read(entry, 64));
            byFormat.TryAdd($"{header.DataFormat}/{header.Format}", entry);
        }
        catch (GdexException)
        {
            // A malformed header surfaces through the full decode probe below.
        }
    }

    if (byFormat.Count == 0) Console.WriteLine("no textures found to probe");

    foreach (var (key, entry) in byFormat.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        try
        {
            var header = CompressedTexture.ParseHeader(pack.Read(entry, 64));
            byte[] png = CompressedTexture.ToPng(pack.Read(entry));
            Console.WriteLine($"tex ok:   {key,-26} {header.Width}x{header.Height} " +
                              $"-> {png.Length:N0} B png  ({Path.GetFileName(entry.Path)})");
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine($"tex FAILED: {key}: {e.Message}");
        }
    }

    Console.WriteLine(failures == 0 ? "doctor: OK" : $"doctor: {failures} probe(s) failed");
    return failures == 0 ? 0 : 1;
}));
root.Subcommands.Add(doctorCommand);

// ---- list ------------------------------------------------------------------
var listPathArgument = new Argument<string>("path")
{
    Description = "Virtual directory ('' = root)",
    DefaultValueFactory = _ => "",
};
var listCommand = new Command("list", "List the children of a virtual directory");
listCommand.Options.Add(profileOption);
listCommand.Arguments.Add(listPathArgument);
listCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    using var packs = new PackManager(config);
    var pack = packs.Mount(parse.GetValue(profileOption)!);

    foreach (var child in VfsQuery.ListDirectory(pack.Entries, parse.GetValue(listPathArgument)!))
        Console.WriteLine(child.IsDirectory ? child.Name : $"{child.Name}  ({child.Size:N0} B)");

    return 0;
}));
root.Subcommands.Add(listCommand);

// ---- search ----------------------------------------------------------------
var patternArgument = new Argument<string>("pattern")
{
    Description = "Substring, glob with * or ?, or a regex with --regex",
};
var regexOption = new Option<bool>("--regex") { Description = "Treat the pattern as a regex" };
var limitOption = new Option<int>("--limit")
{
    Description = "Maximum results to print",
    DefaultValueFactory = _ => 200,
};
var searchCommand = new Command("search", "Search every virtual path in the pack");
searchCommand.Options.Add(profileOption);
searchCommand.Options.Add(regexOption);
searchCommand.Options.Add(limitOption);
searchCommand.Arguments.Add(patternArgument);
searchCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    using var packs = new PackManager(config);
    var pack = packs.Mount(parse.GetValue(profileOption)!);

    var result = VfsQuery.Search(
        pack.Entries,
        parse.GetValue(patternArgument)!,
        parse.GetValue(regexOption),
        parse.GetValue(limitOption));

    foreach (string path in result.Paths) Console.WriteLine(path);

    if (result.TotalMatches > result.Paths.Count)
    {
        Console.Error.WriteLine(
            $"({result.Paths.Count} of {result.TotalMatches} matches shown - raise --limit)");
    }

    return 0;
}));
root.Subcommands.Add(searchCommand);

// ---- preview ---------------------------------------------------------------
var assetArgument = new Argument<string>("asset") { Description = "Virtual asset path" };
var maxBytesOption = new Option<int>("--max-bytes")
{
    Description = "Truncate the output beyond this many bytes",
    DefaultValueFactory = _ => 100_000,
};
var previewCommand = new Command("preview", "Print an asset: text verbatim, binary formats as JSON");
previewCommand.Options.Add(profileOption);
previewCommand.Options.Add(maxBytesOption);
previewCommand.Arguments.Add(assetArgument);
previewCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    using var packs = new PackManager(config);
    var pack = packs.Mount(parse.GetValue(profileOption)!);
    Console.WriteLine(AssetOps.Preview(
        pack, parse.GetValue(assetArgument)!, parse.GetValue(maxBytesOption)));
    return 0;
}));
root.Subcommands.Add(previewCommand);

// ---- preview-texture -------------------------------------------------------
var textureAssetArgument = new Argument<string>("asset")
{
    Description = "Virtual path of a texture asset",
};
var outOption = new Option<string?>("--out") { Description = "PNG output path (default: a temp file)" };
var previewTextureCommand = new Command("preview-texture", "Decode a texture asset to a PNG file");
previewTextureCommand.Options.Add(profileOption);
previewTextureCommand.Options.Add(outOption);
previewTextureCommand.Arguments.Add(textureAssetArgument);
previewTextureCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    using var packs = new PackManager(config);
    var pack = packs.Mount(parse.GetValue(profileOption)!);
    Console.WriteLine(AssetOps.PreviewTexture(
        pack, parse.GetValue(textureAssetArgument)!, parse.GetValue(outOption)));
    return 0;
}));
root.Subcommands.Add(previewTextureCommand);

// ---- export ----------------------------------------------------------------
var onlyOption = new Option<string[]>("--only")
{
    Description = "Export only these virtual path prefixes (default: the profile's exportRoots)",
    AllowMultipleArgumentsPerToken = true,
};
var exportCommand = new Command("export", "Export the pack to the profile's outputDir");
exportCommand.Options.Add(profileOption);
exportCommand.Options.Add(onlyOption);
exportCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    string profileName = parse.GetValue(profileOption)!;
    var profile = config.Get(profileName);
    using var packs = new PackManager(config);

    var summary = ExportRunner.Run(
        packs.Mount(profileName), profile, parse.GetValue(onlyOption), Console.Error);

    Console.WriteLine(summary);

    if (summary.Failed > 0)
    {
        Console.Error.WriteLine($"{summary.Failed} asset(s) failed:");
        foreach (string failure in summary.Failures.Take(20)) Console.Error.WriteLine($"  {failure}");
        if (summary.Failed > 20) Console.Error.WriteLine($"  ... and {summary.Failed - 20} more");
    }

    return summary.Failed > 0 ? 1 : 0;
}));
root.Subcommands.Add(exportCommand);

// ---- models ----------------------------------------------------------------
var inProcessOption = new Option<bool>("--in-process")
{
    Description = "Mine in this process instead of spawning an isolated child (internal)",
};
var modelsOutOption = new Option<string?>("--out")
{
    Description = "Write the dataset here (default: <outputDir>/models.json)",
};
var skipFileOption = new Option<string?>("--skip-file")
{
    Description = "Types whose static initializer is known to crash the runtime (internal)",
};
var progressFileOption = new Option<string?>("--progress-file")
{
    Description = "Where the child records the operation it is attempting, for crash attribution (internal)",
};
var modelsCommand = new Command(
    "models", "Mine the game's managed assembly for its dataset (models.json)");
modelsCommand.Options.Add(profileOption);
modelsCommand.Options.Add(inProcessOption);
modelsCommand.Options.Add(modelsOutOption);
modelsCommand.Options.Add(skipFileOption);
modelsCommand.Options.Add(progressFileOption);
modelsCommand.SetAction(parse => Run(() =>
{
    var config = ProfilesConfig.Load(parse.GetValue(configOption));
    string profileName = parse.GetValue(profileOption)!;
    var profile = config.Get(profileName);

    if (profile.Models is null)
        throw new GdexException($"profile '{profileName}' has no 'models' section to mine");

    // The isolated child writes the dataset to stdout; the parent decides where it lands.
    if (parse.GetValue(inProcessOption))
    {
        var mined = ModelMiner.MineInProcess(
            profile.Models,
            ModelMiner.ReadSkipFile(parse.GetValue(skipFileOption)),
            parse.GetValue(progressFileOption),
            Console.Error);

        Console.Out.Write(ModelMiner.Serialize(mined));
        return 0;
    }

    string json = ModelMiner.MineIsolated(profileName, config.SourcePath, Console.Error);
    string destination = parse.GetValue(modelsOutOption)
                         ?? Path.Combine(profile.OutputDir, "models.json");

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
    File.WriteAllText(destination, json);
    Console.WriteLine($"models: {json.Length:N0} bytes -> {destination}");
    return 0;
}));
root.Subcommands.Add(modelsCommand);

// ---- serve -----------------------------------------------------------------
var serveCommand = new Command(
    "serve", "JSON-lines request/response server on stdin/stdout (all profiles, lazy mounts)");
serveCommand.SetAction(parse => Run(() =>
    new Gdex.Serve.ServeLoop(ProfilesConfig.Load(parse.GetValue(configOption)))
        .Run(Console.In, Console.Out)));
root.Subcommands.Add(serveCommand);

// ---- mcp -------------------------------------------------------------------
var mcpCommand = new Command(
    "mcp", "MCP stdio server exposing the pack tools for every profile");
mcpCommand.SetAction((parse, cancellationToken) =>
{
    try
    {
        return Gdex.Mcp.McpHost.RunAsync(ProfilesConfig.Load(parse.GetValue(configOption)), cancellationToken);
    }
    catch (GdexException e)
    {
        Console.Error.WriteLine($"error: {e.Message}");
        return Task.FromResult(1);
    }
});
root.Subcommands.Add(mcpCommand);

return root.Parse(args).Invoke();
