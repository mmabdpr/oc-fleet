using System.Text.Json;

namespace OcFleet.Core;

public sealed record DeliveryRecord
{
    public required string TaskId { get; init; }
    public required string Branch { get; init; }
    public string Provider { get; init; } = "github";

    /// <summary>
    /// Base branch recorded for the request. Older persisted records may not
    /// have the field, so absence is represented as null and resolved by the
    /// board from its configured base branch.
    /// </summary>
    public string? BaseBranch { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? Url { get; init; }
    public string? HeadSha { get; init; }
    public string? PushedAt { get; init; }
    public string ChecksState { get; init; } = "pending";
    public int ChecksTotal { get; init; }
    public int ChecksPassing { get; init; }
    public int ChecksFailing { get; init; }
    public int ChecksPending { get; init; }
    public string ReviewState { get; init; } = "pending";
    public int Approvals { get; init; }
    public int ChangesRequested { get; init; }
    public string? Reviewer { get; init; }
    public string? ReviewSummary { get; init; }
    public string? ReviewedAt { get; init; }
    public string? ReviewHeadSha { get; init; }
    public string? Mergeable { get; init; }
    public string? MergeState { get; init; }
    public bool Merged { get; init; }
    public string? MergedAt { get; init; }
    public string? MergeSha { get; init; }
    public string? UpdatedAt { get; init; }
    public string? LastError { get; init; }
}

public sealed class DeliveryBook
{
    public int Schema { get; init; } = 1;
    public List<DeliveryRecord> Tasks { get; init; } = [];
}

/// <summary>
/// Remote delivery state kept beside the board. It is deliberately a file
/// instead of a database column so existing boards do not need a migration.
/// </summary>
public sealed class FleetDeliveries
{
    private readonly string _path;
    private readonly string _lockPath;
    private readonly IDeliveryFileSystem _files;

    public FleetDeliveries(string root)
        : this(root, SystemDeliveryFileSystem.Instance)
    {
    }

    internal FleetDeliveries(string root, IDeliveryFileSystem files)
    {
        _files = files;
        _path = FleetRoot.DeliveriesPath(root);
        _lockPath = FleetRoot.DeliveriesLockPath(root);
    }

    public DeliveryRecord? Get(string taskId) =>
        Load().Tasks.FirstOrDefault(task => string.Equals(task.TaskId, taskId, StringComparison.Ordinal));

    public IReadOnlyList<DeliveryRecord> All() => Load().Tasks;

    public DeliveryRecord Save(DeliveryRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.TaskId))
        {
            throw new FleetException("delivery task id is required", "invalid_params");
        }

        using var guard = Acquire();
        var book = Load();
        var index = book.Tasks.FindIndex(task =>
            string.Equals(task.TaskId, record.TaskId, StringComparison.Ordinal));
        if (index >= 0)
        {
            book.Tasks[index] = record;
        }
        else
        {
            book.Tasks.Add(record);
        }

        Write(book);
        return record;
    }

    public DeliveryRecord Update(string taskId, Func<DeliveryRecord, DeliveryRecord> change)
    {
        var existing = Get(taskId)
                       ?? throw new FleetException($"no delivery for {taskId}", "delivery_missing");
        return Save(change(existing));
    }

    private DeliveryBook Load()
    {
        if (!_files.Exists(_path))
        {
            return new DeliveryBook();
        }

        try
        {
            var book = JsonSerializer.Deserialize<DeliveryBook>(
                _files.ReadAllText(_path),
                FleetJson.Options);
            return book ?? new DeliveryBook();
        }
        catch (JsonException exception)
        {
            throw new FleetException(
                $"invalid delivery state at {_path}: {exception.Message}",
                "invalid_deliveries");
        }
    }

    private void Write(DeliveryBook book)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Environment.ProcessId}.tmp";
        _files.WriteAllText(temporary, JsonSerializer.Serialize(book, FleetJson.Options));
        _files.Move(temporary, _path);
    }

    private Stream Acquire()
    {
        _files.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (true)
        {
            try
            {
                return _files.OpenExclusive(_lockPath);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                throw new FleetException("delivery state is locked", "deliveries_locked");
            }
        }
    }
}

internal interface IDeliveryFileSystem
{
    bool Exists(string path);
    string ReadAllText(string path);
    void CreateDirectory(string directory);
    void WriteAllText(string path, string contents);
    void Move(string source, string destination);
    Stream OpenExclusive(string path);
}

internal sealed class SystemDeliveryFileSystem : IDeliveryFileSystem
{
    public static SystemDeliveryFileSystem Instance { get; } = new();

    public bool Exists(string path) => File.Exists(path);

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void CreateDirectory(string directory) => Directory.CreateDirectory(directory);

    public void WriteAllText(string path, string contents) => File.WriteAllText(path, contents);

    public void Move(string source, string destination) =>
        File.Move(source, destination, overwrite: true);

    public Stream OpenExclusive(string path) =>
        new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}
