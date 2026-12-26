using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("OcFleet.Tests")]

namespace OcFleet.Core;

/// <summary>
/// Machine and repository facts used to derive a safe amount of parallel work.
/// Values are measured automatically; no user configuration is required.
/// </summary>
public sealed record CapacitySnapshot
{
    public required int ProcessorCount { get; init; }
    public required long MemoryBytes { get; init; }
    public required long FreeDiskBytes { get; init; }
    public required int TrackedFiles { get; init; }

    public static CapacitySnapshot Detect(string root, IGit git, IFleetFileSystem files, IClock clock) =>
        Detect(root, git, files, clock, new SystemCapacityHost());

    internal static CapacitySnapshot Detect(
        string root,
        IGit git,
        IFleetFileSystem files,
        IClock clock,
        ICapacityHost host)
    {
        var memory = host.TotalAvailableMemoryBytes;
        return new CapacitySnapshot
        {
            ProcessorCount = Math.Max(1, Environment.ProcessorCount),
            MemoryBytes = memory > 0 ? memory : -1,
            FreeDiskBytes = DetectFreeDisk(root, host),
            TrackedFiles = TryDetectTrackedFiles(root, git, files, clock),
        };
    }

    private static int TryDetectTrackedFiles(
        string root,
        IGit git,
        IFleetFileSystem files,
        IClock clock)
    {
        try
        {
            return DetectTrackedFiles(root, git, files, clock);
        }
        catch (FleetException)
        {
            // A git failure must degrade capacity, not stop the fleet.
            return -1;
        }
    }

