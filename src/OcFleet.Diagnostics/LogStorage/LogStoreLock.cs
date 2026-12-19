using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// The exclusive single-writer lease at the store root. A second writer fails
/// with the owned <see cref="LogStoreBusyException"/>. Queries never take this
/// lock.
/// </summary>
public interface ILogStoreLock : IDisposable
{
    string LockPath { get; }
}

/// <summary>
/// OS lifetime lock adapter. One process holds the lock for the lifetime of the
/// sink; the underlying file handle enforces exclusion across processes.
/// </summary>
public sealed class LogStoreLock : ILogStoreLock
{
    private FileStream? stream;

    private LogStoreLock(string lockPath, FileStream stream)
    {
        LockPath = lockPath;
        this.stream = stream;
    }

    public string LockPath { get; }

    public static LogStoreLock Acquire(ILogStoreLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        Directory.CreateDirectory(Path.GetDirectoryName(layout.LockPath)!);
        var concrete = layout as LogStoreLayout;
        if (concrete is not null)
        {
            LogStoreLayout.SetOwnerOnly(layout.Root, concrete.Windows, directory: true);
        }

        FileStream opened;
        try
        {
            opened = new FileStream(
                layout.LockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
        }
        catch (IOException exception)
        {
            throw new LogStoreBusyException(
                "another writer owns the log store lock",
                exception);
        }

        // The lock file lives inside the owner-only root, which is restricted
        // before this file is created. No post-open mode call can fail and leak
        // the open stream.
        return new LogStoreLock(layout.LockPath, opened);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref stream, null)?.Dispose();
    }
}
