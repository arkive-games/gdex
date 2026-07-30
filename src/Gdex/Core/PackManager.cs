using Gdex.Config;

namespace Gdex.Core;

/// <summary>
/// Opens and caches one pack per profile, so a single process serves every configured game.
/// </summary>
/// <remarks>
/// Every operation takes a profile name and mounts lazily on first use, which is what lets the
/// long-lived <c>serve</c> and <c>mcp</c> frontends cover all games without opening packs they are
/// never asked about. A failed mount is not cached: a fixed path or a game that finished installing
/// should work on the next call rather than requiring a restart.
/// </remarks>
public sealed class PackManager(ProfilesConfig config) : IDisposable
{
    private readonly Dictionary<string, PckFile> _mounted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public ProfilesConfig Config { get; } = config;

    public Profile Profile(string profileName) => Config.Get(profileName);

    /// <summary>The pack for a profile, mounting it if this is the first request.</summary>
    public PckFile Mount(string profileName)
    {
        var profile = Config.Get(profileName);

        lock (_gate)
        {
            if (_mounted.TryGetValue(profileName, out var cached)) return cached;
        }

        // Opened outside the lock: mounting a multi-gigabyte pack should not block other profiles.
        var opened = PckFile.Open(profile.Pck);

        lock (_gate)
        {
            if (_mounted.TryGetValue(profileName, out var raced))
            {
                opened.Dispose();
                return raced;
            }

            _mounted[profileName] = opened;
            return opened;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var pack in _mounted.Values) pack.Dispose();
            _mounted.Clear();
        }
    }
}