    internal static long DetectFreeDisk(string root, ICapacityHost host)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root);
            ICapacityDrive? best = null;
            foreach (ICapacityDrive drive in host.GetDrives())
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                var name = drive.RootPath;
                StringComparison comparison = host.IsWindows
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!fullRoot.StartsWith(name, comparison))
                {
                    continue;
                }

                if (best is null
                    || name.Length > best.RootPath.Length)
                {
                    best = drive;
                }
            }

            return best?.AvailableFreeSpace ?? -1;
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or ArgumentException
                                              or NotSupportedException)
        {
            return -1;
        }
    }

    private static int DetectTrackedFiles(
        string root,
        IGit git,
        IFleetFileSystem files,
        IClock clock)
    {
        var cachePath = Path.Combine(root, FleetRoot.FleetDir, "cache", "repo-scale.json");
        var head = git.Out(root, ["rev-parse", "HEAD"]);
        var cached = ReadCache(cachePath, head, files, clock);
        if (cached is not null)
        {
            return cached.Value;
        }

        PathListing result = git.ListPaths(root, 0, 60_000);
        var trackedFiles = result.Count;
        WriteCache(
            cachePath,
            new RepoScaleCache
            {
                Head = head,
                Files = trackedFiles,
                CheckedAt = FleetTime.Format(clock.UtcNow),
            },
            files);
        return trackedFiles;
    }

    private static int? ReadCache(
        string path,
        string? head,
        IFleetFileSystem fileSystem,
        IClock clock)
    {
        if (!fileSystem.FileExists(path))
        {
            return null;
        }

        try
        {
            RepoScaleCache? cache = JsonSerializer.Deserialize<RepoScaleCache>(fileSystem.ReadAllText(path));
            if (cache is null
                || !string.Equals(cache.Head, head, StringComparison.Ordinal)
                || FleetTime.Parse(cache.CheckedAt) is not { } checkedAt
                || checkedAt < clock.UtcNow.AddMinutes(-10))
            {
                return null;
            }

            return cache.Files;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    private static void WriteCache(string path, RepoScaleCache cache, IFleetFileSystem files)
    {
        try
        {
            files.CreateDirectory(Path.GetDirectoryName(path)!);
            files.WriteAllText(path, JsonSerializer.Serialize(cache) + files.NewLine);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Capacity is advisory; a missing cache must never stop the fleet.
        }
    }

    private sealed record RepoScaleCache
    {
        public string? Head { get; init; }
        public int Files { get; init; }
        public string CheckedAt { get; init; } = string.Empty;
    }
}

/// <summary>
/// Host facts behind capacity detection. Production wraps the real machine;
/// tests provide deterministic values on every operating system.
/// </summary>
internal interface ICapacityHost
{
    long TotalAvailableMemoryBytes { get; }

    bool IsWindows { get; }

    IReadOnlyList<ICapacityDrive> GetDrives();
}

/// <summary>
/// One mounted drive as seen by capacity detection.
/// </summary>
internal interface ICapacityDrive
{
    bool IsReady { get; }

    string RootPath { get; }

    long AvailableFreeSpace { get; }
}

internal sealed class SystemCapacityHost : ICapacityHost
{
    public long TotalAvailableMemoryBytes => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    public bool IsWindows => OperatingSystem.IsWindows();

    public IReadOnlyList<ICapacityDrive> GetDrives() =>
        [.. DriveInfo.GetDrives().Select(drive => (ICapacityDrive)new SystemCapacityDrive(drive))];

    private sealed class SystemCapacityDrive(DriveInfo drive) : ICapacityDrive
    {
        public bool IsReady => drive.IsReady;

        public string RootPath => drive.RootDirectory.FullName;

        public long AvailableFreeSpace => drive.AvailableFreeSpace;
    }
}

/// <summary>
/// A derived concurrency budget. The fleet never requires the user to tune
/// worker counts: task size supplies the weight and the machine supplies the
/// ceiling. A fixed WIP value remains available as an explicit override.
/// </summary>
public sealed record CapacityPlan
{
    public required string Mode { get; init; }
    public required int MaxTasks { get; init; }
    public required int MaxLoad { get; init; }
    public required int Load { get; init; }
    public bool HardBlock { get; init; }
    public required string Reason { get; init; }
    public required CapacitySnapshot Snapshot { get; init; }

    public CapacityStatus ToStatus() => new()
    {
        Mode = Mode,
        MaxTasks = MaxTasks,
        MaxLoad = MaxLoad,
        Load = Load,
        HardBlock = HardBlock,
        Reason = Reason,
        ProcessorCount = Snapshot.ProcessorCount,
        MemoryBytes = Snapshot.MemoryBytes,
        FreeDiskBytes = Snapshot.FreeDiskBytes,
        TrackedFiles = Snapshot.TrackedFiles,
    };
}

public static class FleetCapacity
{
    private const long Gigabyte = 1L << 30;

    public static int Weight(TaskSize size) => size switch
    {
        TaskSize.Xs or TaskSize.S => 1,
        TaskSize.M => 2,
        TaskSize.L => 4,
        _ => 1,
    };

    public static CapacityPlan Plan(
        FleetConfig config,
        CapacitySnapshot snapshot,
        IEnumerable<TaskSize> activeSizes)
    {
        TaskSize[] sizes = activeSizes.ToArray();
        if (config.Wip.Doing > 0)
        {
            return new CapacityPlan
            {
                Mode = "fixed",
                MaxTasks = config.Wip.Doing,
                MaxLoad = config.Wip.Doing,
                Load = sizes.Length,
                Reason = $"fixed WIP cap of {config.Wip.Doing.ToString(CultureInfo.InvariantCulture)} task(s)",
                Snapshot = snapshot,
            };
        }

        // Round up: flooring an odd core count to (cores - 1) / 2 lets a
        // 3-core CI machine run only one task even when memory, disk, and
        // repository size all allow two.
        var cpuCap = Math.Clamp((snapshot.ProcessorCount + 1) / 2, 1, 8);
        var memoryCap = snapshot.MemoryBytes <= 0
            ? 8
            : snapshot.MemoryBytes switch
            {
                < 4 * Gigabyte => 1,
                < 8 * Gigabyte => 2,
                < 16 * Gigabyte => 4,
                _ => 8,
            };
        var diskCap = snapshot.FreeDiskBytes < 0
            ? 8
            : snapshot.FreeDiskBytes switch
            {
                < 1 * Gigabyte => 0,
                < 10 * Gigabyte => 1,
                < 30 * Gigabyte => 2,
                _ => 8,
            };
        var repoTrackedFiles = snapshot.TrackedFiles < 0
            ? 8
            : snapshot.TrackedFiles switch
            {
                >= 50_000 => 1,
                >= 10_000 => 2,
                _ => 8,
            };

        var maxLoad = Math.Min(Math.Min(cpuCap, memoryCap), Math.Min(diskCap, repoTrackedFiles));
        var load = sizes.Sum(size => Weight(size));
        var hardBlock = maxLoad == 0;
        if (!hardBlock)
        {
            maxLoad = Math.Max(1, maxLoad);
        }

        var facts = new List<string>
        {
            $"{snapshot.ProcessorCount.ToString(CultureInfo.InvariantCulture)} cpu",
            FormatBytes(snapshot.MemoryBytes, "RAM"),
            FormatBytes(snapshot.FreeDiskBytes, "free disk"),
            snapshot.TrackedFiles < 0
                ? "repo size unknown"
                : $"{snapshot.TrackedFiles.ToString("N0", CultureInfo.InvariantCulture)} tracked files",
        };
        var reason = hardBlock
            ? $"capacity paused: free disk is below 1.0 GB ({string.Join(", ", facts)})"
            : $"auto capacity {maxLoad.ToString(CultureInfo.InvariantCulture)} from {string.Join(", ", facts)}";

        return new CapacityPlan
        {
            Mode = "auto",
            MaxTasks = maxLoad,
            MaxLoad = maxLoad,
            Load = load,
            HardBlock = hardBlock,
            Reason = reason,
            Snapshot = snapshot,
        };
    }

    private static string FormatBytes(long bytes, string label)
    {
        if (bytes < 0)
        {
            return $"{label} unknown";
        }

        var value = bytes / (double)Gigabyte;
        return value >= 1
            ? $"{value.ToString("0.0", CultureInfo.InvariantCulture)} GB {label}"
            : $"{value.ToString("0.00", CultureInfo.InvariantCulture)} GB {label}";
    }
}
