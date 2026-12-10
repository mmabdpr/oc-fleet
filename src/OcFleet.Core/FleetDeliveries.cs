using System.Text.Json;

namespace OcFleet.Core;

public sealed record DeliveryRecord
{
    public required string TaskId { get; init; }
    public required string Branch { get; init; }
    public string Provider { get; init; } = "github";
    public string BaseBranch { get; init; } = "main";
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
public sealed class FleetDeliveries(string root)
{
    private readonly string _path = FleetRoot.DeliveriesPath(root);
    private readonly string _lockPath = FleetRoot.DeliveriesLockPath(root);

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
        if (!File.Exists(_path))
        {
            return new DeliveryBook();
        }

        try
        {
            var book = JsonSerializer.Deserialize<DeliveryBook>(
                File.ReadAllText(_path),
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
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(book, FleetJson.Options));
        File.Move(temporary, _path, overwrite: true);
    }

    private FileStream Acquire()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        var deadline = DateTime.UtcNow.AddSeconds(3);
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
