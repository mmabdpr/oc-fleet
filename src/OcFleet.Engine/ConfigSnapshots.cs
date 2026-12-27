using System.Security.Cryptography;
using System.Text;
using OcFleet.Core;

namespace OcFleet.Engine;

/// <summary>Closed reasons a changed fleet config file is not published.</summary>
internal static class ConfigRejection
{
    public const string Invalid = "invalid_config";
    public const string Unreadable = "unreadable";
}

/// <summary>
/// Immutable view of the accepted fleet config for one root. The revision grows
/// by one every time a changed, valid config is published; a rejected edit
/// leaves the revision and the config untouched and reports its reason.
/// </summary>
internal sealed record ConfigSnapshot(int Revision, FleetConfig Config, string? RejectedReason);

/// <summary>Owned write-only sink for config reload observations.</summary>
internal interface IConfigReloadLog
{
    void Reloaded(string root, int revision);

    void Rejected(string root, string reason);
}

/// <summary>
/// Owned lifetime handle for one config pin. Releasing is idempotent so a caller
/// can end a pin early and still dispose its scope safely.
/// </summary>
internal interface IConfigPin : IDisposable
{
    void Release();
}

/// <summary>No-op reload sink for hosts and tests that do not observe reloads.</summary>
internal sealed class NullConfigReloadLog : IConfigReloadLog
{
    public void Reloaded(string root, int revision)
    {
    }

    public void Rejected(string root, string reason)
    {
    }
}

/// <summary>Adapts reload observations to the structured engine log.</summary>
internal sealed class EngineConfigReloadLog(IEngineLogging logging) : IConfigReloadLog
{
    public void Reloaded(string root, int revision) =>
        logging.Log.ConfigReloaded(logging.Log.NewOperation(workspace: root), revision);

    public void Rejected(string root, string reason) =>
        logging.Log.ConfigReloadRejected(logging.Log.NewOperation(workspace: root), reason);
}

/// <summary>
/// Engine-owned per-root config snapshot port over the owned filesystem port.
/// Every read hashes the exact config bytes; an unchanged hash returns the
/// published snapshot, a changed valid file publishes the next revision, and a
/// changed invalid or unreadable file keeps the last good snapshot. Each
/// observed change is logged once, without the raw config text. A root that has
/// never had a good config keeps the cold-start behavior of failing loudly.
/// </summary>
internal sealed class FleetConfigLoader(IFleetFileSystem files, IConfigReloadLog log) : IEngineConfigPort
{
    private const string AbsentKey = "absent";
    private const string UnreadableKey = "unreadable";

    private readonly object _gate = new();
    private readonly Dictionary<string, RootState> _roots = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, PinState> _pins = [with(StringComparer.Ordinal)];

    public FleetConfigLoader(IFleetFileSystem files)
        : this(files, new NullConfigReloadLog())
    {
    }

    public FleetConfig Load(string root) => Snapshot(root).Config;

    public ConfigSnapshot Snapshot(string root)
    {
        lock (_gate)
        {
            return _pins.TryGetValue(root, out PinState? pin) ? pin.Resolve() : Refresh(root);
        }
    }

    public IConfigPin Pin(string root)
    {
        lock (_gate)
        {
            if (_pins.TryGetValue(root, out PinState? existing))
            {
                existing.Depth++;
                return new PinScope(this, root);
            }

            PinState created;
            try
            {
                created = new PinState(Refresh(root), null);
            }
            catch (FleetException exception)
            {
                // Cold start with an invalid config: the rejection is pinned too, so
                // every read of this dispatch reports it even if the file is repaired
                // mid-request, and config-independent methods still proceed.
                created = new PinState(null, exception);
            }

            _pins[root] = created;
            return new PinScope(this, root);
        }
    }

    IDisposable IEngineConfigPort.Pin(string root) => Pin(root);

    private void Release(string root)
    {
        lock (_gate)
        {
            PinState pin = _pins[root];
            if (--pin.Depth == 0)
            {
                _pins.Remove(root);
            }
        }
    }

    private ConfigSnapshot Refresh(string root)
    {
        var path = ConfigPath(root);
        _roots.TryGetValue(root, out RootState? state);
        string? text;
        string key;
        try
        {
            (text, key) = ReadConfig(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return RejectUnreadable(root, state, path, exception);
        }

        if (state is not null && state.ObservedKey == key)
        {
            return Current(state);
        }

        if (state?.Good is not null && state.GoodKey == key)
        {
            // The file is back to the bytes already published: no new revision.
            _roots[root] = state with { ObservedKey = key, RejectedReason = null, RejectedDetail = null };
            return state.Good;
        }

        return Publish(root, state, path, text, key);
    }

    private static string ConfigPath(string root) =>
        Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);

    private (string? Text, string Key) ReadConfig(string path)
    {
        var text = ReadText(path);
        var key = text is null ? AbsentKey : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return (text, key);
    }

    private ConfigSnapshot RejectUnreadable(string root, RootState? state, string path, Exception exception) =>
        // Repeated failures of the same kind are one observation, not one per request.
        state?.ObservedKey == UnreadableKey
            ? Current(state)
            : Reject(
                root,
                state,
                UnreadableKey,
                ConfigRejection.Unreadable,
                $"cannot read fleet config {path}: {exception.Message}");

    private ConfigSnapshot Publish(string root, RootState? state, string path, string? text, string key)
    {
        FleetConfig config;
        try
        {
            config = text is null ? FleetConfig.Defaults(files) : FleetConfig.Parse(text, path, files);
        }
        catch (FleetException exception)
        {
            return Reject(root, state, key, ConfigRejection.Invalid, exception.Message);
        }

        var revision = (state?.Good?.Revision ?? 0) + 1;
        var published = new RootState(key, new ConfigSnapshot(revision, config, null), null, null, key);
        _roots[root] = published;
        if (state is not null)
        {
            log.Reloaded(root, revision);
        }

        return published.Good!;
    }

    private ConfigSnapshot Reject(string root, RootState? state, string key, string reason, string detail)
    {
        _roots[root] = new RootState(key, state?.Good, reason, detail, state?.GoodKey);
        log.Rejected(root, reason);
        return Current(_roots[root]);
    }

    private static ConfigSnapshot Current(RootState state) =>
        state.Good is null
            ? throw new FleetException(state.RejectedDetail!, "invalid_config")
            : state.Good with { RejectedReason = state.RejectedReason };

    private string? ReadText(string path)
    {
        try
        {
            return files.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private sealed record RootState(
        string ObservedKey,
        ConfigSnapshot? Good,
        string? RejectedReason,
        string? RejectedDetail,
        string? GoodKey);

    private sealed class PinState(ConfigSnapshot? snapshot, FleetException? failure)
    {
        public ConfigSnapshot Resolve() => snapshot ?? throw failure!;

        public int Depth { get; set; } = 1;
    }

    private sealed class PinScope(FleetConfigLoader owner, string root) : IConfigPin
    {
        private int _released;

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(root);
            }
        }

        public void Dispose() => Release();
    }
}

/// <summary>Quota config reader that reads through the engine snapshot port.</summary>
internal sealed class EngineQuotaConfigReader(IEngineConfigPort configs) : IQuotaConfigReader
{
    public FleetConfig Load(string root) => configs.Load(root);
}
