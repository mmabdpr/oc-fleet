using System.Runtime.InteropServices;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Durable-write helpers for the JSONL store. File flushes go through the file
/// stream; directory flushes are Unix-only because Windows does not expose a
/// directory fsync. The platform flag is explicit so both decisions are unit
/// tested on every host.
/// </summary>
public static class LogStoreDurability
{
    public static void FlushFile(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Flushes directory metadata after a rename or unlink. A no-op on Windows,
    /// where the platform does not support opening a directory as a file.
    /// </summary>
    public static void FsyncDirectory(string path, bool windows)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (windows || OperatingSystem.IsWindows())
        {
            return;
        }

        var descriptor = NativeOpen(path, 0);
        if (descriptor < 0)
        {
            throw new IOException(
                $"could not open the log store directory for fsync (errno {Marshal.GetLastPInvokeError()})");
        }

        try
        {
            // File data is flushed strictly by the caller. A directory fsync
            // only publishes rename metadata; platforms that reject it still
            // keep the already-renamed entry visible, so it is best-effort.
            _ = NativeFsync(descriptor);
        }
        finally
        {
            _ = NativeClose(descriptor);
        }
    }

#pragma warning disable CA2101 // POSIX paths are marshaled explicitly as UTF-8.
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
#pragma warning restore CA2101

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int NativeFsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int descriptor);
}

/// <summary>
/// Counted read leases used by retention to skip a segment that a query is
/// reading. The registry is in-process; cross-process safety relies on the
/// operating system's file-sharing semantics.
/// </summary>
public sealed class LogStoreLeases
{
    private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);

    public IDisposable AcquireShared(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        lock (counts)
        {
            counts.TryGetValue(fileName, out var count);
            counts[fileName] = count + 1;
        }

        return new Lease(this, fileName);
    }

    public bool IsPinned(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        lock (counts)
        {
            return counts.TryGetValue(fileName, out var count) && count > 0;
        }
    }

    private void Release(string fileName)
    {
        lock (counts)
        {
            if (counts.TryGetValue(fileName, out var count))
            {
                if (count <= 1)
                {
                    counts.Remove(fileName);
                }
                else
                {
                    counts[fileName] = count - 1;
                }
            }
        }
    }

    private sealed class Lease(LogStoreLeases owner, string fileName) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                owner.Release(fileName);
            }
        }
    }
}

/// <summary>Immutable snapshot of store-side counted decisions.</summary>
public sealed record LogStorageCounterSnapshot(
    long Revalidated,
    long Duplicate,
    long IdentityRejected,
    long Pressure,
    long PinnedRetention,
    long CorruptSegments,
    long PostCommitFailure);

/// <summary>
/// Counted storage drops: sink revalidation, duplicate retries, identity-cap
/// rejection, retention pressure, pinned retention skips, corrupt segments,
/// and post-commit cleanup failures. The pipeline's own drop counters remain
/// the outer accounting authority.
/// </summary>
public sealed class LogStorageCounters
{
    private long revalidated;
    private long duplicate;
    private long identityRejected;
    private long pressure;
    private long pinnedRetention;
    private long corruptSegments;
    private long postCommitFailure;

    public long Revalidated => Interlocked.Read(ref revalidated);

    public long Duplicate => Interlocked.Read(ref duplicate);

    public long IdentityRejected => Interlocked.Read(ref identityRejected);

    public long Pressure => Interlocked.Read(ref pressure);

    public long PinnedRetention => Interlocked.Read(ref pinnedRetention);

    public long CorruptSegments => Interlocked.Read(ref corruptSegments);

    public long PostCommitFailure => Interlocked.Read(ref postCommitFailure);

    public void RecordRevalidated() => Interlocked.Increment(ref revalidated);

    public void RecordDuplicate() => Interlocked.Increment(ref duplicate);

    public void RecordIdentityRejected() => Interlocked.Increment(ref identityRejected);

    public void RecordPressure() => Interlocked.Increment(ref pressure);

    public void RecordPinnedRetention() => Interlocked.Increment(ref pinnedRetention);

    public void RecordCorruptSegment() => Interlocked.Increment(ref corruptSegments);

    public void RecordPostCommitFailure() => Interlocked.Increment(ref postCommitFailure);

    public LogStorageCounterSnapshot Snapshot() => new(
        Revalidated,
        Duplicate,
        IdentityRejected,
        Pressure,
        PinnedRetention,
        CorruptSegments,
        PostCommitFailure);
}
