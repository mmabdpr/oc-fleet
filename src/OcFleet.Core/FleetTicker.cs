using System.Globalization;
using System.Text.Json;

namespace OcFleet.Core;

public sealed record TickerLease
{
    public int Schema { get; init; } = 1;
    public required string Owner { get; init; }
    public int Pid { get; init; }
    public required string Heartbeat { get; init; }
}

/// <summary>
/// One cross-process lease for the background tick loop. The lease lives under
/// <c>.fleet/loop</c> and expires if its heartbeat stops advancing.
/// </summary>
public sealed class FleetTicker
{
    public const int LeaseMs = 45_000;

    private readonly IFleetClock _clock;
    private readonly string _path;
    private readonly string _lockPath;

    public FleetTicker(string root)
        : this(root, new SystemFleetClock())
    {
    }

    internal FleetTicker(string root, IFleetClock clock)
    {
        _clock = clock;
        _path = FleetRoot.TickerPath(root);
        _lockPath = FleetRoot.TickerLockPath(root);
    }

    public bool Claim(string owner, int pid)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new FleetException("ticker owner is required", "invalid_params");
        }

        using var guard = Acquire();
        var current = Load();
        // A plugin hot reload can leave a fresh lease owned by the same server
        // process. Let the new plugin instance take it over; a different live
        // process still wins.
        if (current is not null
            && !string.Equals(current.Owner, owner, StringComparison.Ordinal)
            && current.Pid != pid
            && Fresh(current.Heartbeat))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var next = new TickerLease
        {
            Owner = owner,
            Pid = pid,
            Heartbeat = _clock.UtcNow.ToString(
                "yyyy-MM-ddTHH:mm:ssZ",
                CultureInfo.InvariantCulture),
        };
        var temporary = $"{_path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next, FleetJson.Options));
        File.Move(temporary, _path, overwrite: true);
        return true;
    }

    public bool Release(string owner)
    {
        using var guard = Acquire();
        var current = Load();
        if (current is not null
            && !string.Equals(current.Owner, owner, StringComparison.Ordinal))
        {
            return false;
        }

        File.Delete(_path);
        return true;
    }

    private bool Fresh(string heartbeat)
    {
        return DateTimeOffset.TryParse(
                   heartbeat,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out var at)
               && _clock.UtcNow - at < TimeSpan.FromMilliseconds(LeaseMs);
    }

    private TickerLease? Load()
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        try
        {
            var lease = JsonSerializer.Deserialize<TickerLease>(
                File.ReadAllText(_path),
                FleetJson.Options);
            return lease is not null
                   && !string.IsNullOrWhiteSpace(lease.Owner)
                   && !string.IsNullOrWhiteSpace(lease.Heartbeat)
                ? lease
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private FileStream Acquire()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        var deadline = _clock.UtcNow.AddSeconds(3);
        while (true)
        {
            try
            {
                return new FileStream(
                    _lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException) when (_clock.UtcNow < deadline)
            {
                _clock.Sleep(TimeSpan.FromMilliseconds(50));
            }
            catch (IOException)
            {
                throw new FleetException("ticker lease is locked", "ticker_locked");
            }
        }
    }
}
