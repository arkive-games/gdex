using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gdex.Config;

namespace Gdex.Games;

/// <summary>
/// Runs a game's model miner, isolating it in a child process and learning from its crashes.
/// </summary>
/// <remarks>
/// Mining executes code from the game's own assembly. Some of that code reaches Godot's native entry
/// points, which are only bound inside the game executable; touching them terminates the process with
/// an access violation that no <c>catch</c> can intercept. Two consequences shape this class:
/// <list type="bullet">
/// <item>
/// Mining runs out-of-process, so the worst case is a reported non-zero exit rather than a dead
/// <c>serve</c>/<c>mcp</c> session.
/// </item>
/// <item>
/// The offending types cannot be identified without running them, so they are discovered by crashing.
/// The child records what it is about to attempt in a progress file; when it dies, that file names the
/// culprit, which is added to a skip list and the child is re-run. This converges in as many attempts
/// as there are hostile types, and self-heals when a game patch introduces new ones.
/// </item>
/// </list>
/// </remarks>
public static class ModelMiner
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Upper bound on crash-and-learn attempts, so a pathological build cannot spin forever.</summary>
    private const int MaxAttempts = 64;

    /// <summary>Mines in this process. Only the isolated child should call this.</summary>
    public static JsonObject MineInProcess(
        ModelsConfig config, ISet<string> skip, string? progressPath, TextWriter? log = null) =>
        config.Kind.ToLowerInvariant() switch
        {
            "sts2" => Sts2Models.Mine(config, skip, progressPath, log),
            "" => throw new GdexException("profile's models config has no 'kind'"),
            _ => throw new GdexException($"unknown models kind '{config.Kind}' (supported: sts2)"),
        };

    /// <summary>
    /// Mines in a child process, retrying with a growing skip list until it completes.
    /// </summary>
    public static string MineIsolated(string profileName, string? configPath, TextWriter? log = null)
    {
        string executable = Environment.ProcessPath
                            ?? throw new GdexException("cannot determine the gdex executable path");

        string workDirectory = Path.Combine(Path.GetTempPath(), $"gdex-models-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDirectory);

        string skipPath = Path.Combine(workDirectory, "skip.txt");
        string progressPath = Path.Combine(workDirectory, "progress.txt");
        var skip = new List<string>();

        try
        {
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                File.WriteAllLines(skipPath, skip);
                File.WriteAllText(progressPath, "");

                var (exitCode, stdout, stderr) = RunChild(
                    executable, profileName, configPath, skipPath, progressPath);

                if (!string.IsNullOrWhiteSpace(stderr)) log?.WriteLine(stderr.TrimEnd());

                if (exitCode == 0)
                {
                    if (string.IsNullOrWhiteSpace(stdout))
                        throw new GdexException("model mining produced no output");

                    if (skip.Count > 0)
                    {
                        log?.WriteLine(
                            $"mined in {attempt} attempt(s); {skip.Count} type(s) skipped as hostile " +
                            "(see \"limitations\" in the output)");
                    }

                    return stdout;
                }

                string culprit = File.Exists(progressPath) ? File.ReadAllText(progressPath).Trim() : "";

                // A non-zero exit with a clean progress file is an ordinary error, not a crash: the
                // child already reported it on stderr, so there is nothing to learn and retrying
                // would loop.
                if (culprit.Length == 0)
                    throw new GdexException($"model mining failed (child exit code {exitCode})");

                if (skip.Contains(culprit))
                {
                    throw new GdexException(
                        $"model mining cannot make progress: '{culprit}' still crashes the child " +
                        "even though it is already skipped");
                }

                log?.WriteLine($"attempt {attempt}: child crashed on {culprit} - skipping and retrying");
                skip.Add(culprit);
            }

            throw new GdexException(
                $"model mining did not converge after {MaxAttempts} attempts ({skip.Count} types skipped)");
        }
        finally
        {
            try { Directory.Delete(workDirectory, recursive: true); }
            catch (IOException) { /* a leftover temp directory is not worth failing the run over */ }
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunChild(
        string executable, string profileName, string? configPath, string skipPath, string progressPath)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };

        startInfo.ArgumentList.Add("models");
        startInfo.ArgumentList.Add("--profile");
        startInfo.ArgumentList.Add(profileName);
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            startInfo.ArgumentList.Add("--config");
            startInfo.ArgumentList.Add(configPath);
        }

        startInfo.ArgumentList.Add("--in-process");
        startInfo.ArgumentList.Add("--skip-file");
        startInfo.ArgumentList.Add(skipPath);
        startInfo.ArgumentList.Add("--progress-file");
        startInfo.ArgumentList.Add(progressPath);

        using var process = Process.Start(startInfo)
                            ?? throw new GdexException("failed to start the model-mining child process");

        // Read both pipes before waiting, or a large payload fills a buffer and deadlocks.
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();

        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    /// <summary>Writes a mined dataset to <c>models.json</c> under the export root.</summary>
    public static string Write(string json, string outputRoot)
    {
        Directory.CreateDirectory(outputRoot);
        string path = Path.Combine(outputRoot, "models.json");
        File.WriteAllText(path, json);
        return path;
    }

    public static string Serialize(JsonObject models) => models.ToJsonString(Indented);

    public static HashSet<string> ReadSkipFile(string? path) =>
        path is not null && File.Exists(path)
            ? new HashSet<string>(
                File.ReadAllLines(path).Select(line => line.Trim()).Where(line => line.Length > 0),
                StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
}
