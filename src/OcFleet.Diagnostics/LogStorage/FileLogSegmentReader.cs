using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Read-only segment adapter. It lists existing files, opens them with shared
/// read access, parses the durable sidecar metadata, and reads
/// <c>positions.state</c>. It never creates, repairs, truncates, renames, or
/// prunes storage, and never derives a position from a line index.
/// </summary>
public sealed class FileLogSegmentReader : ILogSegmentReader
{
    private readonly ILogStoreLayout layout;
    private readonly LogStoreLeases leases;

    public FileLogSegmentReader(ILogStoreLayout layout, LogStoreLeases leases)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.leases = leases ?? throw new ArgumentNullException(nameof(leases));
    }

    public IReadOnlyList<LogSegmentInfo> List(LogStoreDescriptor store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var directory = layout.SegmentsDirectory;
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.GetFiles(directory)
            .Select(path => Path.GetFileName(path)!)
            .Where(name => name.EndsWith(".ndjson", StringComparison.Ordinal)
                || name.EndsWith(".ndjson.open", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(name => new LogSegmentInfo(
                name,
                Sealed: name.EndsWith(".ndjson", StringComparison.Ordinal)))
            .ToArray();
    }

    public Stream OpenRead(LogSegmentInfo segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var path = Path.Combine(layout.SegmentsDirectory, segment.FileName);
        var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return new LeasedStream(stream, leases, segment.FileName);
    }

    public LogSegmentMeta? ReadMeta(LogSegmentInfo segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var path = Path.Combine(layout.SegmentsDirectory, segment.MetaFileName);
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            var dataPath = Path.Combine(layout.SegmentsDirectory, segment.FileName);
            if (!File.Exists(dataPath))
            {
                throw new FileNotFoundException(
                    "the listed log segment was renamed during the page read");
            }

            return null;
        }

        // A missing or disappearing sidecar is a seal-race signal that the
        // query retries. Permission, sharing, and other I/O failures propagate
        // so the query reports Unavailable instead of skipping published data.
        return JsonlSegmentMeta.TryParse(json, segment.FileName);
    }

    public LogPositionState? ReadState(LogStoreDescriptor store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var retired = File.Exists(layout.RetiredPath);
        var json = ReadPositionsJson();
        if (json is null)
        {
            return RetiredState(retired);
        }

        try
        {
            return ParsePositionState(json, retired);
        }
        catch (Exception exception) when (
            exception is System.Text.Json.JsonException
            or KeyNotFoundException
            or InvalidOperationException)
        {
            return RetiredState(retired);
        }
    }

    private string? ReadPositionsJson()
    {
        try
        {
            return File.ReadAllText(layout.PositionsStatePath);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static LogPositionState? RetiredState(bool retired) =>
        retired ? new LogPositionState(0, 0, string.Empty, Retired: true) : null;

    private static LogPositionState? ParsePositionState(string json, bool retired)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement root = document.RootElement;
        if (root.GetProperty("v").GetInt32() != LogLimits.SchemaVersion)
        {
            return RetiredState(retired);
        }

        var published = root.GetProperty("published_through").GetInt64();
        var floor = root.GetProperty("retention_floor").GetInt64();
        var epoch = root.GetProperty("epoch").GetString();
        if (published < 0 || floor < 0 || !LogPositionState.IsValidEpoch(epoch))
        {
            return RetiredState(retired);
        }

        return new LogPositionState(published, floor, epoch!, retired);
    }

    /// <summary>
    /// Shared-read lease wrapper. Disposing the stream releases the in-process
    /// pin that lets retention skip a segment an open page is reading.
    /// </summary>
    private sealed class LeasedStream : Stream
    {
        private readonly FileStream inner;
        private readonly IDisposable lease;

        public LeasedStream(FileStream inner, LogStoreLeases leases, string fileName)
        {
            this.inner = inner;
            lease = leases.AcquireShared(fileName);
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException("the log segment read view is read-only");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("the log segment read view is read-only");

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                lease.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
