using System.Text.Json;

namespace OcFleet.Core;

public sealed record ArchiveRecord
{
    public required string Id { get; init; }
    public required string ArchivedAt { get; init; }
    public required string Actor { get; init; }
    public required string Reason { get; init; }
    public required string PreviousStatus { get; init; }
}

public sealed record ArchiveBook
{
    public int Schema { get; init; } = 1;
    public List<ArchiveRecord> Tasks { get; init; } = [];
}

/// <summary>
/// Terminal tasks stay in SQLite for history, but this book hides them from the
/// active board. Archive state is file-backed so it does not require a schema
/// migration and can be restored at any time.
/// </summary>
public sealed class FleetArchives
{
    private readonly string _path;
    private readonly string _lockPath;
    private readonly IClock _clock;

    public FleetArchives(string root) : this(root, SystemClock.Instance)
    {
    }

    internal FleetArchives(string root, IClock clock)
    {
        _path = FleetRoot.ArchivesPath(root);
        _lockPath = Path.Combine(root, FleetRoot.FleetDir, "archives.lock");
        _clock = clock;
    }

    public IReadOnlySet<string> Ids() =>
        Load().Tasks.Select(static task => task.Id).ToHashSet(StringComparer.Ordinal);

    public ArchiveRecord? Find(string taskId) =>
        Load().Tasks.FirstOrDefault(task => string.Equals(task.Id, taskId, StringComparison.Ordinal));

    public ArchiveRecord Archive(
        string taskId,
        TaskStatus previousStatus,
        string reason,
        string actor)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new FleetException("archive reason is required", "invalid_archive");
        }

        using var guard = Acquire();
        var book = Load();
        var existing = book.Tasks.FirstOrDefault(
            task => string.Equals(task.Id, taskId, StringComparison.Ordinal));
        if (existing is not null)
        {
            return existing;
        }

        var record = new ArchiveRecord
        {
            Id = taskId,
            ArchivedAt = FleetTime.UtcNow(),
            Actor = actor,
            Reason = reason.Trim(),
            PreviousStatus = previousStatus.ToDb(),
        };
        book.Tasks.Add(record);
        Save(book);
        return record;
    }

    public bool Restore(string taskId)
    {
        using var guard = Acquire();
        var book = Load();
        var removed = book.Tasks.RemoveAll(
            task => string.Equals(task.Id, taskId, StringComparison.Ordinal));
        if (removed == 0)
        {
            return false;
        }

        Save(book);
        return true;
    }

    private ArchiveBook Load()
    {
        if (!File.Exists(_path))
        {
            return new ArchiveBook();
        }

        try
        {
            return JsonSerializer.Deserialize<ArchiveBook>(File.ReadAllText(_path), FleetJson.Options)
                   ?? new ArchiveBook();
        }
        catch (JsonException)
        {
            throw new FleetException("archive state is not valid JSON", "invalid_archives");
        }
    }

    private void Save(ArchiveBook book)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(book, FleetJson.Options));
        File.Move(temporary, _path, overwrite: true);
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
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                throw new FleetException("archive state is locked", "archive_locked");
            }
        }
    }
}

internal interface IClock
{
    DateTimeOffset UtcNow { get; }
}

internal sealed class SystemClock : IClock
{
    public static SystemClock Instance { get; } = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
