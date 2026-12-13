using System.Text;
using System.Text.Json;

namespace OcFleet.Core;

public sealed record SyncEvent
{
    public required string At { get; init; }
    public required string Kind { get; init; }
    public string? Provider { get; init; }
    public string? Action { get; init; }
    public string? TaskId { get; init; }
    public string? RemoteId { get; init; }
    public string? Detail { get; init; }
}

/// <summary>
/// File-backed sync configuration, links, state, and audit log. All JSON files
/// use temp+rename writes so a crash cannot leave a half-written snapshot.
/// Callers take <see cref="AcquireLock"/> around mutation sequences; read-only
/// paths can rely on the atomic rename instead.
/// </summary>
public sealed class FleetSyncStore(
    string root,
    IClock clock,
    IFleetFileSystem files,
    Action<string>? deleteFile = null)
{
    private static readonly JsonSerializerOptions LineOptions = new(FleetJson.Options)
    {
        WriteIndented = false,
    };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _configPath = FleetRoot.SyncConfigPath(root);
    private readonly string _linksPath = FleetRoot.SyncLinksPath(root);
    private readonly string _eventsPath = FleetRoot.SyncEventsPath(root);
    private readonly string _statePath = FleetRoot.SyncStatePath(root);
    private readonly string _lockPath = FleetRoot.SyncLockPath(root);
    private readonly IClock _clock = clock;
    private readonly IFleetFileSystem _files = files;
    private readonly Action<string> _deleteFile = deleteFile ?? files.DeleteFile;

    public string ConfigPath => _configPath;

    public string LinksPath => _linksPath;

    public string EventsPath => _eventsPath;

    public string StatePath => _statePath;

    public bool HasConfig => _files.FileExists(_configPath);

    public FleetSyncConfig LoadConfig()
    {
        var config = Read<FleetSyncConfig>(_configPath, "config") ?? new FleetSyncConfig();
        return config with
        {
            Board = config.Board ?? new SyncBoardRef(),
            Mapping = config.Mapping is { Count: > 0 }
                ? config.Mapping
                : FleetSyncConfig.DefaultMapping(),
        };
    }

    public void SaveConfig(FleetSyncConfig config) => Write(_configPath, config);

    public SyncLinkBook LoadLinks()
    {
        var book = Read<SyncLinkBook>(_linksPath, "links") ?? new SyncLinkBook();
        return book with { Links = book.Links ?? [] };
    }

    /// <summary>
    /// Commit-safe remote issue reference for an active board-sync link, such
    /// as <c>#24</c>. Returns null when the task has no linked issue or the
    /// link is no longer active. Provider prefixes already present in the link
    /// are preserved instead of being doubled.
    /// </summary>
    public string? Reference(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        var links = LoadLinks().Links;
        for (var index = links.Count - 1; index >= 0; index--)
        {
            var link = links[index];
            if (!string.Equals(link.TaskId, taskId.Trim(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(link.Status, "active", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (NormalizeReference(link) is { } reference)
            {
                return reference;
            }
        }

        return null;
    }

    public void SaveLinks(SyncLinkBook book) => Write(_linksPath, book);

    public SyncState LoadState() =>
        Read<SyncState>(_statePath, "state") ?? new SyncState();

    public void SaveState(SyncState state) => Write(_statePath, state);

    /// <summary>Append one audit event. Callers should hold the sync lock.</summary>
    public void AppendEvent(SyncEvent syncEvent)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_eventsPath)!);
        var line = JsonSerializer.Serialize(syncEvent, LineOptions);
        _files.AppendAllText(_eventsPath, line + _files.NewLine, Utf8NoBom);
    }

    public Stream AcquireLock()
    {
        _files.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        var deadline = _clock.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                return _files.OpenExclusive(_lockPath);
            }
            catch (IOException) when (_clock.UtcNow < deadline)
            {
                _clock.Sleep(TimeSpan.FromMilliseconds(50));
            }
            catch (IOException)
            {
                throw new FleetException("sync state is locked by another process", "sync_locked");
            }
        }
    }

    private static string? NormalizeReference(SyncLink link)
    {
        var value = link.RemoteNumber?.Trim();
        if (string.IsNullOrEmpty(value)
            && link.RemoteId is { } remoteId
            && IsDigits(remoteId))
        {
            value = remoteId;
        }

        if (string.IsNullOrEmpty(value)
            && Uri.TryCreate(link.RemoteUrl, UriKind.Absolute, out var uri)
            && uri.Segments.LastOrDefault() is { } segment)
        {
            value = segment.Trim('/');
            if (!IsDigits(value))
            {
                value = null;
            }
        }

        return NormalizeReference(value);
    }

    private static string? NormalizeReference(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 32 || text.Any(char.IsWhiteSpace))
        {
            return null;
        }

        if (IsDigits(text))
        {
            return "#" + text;
        }

        if ((text[0] is '#' or '!') && IsDigits(text[1..]))
        {
            return text;
        }

        foreach (var prefix in (string[])["gh-", "gl-", "github-", "gitlab-"])
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && IsDigits(text[prefix.Length..]))
            {
                return text;
            }
        }

        return null;
    }

    private static bool IsDigits(string value) =>
        value.Length > 0 && value.All(char.IsAsciiDigit);

    private T? Read<T>(string path, string label)
        where T : class
    {
        if (!_files.FileExists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(_files.ReadAllText(path), FleetJson.ConfigOptions);
        }
        catch (JsonException exception)
        {
            throw new FleetException(
                $"invalid sync {label} at {path}: {exception.Message}",
                "invalid_sync");
        }
        catch (IOException exception)
        {
            throw new FleetException(
                $"cannot read sync {label} at {path}: {exception.Message}",
                "sync_io");
        }
    }

    private void Write<T>(string path, T value)
    {
        _files.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{_files.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            _files.WriteAllText(temporary, JsonSerializer.Serialize(value, FleetJson.Options));
            _files.Move(temporary, path);
        }
        finally
        {
            if (_files.FileExists(temporary))
            {
                try
                {
                    _deleteFile(temporary);
                }
                catch (IOException)
                {
                    // Best effort; a stray temp file is harmless.
                }
            }
        }
    }
}
