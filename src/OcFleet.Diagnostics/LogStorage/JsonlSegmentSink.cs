using System.Text;
using OcFleet.Core;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Append-only segmented JSONL writer. It is the single writer and the only
/// allocator of global storage positions. Records are appended to per-identity
/// 4 MiB segments, the durable sidecar map is published, and the committed
/// watermark in <c>positions.state</c> is advanced as the single commit point.
/// The sink holds the exclusive store lock for its lifetime.
/// </summary>
public sealed class JsonlSegmentSink : ILogSink, ILogMaintenance, IDisposable
{
    private const int BloomBits = 524_288;
    private const int BloomHashes = 2;

    private readonly IClock clock;
    private readonly ILogStoreLayout layout;
    private readonly LogCatalog catalog;
    private readonly ILogRedactor redactor;
    private readonly ILogStoreLock lockLease;
    private readonly LogRetentionPolicy policy;
    private readonly LogStorageCounters counters;
    private readonly LogStoreLeases leases;
    private readonly bool windows;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, ActiveSegment> active = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, long> dedupeHighWater = [with(StringComparer.Ordinal)];
    private long publishedThrough;
    private long retentionFloor;
    private long nextPosition;
    private string epoch = string.Empty;
    private bool retired;
    private bool corrupt;
    private bool disposed;

    public JsonlSegmentSink(
        IClock clock,
        ILogStoreLayout layout,
        LogCatalog catalog,
        ILogRedactor redactor,
        ILogStoreLock? lockLease = null,
        LogRetentionPolicy? policy = null,
        LogStorageCounters? counters = null,
        LogStoreLeases? leases = null)
    {
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        this.policy = policy ?? LogRetentionPolicy.Default;
        this.counters = counters ?? new LogStorageCounters();
        this.leases = leases ?? new LogStoreLeases();
        windows = layout is LogStoreLayout concrete && concrete.Windows;
        this.lockLease = lockLease ?? LogStoreLock.Acquire(layout);
        try
        {
            PrepareDirectories();
            Recover();
        }
        catch (Exception)
        {
            DisposeAfterConstructionFailure();
            throw;
        }
    }

    private void DisposeAfterConstructionFailure()
    {
        foreach (ActiveSegment segment in active.Values)
        {
            segment.Dispose();
        }

        active.Clear();
        lockLease.Dispose();
        gate.Dispose();
        disposed = true;
    }

    public long PublishedThrough => Volatile.Read(ref publishedThrough);

    public long RetentionFloor => Volatile.Read(ref retentionFloor);

    public string Epoch => epoch;

    public bool IsRetired => retired;

    public bool IsCorrupt => corrupt;

    public int ActiveIdentityCount => active.Count;

    public IReadOnlyCollection<string> ActiveIdentities => SnapshotActiveIdentities();

    private string[] SnapshotActiveIdentities() => active.Keys.ToArray();

    /// <summary>
    /// Last producer sequence committed for one instance. This is the bounded
    /// dedupe high-water: positions beyond the committed watermark never
    /// advance it.
    /// </summary>
    public long CommittedSequence(string instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return dedupeHighWater.TryGetValue(instance, out var sequence) ? sequence : 0;
    }

    public ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        gate.Wait(cancellationToken);
        try
        {
            ThrowIfUnusable();
            AppendCore(records.Span);
        }
        finally
        {
            gate.Release();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        gate.Wait(cancellationToken);
        try
        {
            foreach (ActiveSegment segment in active.Values)
            {
                LogStoreDurability.FlushFile(segment.Stream);
            }
        }
        finally
        {
            gate.Release();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask RunOnceAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        gate.Wait(cancellationToken);
        try
        {
            SealStaleCore();
            if (!retired && !corrupt)
            {
                ApplyRetentionCore(throwOnPressure: false);
            }

            foreach (ActiveSegment segment in active.Values)
            {
                LogStoreDurability.FlushFile(segment.Stream);
            }
        }
        finally
        {
            gate.Release();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask SealStaleAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        gate.Wait(cancellationToken);
        try
        {
            SealStaleCore();
        }
        finally
        {
            gate.Release();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ApplyRetentionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        gate.Wait(cancellationToken);
        try
        {
            if (!retired && !corrupt)
            {
                ApplyRetentionCore(throwOnPressure: true);
            }
        }
        finally
        {
            gate.Release();
        }

        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (ActiveSegment segment in active.Values)
        {
            segment.Dispose();
        }

        active.Clear();
        lockLease.Dispose();
        gate.Dispose();
    }

    private void AppendCore(ReadOnlySpan<LogRecord> records)
    {
        if (records.Length == 0)
        {
            return;
        }

        var provisional = new Dictionary<string, long>(dedupeHighWater, StringComparer.Ordinal);
        var committed = new HashSet<string>(StringComparer.Ordinal);
        List<PreparedRecord> prepared = PrepareBatch(records, committed, provisional, out var incomingBytes);
        if (prepared.Count == 0)
        {
            return;
        }

        EnsureCapacity(incomingBytes);
        var touched = new HashSet<ActiveSegment>(ReferenceEqualityComparer.Instance);
        long lastPosition = 0;
        try
        {
            AppendPrepared(prepared, touched, out lastPosition);
            PublishPrepared(touched, lastPosition);
        }
        catch (Exception)
        {
            Rollback(touched);
            throw;
        }

        foreach (var identity in committed)
        {
            // EnsureCapacity may have pruned an instance whose last proof was
            // just deleted. Only advance identities with records committed by
            // this batch instead of restoring stale provisional entries.
            AdvanceHighWater(identity, provisional[identity]);
        }
    }

    private List<PreparedRecord> PrepareBatch(
        ReadOnlySpan<LogRecord> records,
        HashSet<string> committed,
        Dictionary<string, long> provisional,
        out long incomingBytes)
    {
        var prepared = new List<PreparedRecord>(records.Length);
        var identities = new HashSet<string>(active.Keys, StringComparer.Ordinal);
        incomingBytes = 0;
        foreach (LogRecord record in records)
        {
            if (!TryPrepare(record, out LogRecord stamped, out var line))
            {
                counters.RecordRevalidated();
                continue;
            }

            if (provisional.TryGetValue(stamped.Instance, out var highWater)
                && stamped.Sequence <= highWater)
            {
                counters.RecordDuplicate();
                continue;
            }

            if (!TryAddIdentity(identities, stamped.Instance))
            {
                continue;
            }

            provisional[stamped.Instance] = stamped.Sequence;
            committed.Add(stamped.Instance);
            prepared.Add(new PreparedRecord(stamped, line));
            incomingBytes += line.Length + 1;
        }

        return prepared;
    }

    private bool TryAddIdentity(HashSet<string> identities, string instance)
    {
        if (identities.Contains(instance))
        {
            return true;
        }

        if (identities.Count >= policy.MaxActiveIdentities)
        {
            counters.RecordIdentityRejected();
            return false;
        }

        identities.Add(instance);
        return true;
    }

    private void AppendPrepared(
        List<PreparedRecord> prepared,
        HashSet<ActiveSegment> touched,
        out long lastPosition)
    {
        long last = 0;
        foreach (PreparedRecord item in prepared)
        {
            ActiveSegment segment = GetOrCreateActive(item.Record, item.Line.Length + 1);
            touched.Add(segment);
            var position = nextPosition;
            nextPosition++;
            AppendLine(segment, item.Record, position, item.Line);
            last = position;
        }

        lastPosition = last;
    }

    private void PublishPrepared(HashSet<ActiveSegment> touched, long lastPosition)
    {
        touched.RemoveWhere(segment =>
            !ReferenceEquals(active.GetValueOrDefault(segment.Instance), segment));
        foreach (ActiveSegment segment in touched)
        {
            LogStoreDurability.FlushFile(segment.Stream);
        }

        foreach (ActiveSegment segment in touched)
        {
            PublishMeta(segment);
        }

        LogStoreDurability.FsyncDirectory(layout.SegmentsDirectory, windows);
        CommitState(lastPosition);
    }

    private bool TryPrepare(LogRecord? record, out LogRecord stamped, out byte[] line)
    {
        stamped = null!;
        line = [];
        if (!LogRecordValidator.IsValid(record, catalog))
        {
            return false;
        }

        LogFields safe;
        try
        {
            safe = redactor.Sanitize(record!.Attributes);
        }
        catch (Exception)
        {
            return false;
        }

        if (!ReferenceEquals(safe, record.Attributes))
        {
            return false;
        }

        stamped = record with { ReceiptTimestamp = clock.UtcNow };
        line = LogRecordJson.Serialize(stamped);
        return line.Length <= LogLimits.RecordMaxBytes;
    }

    private void EnsureCapacity(long incomingBytes)
    {
        var accounted = MeasureAccountedBytes();
        if (Fits(accounted, incomingBytes))
        {
            return;
        }

        ApplyRetentionCore(throwOnPressure: false, incomingBytes);
        accounted = MeasureAccountedBytes();
        if (Fits(accounted, incomingBytes))
        {
            return;
        }

        counters.RecordPressure();
        throw new LogStorePressureException("the log store budget cannot admit the incoming batch");
    }

    private bool Fits(long accounted, long incomingBytes) =>
        accounted + incomingBytes <= policy.MaxAccountedBytes
        && accounted + incomingBytes + policy.TransientHeadroomBytes <= policy.HardStoreCapBytes;

    private ActiveSegment GetOrCreateActive(LogRecord record, int lineBytes)
    {
        if (active.TryGetValue(record.Instance, out ActiveSegment? existing))
        {
            if (!JsonlSegmentPlanner.ShouldRotate(
                existing.Bytes,
                lineBytes,
                existing.CreatedDate,
                record.ReceiptTimestamp!.Value,
                policy))
            {
                return existing;
            }

            SealActive(record.Instance, existing);
        }

        return CreateActive(record);
    }

    private ActiveSegment CreateActive(LogRecord record)
    {
        var stem = NextStem(record);
        var fileName = stem + ".ndjson.open";
        var path = Path.Combine(layout.SegmentsDirectory, fileName);
        ActiveSegment segment = OpenActiveSegment(path, stem, record, fileName);
        return RegisterActive(segment, () =>
        {
            if (layout is ILogFileRestrictor restrictor)
            {
                restrictor.RestrictFile(path);
            }
        });
    }

    private ActiveSegment RegisterActive(ActiveSegment segment, Action prepare)
    {
        try
        {
            prepare();
            active[segment.Instance] = segment;
            return segment;
        }
        catch
        {
            segment.Dispose();
            throw;
        }
    }

    private static ActiveSegment OpenActiveSegment(
        string path,
        string stem,
        LogRecord record,
        string fileName)
    {
        var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        DateTimeOffset receipt = record.ReceiptTimestamp!.Value;
        return new ActiveSegment(
            stem,
            record.Process.ToString().ToLowerInvariant(),
            record.Instance,
            fileName,
            stream)
        {
            CreatedDate = receipt,
            LastWrite = receipt,
        };
    }

    private string NextStem(LogRecord record)
    {
        var process = record.Process.ToString().ToLowerInvariant();
        var hour = record.ReceiptTimestamp!.Value.UtcDateTime.ToString(
            "yyyyMMddHH",
            System.Globalization.CultureInfo.InvariantCulture);
        var prefix = $"{process}-{record.Instance}-{hour}-";
        var maximum = 0;
        if (Directory.Exists(layout.SegmentsDirectory))
        {
            foreach (var path in Directory.GetFiles(layout.SegmentsDirectory))
            {
                var name = Path.GetFileName(path);
                if (TryParseStem(name, prefix, out var number) && number > maximum)
                {
                    maximum = number;
                }
            }
        }

        return prefix + (maximum + 1).ToString("000", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool TryParseStem(string fileName, string prefix, out int number)
    {
        number = 0;
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = fileName[prefix.Length..];
        var extension = rest.IndexOf(".ndjson", StringComparison.Ordinal);
        if (extension <= 0)
        {
            return false;
        }

        return int.TryParse(
            rest[..extension],
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out number);
    }

    private static void AppendLine(
        ActiveSegment segment,
        LogRecord record,
        long position,
        byte[] bytes)
    {
        segment.Stream.Write(bytes);
        segment.Stream.WriteByte((byte)'\n');
        segment.Bytes += bytes.Length + 1;
        segment.Records++;
        segment.Runs = JsonlSegmentPlanner.AppendRun(segment.Runs, position).ToList();
        ApplyStats(segment, position, record);
        segment.LastWrite = record.ReceiptTimestamp!.Value;
    }

    private static void ApplyStats(ActiveSegment segment, long position, LogRecord record)
    {
        if (segment.Records == 1)
        {
            segment.FirstPosition = position;
            segment.FirstSequence = record.Sequence;
            segment.FirstTimestamp = record.Timestamp;
            segment.FirstReceipt = record.ReceiptTimestamp ?? record.Timestamp;
        }

        segment.LastPosition = position;
        segment.LastSequence = record.Sequence;
        segment.LastTimestamp = record.Timestamp;
        segment.LastReceipt = record.ReceiptTimestamp ?? record.Timestamp;
        segment.Levels[(int)record.Level]++;
        segment.Subsystems.Add(record.Subsystem);
        JsonlSegmentPlanner.AddToBloom(segment.Bloom, record.CorrelationId);
    }

    private static void ResetStats(ActiveSegment segment)
    {
        segment.Bytes = 0;
        segment.Records = 0;
        segment.Runs = [];
        segment.FirstPosition = 0;
        segment.LastPosition = 0;
        segment.FirstSequence = 0;
        segment.LastSequence = 0;
        Array.Clear(segment.Levels);
        segment.Subsystems.Clear();
        Array.Clear(segment.Bloom);
    }

    private void PublishMeta(ActiveSegment segment)
    {
        var bytes = JsonlSegmentMeta.Serialize(BuildMeta(segment, isSealed: false, complete: false, sha256: null));
        WriteFileDurable(Path.Combine(layout.SegmentsDirectory, segment.MetaFileName), bytes);
    }

    private static LogSegmentMeta BuildMeta(
        ActiveSegment segment,
        bool isSealed,
        bool complete,
        string? sha256)
    {
        var levels = new Dictionary<LogLevel, long>();
        foreach (LogLevel level in Enum.GetValues<LogLevel>())
        {
            levels[level] = segment.Levels[(int)level];
        }

        return new LogSegmentMeta(
            LogLimits.SchemaVersion,
            segment.Process,
            segment.Instance,
            isSealed ? LogSegmentStates.Sealed : LogSegmentStates.Open,
            complete,
            segment.FileName,
            segment.Bytes,
            segment.Records,
            [.. segment.Runs],
            segment.FirstSequence,
            segment.LastSequence,
            segment.FirstTimestamp,
            segment.LastTimestamp,
            segment.FirstReceipt,
            segment.LastReceipt,
            segment.FirstPosition,
            segment.LastPosition,
            levels,
            [.. segment.Subsystems.Order()],
            new CorrelationBloom(
                BloomBits,
                BloomHashes,
                "base64",
                Convert.ToBase64String(segment.Bloom)),
            sha256,
            PruningIntact: true);
    }

    private void SealActive(string identity, ActiveSegment segment)
    {
        LogStoreDurability.FlushFile(segment.Stream);
        var sealedFile = segment.Stem + ".ndjson";
        var sealedPath = Path.Combine(layout.SegmentsDirectory, sealedFile);
        var sealedMetaPath = sealedPath + ".meta.json";
        var openPath = Path.Combine(layout.SegmentsDirectory, segment.FileName);
        var openMetaPath = openPath + ".meta.json";
        LogSegmentMeta sealedMeta = BuildMeta(
            segment,
            isSealed: true,
            complete: true,
            sha256: ComputeDigest(openPath)) with
        {
            File = sealedFile,
        };
        var tempPath = sealedMetaPath + ".tmp";
        WriteFileDurable(tempPath, JsonlSegmentMeta.Serialize(sealedMeta));
        var dataRenamed = false;
        try
        {
            // Publish the sealed metadata before the data rename so a query
            // listing the open file in this window still sees its active
            // prefix. A crash before the data rename leaves only an orphan
            // meta that recovery sweeps.
            File.Move(tempPath, sealedMetaPath, overwrite: true);
            File.Move(openPath, sealedPath, overwrite: true);
            dataRenamed = true;
            if (File.Exists(openMetaPath))
            {
                File.Delete(openMetaPath);
            }

            LogStoreDurability.FsyncDirectory(layout.SegmentsDirectory, windows);
        }
        catch (Exception)
        {
            if (dataRenamed)
            {
                active.Remove(identity);
                segment.Dispose();
                TryCompleteSeal(sealedMeta, sealedMetaPath, openMetaPath);
            }
            else
            {
                TryDelete(sealedMetaPath);
                TryDelete(tempPath);
            }

            throw;
        }

        segment.Dispose();
        active.Remove(identity);
    }

    private void TryCompleteSeal(
        LogSegmentMeta meta,
        string sealedMetaPath,
        string openMetaPath)
    {
        try
        {
            WriteFileDurable(sealedMetaPath, JsonlSegmentMeta.Serialize(meta));
            TryDelete(openMetaPath);
            LogStoreDurability.FsyncDirectory(layout.SegmentsDirectory, windows);
        }
        catch (Exception)
        {
            counters.RecordCorruptSegment();
        }
    }

    private static string ComputeDigest(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return JsonlSegmentPlanner.Digest(stream);
    }

    private void CommitState(long lastPosition)
    {
        // The floor is always a prefix no greater than the committed watermark.
        // Retention can advance it between allocation and this commit, so clamp
        // under the writer lock before the single state write becomes visible.
        retentionFloor = Math.Min(retentionFloor, lastPosition);
        var path = layout.PositionsStatePath;
        var temp = path + ".tmp";
        var bytes = StateBytes(lastPosition, retentionFloor);
        WriteFileBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
        Volatile.Write(ref publishedThrough, lastPosition);
        try
        {
            if (layout is ILogFileRestrictor restrictor)
            {
                restrictor.RestrictFile(path);
            }

            LogStoreDurability.FsyncDirectory(layout.Root, windows);
        }
        catch (Exception)
        {
            counters.RecordPostCommitFailure();
        }
    }

    private byte[] StateBytes(long published, long floor)
    {
        var json = $"{{\"v\":1,\"published_through\":{published},\"retention_floor\":{floor},\"epoch\":\"{epoch}\"}}";
        return Encoding.UTF8.GetBytes(json);
    }

    private void Rollback(HashSet<ActiveSegment> touched)
    {
        foreach (ActiveSegment segment in touched)
        {
            if (!active.TryGetValue(segment.Instance, out ActiveSegment? current)
                || !ReferenceEquals(current, segment))
            {
                continue;
            }

            try
            {
                RollbackSegment(segment);
            }
            catch (Exception)
            {
                counters.RecordCorruptSegment();
                TrySealIncomplete(segment);
            }
        }

        try
        {
            NarrowSealedSegmentsToWatermark();
        }
        catch (Exception)
        {
            // A ghost sealed segment could not be narrowed. Refuse further
            // allocation so its positions can never be committed over; the
            // next reopen retries the narrowing before serving queries.
            counters.RecordCorruptSegment();
            corrupt = true;
        }

        nextPosition = publishedThrough + 1;
    }

    private void RollbackSegment(ActiveSegment segment)
    {
        var metaPath = Path.Combine(layout.SegmentsDirectory, segment.MetaFileName);
        LogSegmentMeta? existing = ReadMetaFile(metaPath, segment.FileName);
        List<LogPositionRun> keptRuns = KeptRuns(segment.Runs, publishedThrough);
        var kept = keptRuns.Sum(run => run.Count);
        if (existing?.HasIntactPositionMap == true
            && !existing.Sealed
            && existing.Records <= kept
            && existing.LastPosition <= publishedThrough)
        {
            RestoreFromMeta(segment, existing);
            return;
        }

        if (!NarrowToWatermark(segment))
        {
            TrySealIncomplete(segment);
        }
    }

    private void RestoreFromMeta(ActiveSegment segment, LogSegmentMeta meta)
    {
        var path = Path.Combine(layout.SegmentsDirectory, segment.FileName);
        var length = new FileInfo(path).Length;
        if (length < meta.Bytes)
        {
            throw new IOException("the active segment is shorter than its metadata");
        }

        ScannedPrefix? scanned = ScanPrefix(path, meta, publishedThrough, meta.Bytes);
        if (scanned is null)
        {
            throw new IOException("the active segment prefix is not readable");
        }

        ApplyPrefix(segment, scanned);
    }

    private bool NarrowToWatermark(ActiveSegment segment)
    {
        var path = Path.Combine(layout.SegmentsDirectory, segment.FileName);
        LogSegmentMeta meta = BuildMeta(segment, isSealed: false, complete: false, sha256: null);
        ScannedPrefix? scanned = ScanPrefix(path, meta, publishedThrough, long.MaxValue);
        if (scanned is null)
        {
            return false;
        }

        ApplyPrefix(segment, scanned);
        PublishMeta(segment);
        segment.Stream.SetLength(segment.Bytes);
        segment.Stream.Position = segment.Bytes;
        LogStoreDurability.FlushFile(segment.Stream);
        return true;
    }

    private static void ApplyPrefix(ActiveSegment segment, ScannedPrefix scanned)
    {
        ResetStats(segment);
        segment.Runs = scanned.Runs.ToList();
        segment.Bytes = scanned.Bytes;
        foreach ((long Position, LogRecord Record) entry in scanned.Entries)
        {
            segment.Records++;
            ApplyStats(segment, entry.Position, entry.Record);
        }

        segment.Stream.SetLength(segment.Bytes);
        segment.Stream.Position = segment.Bytes;
    }

    private static ScannedPrefix? ScanPrefix(string path, LogSegmentMeta meta, long watermark, long maxBytes)
    {
        List<LogPositionRun> runs = KeptRuns(meta.PositionRuns, watermark);
        var wanted = runs.Sum(run => run.Count);
        var entries = new List<(long Position, LogRecord Record)>();
        long consumed = 0;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var runIndex = 0;
            var withinRun = 0L;
            for (var index = 0L; index < wanted; index++)
            {
                (string Text, long Consumed)? line = ReadLine(stream);
                if (line is null)
                {
                    return null;
                }

                consumed += line.Value.Consumed;
                if (maxBytes != long.MaxValue && consumed > maxBytes)
                {
                    return null;
                }

                LogRecord? record = ParseRecord(line.Value.Text);
                if (record is null)
                {
                    return null;
                }

                while (withinRun >= runs[runIndex].Count)
                {
                    runIndex++;
                    withinRun = 0;
                }

                entries.Add((runs[runIndex].FirstPosition + withinRun, record));
                withinRun++;
            }

            return new ScannedPrefix(runs, consumed, entries);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static LogRecord? ParseRecord(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            LogRecord record = LogRecordJson.Deserialize(line);
            return record.Version == LogLimits.SchemaVersion ? record : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static (string Text, long Consumed)? ReadLine(FileStream stream)
    {
        var buffer = new List<byte>(256);
        while (true)
        {
            var value = stream.ReadByte();
            if (value < 0)
            {
                return null;
            }

            if (value == '\n')
            {
                return (Encoding.UTF8.GetString(buffer.ToArray()), buffer.Count + 1);
            }

            buffer.Add((byte)value);
        }
    }

    private static List<LogPositionRun> KeptRuns(
        IReadOnlyList<LogPositionRun> runs,
        long watermark)
    {
        var kept = new List<LogPositionRun>();
        foreach (LogPositionRun run in runs)
        {
            if (run.FirstPosition > watermark)
            {
                break;
            }

            var count = Math.Min(run.Count, watermark - run.FirstPosition + 1);
            kept.Add(new LogPositionRun(run.FirstPosition, count));
            if (count < run.Count)
            {
                break;
            }
        }

        return kept;
    }

    private void TrySealIncomplete(ActiveSegment segment)
    {
        try
        {
            var openPath = Path.Combine(layout.SegmentsDirectory, segment.FileName);
            LogSegmentMeta meta = BuildMeta(segment, isSealed: true, complete: false, sha256: null);
            SealFileIncomplete(openPath, meta);
            active.Remove(segment.Instance);
            segment.Dispose();
        }
        catch (Exception)
        {
            counters.RecordCorruptSegment();
            active.Remove(segment.Instance);
        }
    }

    private void SealFileIncomplete(string openPath, LogSegmentMeta? meta)
    {
        var sealedPath = openPath[..^".open".Length];
        File.Move(openPath, sealedPath, overwrite: true);
        var sealedMetaPath = sealedPath + ".meta.json";
        LogSegmentMeta incomplete = meta is null
            ? MinimalMeta(Path.GetFileName(sealedPath), new FileInfo(sealedPath).Length)
            : meta with
            {
                State = LogSegmentStates.Sealed,
                Complete = false,
                File = Path.GetFileName(sealedPath),
                Bytes = new FileInfo(sealedPath).Length,
                Sha256 = null,
            };
        WriteFileDurable(sealedMetaPath, JsonlSegmentMeta.Serialize(incomplete));
        TryDelete(openPath + ".meta.json");
        LogStoreDurability.FsyncDirectory(layout.SegmentsDirectory, windows);
    }

    private static LogSegmentMeta MinimalMeta(string fileName, long bytes)
    {
        var stem = fileName;
        var dash = stem.IndexOf('-', StringComparison.Ordinal);
        var secondRelative = dash < 0 ? -1 : stem.AsSpan(dash + 1).IndexOf('-');
        var second = secondRelative < 0 ? -1 : dash + 1 + secondRelative;
        var process = dash > 0 ? stem[..dash] : "collector";
        var instance = second > dash && dash >= 0 ? stem[(dash + 1)..second] : new string('0', 32);
        return new LogSegmentMeta(
            LogLimits.SchemaVersion,
            process,
            instance,
            LogSegmentStates.Sealed,
            Complete: false,
            fileName,
            bytes,
            0,
            [],
            0,
            0,
            null,
            null,
            null,
            null,
            0,
            0,
            Enum.GetValues<LogLevel>().ToDictionary(level => level, _ => 0L),
            [],
            null,
            null,
            PruningIntact: false);
    }

    private void SealStaleCore()
    {
        if (retired || corrupt)
        {
            return;
        }

        DateTimeOffset now = clock.UtcNow;
        foreach (ActiveSegment segment in active.Values.ToArray())
        {
            if (now - segment.LastWrite > policy.StaleSealAge)
            {
                SealActive(segment.Instance, segment);
            }
        }
    }

    private void ApplyRetentionCore(bool throwOnPressure, long incomingBytes = 0)
    {
        List<JsonlSegmentPlanner.StoredSegment> stored = ListStoredSegments();
        List<JsonlSegmentPlanner.StoredSegment> deletable = CollectDeletable(stored);
        var accounted = MeasureAccountedBytes();
        JsonlSegmentPlanner.RetentionPlan plan = JsonlSegmentPlanner.SelectRetention(
            deletable,
            accounted + incomingBytes,
            policy,
            clock.UtcNow);
        if (DeletePlannedSegments(plan))
        {
            LogStoreDurability.FsyncDirectory(layout.SegmentsDirectory, windows);
        }

        UpdateFloorAfterRetention();
        PruneDedupeHighWater();
        var after = MeasureAccountedBytes();
        if (throwOnPressure && after + incomingBytes > policy.MaxAccountedBytes)
        {
            counters.RecordPressure();
            throw new LogStorePressureException("retention could not reclaim the required store budget");
        }
    }

    private List<JsonlSegmentPlanner.StoredSegment> CollectDeletable(
        List<JsonlSegmentPlanner.StoredSegment> stored)
    {
        var deletable = new List<JsonlSegmentPlanner.StoredSegment>();
        foreach (JsonlSegmentPlanner.StoredSegment segment in stored)
        {
            if (!segment.Info.Sealed)
            {
                continue;
            }

            if (leases.IsPinned(segment.Info.FileName))
            {
                counters.RecordPinnedRetention();
                continue;
            }

            if (segment.Meta?.HasIntactPositionMap != true
                || (segment.Meta.Sealed && !segment.Meta.Complete))
            {
                counters.RecordCorruptSegment();
            }

            deletable.Add(segment);
        }

        return deletable;
    }

    private bool DeletePlannedSegments(JsonlSegmentPlanner.RetentionPlan plan)
    {
        var deleted = false;
        foreach (LogSegmentInfo info in plan.Delete)
        {
            var path = Path.Combine(layout.SegmentsDirectory, info.FileName);
            try
            {
                File.Delete(path);
                TryDelete(path + ".meta.json");
                deleted = true;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                counters.RecordPinnedRetention();
            }
        }

        return deleted;
    }

    private void UpdateFloorAfterRetention()
    {
        var floor = ComputeFloor();
        if (floor != retentionFloor)
        {
            retentionFloor = floor;
            WriteState(publishedThrough, retentionFloor);
        }
    }

    private long ComputeFloor()
    {
        var minimum = long.MaxValue;
        foreach (ActiveSegment segment in active.Values)
        {
            if (segment.Records > 0 && segment.FirstPosition < minimum)
            {
                minimum = segment.FirstPosition;
            }
        }

        foreach (var path in SegmentFiles())
        {
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".ndjson", StringComparison.Ordinal))
            {
                continue;
            }

            LogSegmentMeta? meta = ReadMetaFile(path + ".meta.json", name);
            minimum = MinimumPositionFromMeta(minimum, meta);
        }

        return minimum == long.MaxValue ? publishedThrough : minimum - 1;
    }

    private static long MinimumPositionFromMeta(long minimum, LogSegmentMeta? meta)
    {
        if (meta?.HasIntactPositionMap != true || meta.Records <= 0)
        {
            return minimum;
        }

        return meta.FirstPosition < minimum ? meta.FirstPosition : minimum;
    }

    private List<JsonlSegmentPlanner.StoredSegment> ListStoredSegments()
    {
        var stored = new List<JsonlSegmentPlanner.StoredSegment>();
        foreach (var path in SegmentFiles())
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".ndjson.open", StringComparison.Ordinal))
            {
                continue;
            }

            var metaPath = path + ".meta.json";
            LogSegmentMeta? meta = ReadMetaFile(metaPath, name);
            var segmentBytes = new FileInfo(path).Length;
            var accounted = segmentBytes + (File.Exists(metaPath) ? new FileInfo(metaPath).Length : 0);
            stored.Add(new JsonlSegmentPlanner.StoredSegment(
                new LogSegmentInfo(name, Sealed: true),
                meta,
                segmentBytes,
                accounted));
        }

        return stored;
    }

    private IEnumerable<string> SegmentFiles()
    {
        return Directory.GetFiles(layout.SegmentsDirectory)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return name.EndsWith(".ndjson", StringComparison.Ordinal)
                    || name.EndsWith(".ndjson.open", StringComparison.Ordinal);
            })
            .Order(StringComparer.Ordinal);
    }

    private long MeasureAccountedBytes()
    {
        long total = 0;
        if (Directory.Exists(layout.SegmentsDirectory))
        {
            foreach (var path in Directory.GetFiles(layout.SegmentsDirectory))
            {
                total += new FileInfo(path).Length;
            }
        }

        if (File.Exists(layout.PositionsStatePath))
        {
            total += new FileInfo(layout.PositionsStatePath).Length;
        }

        return total;
    }

    private void WriteState(long published, long floor)
    {
        WriteFileDurable(layout.PositionsStatePath, StateBytes(published, floor));
    }

    private void WriteFileDurable(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        WriteFileBytes(temp, bytes);
        var directory = Path.GetDirectoryName(path)!;
        File.Move(temp, path, overwrite: true);
        if (layout is ILogFileRestrictor restrictor)
        {
            restrictor.RestrictFile(path);
        }

        LogStoreDurability.FsyncDirectory(directory, windows);
    }

    private static void WriteFileBytes(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        LogStoreDurability.FlushFile(stream);
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            counters.RecordCorruptSegment();
        }
    }

    private static LogSegmentMeta? ReadMetaFile(string metaPath, string segmentFile)
    {
        try
        {
            if (!File.Exists(metaPath))
            {
                return null;
            }

            return JsonlSegmentMeta.TryParse(File.ReadAllText(metaPath), segmentFile);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void PrepareDirectories()
    {
        if (layout is LogStoreLayout concrete)
        {
            concrete.EnsureCreated();
            return;
        }

        Directory.CreateDirectory(layout.Root);
        Directory.CreateDirectory(layout.SegmentsDirectory);
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (retired || File.Exists(layout.RetiredPath))
        {
            retired = true;
            throw new LogStoreCorruptException("the log store epoch is retired");
        }

        if (corrupt)
        {
            throw new LogStoreCorruptException("the log store state is corrupt");
        }

    }

    private void Recover()
    {
        LogPositionState? state = ReadStateFile();
        var hasData = SegmentFiles().Any();
        retired = File.Exists(layout.RetiredPath);
        if (retired)
        {
            corrupt = true;
            return;
        }

        if (state is null)
        {
            if (hasData)
            {
                RetireCorruptStore();
                return;
            }

            epoch = Guid.NewGuid().ToString("n");
            publishedThrough = 0;
            retentionFloor = 0;
            nextPosition = 1;
            WriteState(0, 0);
            return;
        }

        epoch = state.Epoch;
        publishedThrough = state.PublishedThrough;
        retentionFloor = state.RetentionFloor;
        RecoverSealPairs();
        RecoverActiveSegments();
        NarrowSealedSegmentsToWatermark();
        SweepOrphanMetaFiles();
        RecoverDedupe();
        var metas = new List<LogSegmentMeta?>();
        foreach (var path in SegmentFiles())
        {
            metas.Add(ReadMetaFile(path + ".meta.json", Path.GetFileName(path)));
        }

        nextPosition = JsonlSegmentPlanner.RecoveryNextPosition(state, metas);
    }

    private LogPositionState? ReadStateFile()
    {
        try
        {
            if (!File.Exists(layout.PositionsStatePath))
            {
                return null;
            }

            using var document = System.Text.Json.JsonDocument.Parse(
                File.ReadAllText(layout.PositionsStatePath));
            System.Text.Json.JsonElement root = document.RootElement;
            if (root.GetProperty("v").GetInt32() != LogLimits.SchemaVersion)
            {
                return null;
            }

            var published = root.GetProperty("published_through").GetInt64();
            var floor = root.GetProperty("retention_floor").GetInt64();
            var epochValue = root.GetProperty("epoch").GetString();
            if (published < 0 || floor < 0 || !LogPositionState.IsValidEpoch(epochValue))
            {
                return null;
            }

            return new LogPositionState(published, floor, epochValue!, Retired: false);
        }
        catch (Exception exception) when (
            exception is System.Text.Json.JsonException
            or IOException
            or UnauthorizedAccessException
            or KeyNotFoundException
            or InvalidOperationException)
        {
            return null;
        }
    }

    private void RetireCorruptStore()
    {
        corrupt = true;
        retired = true;
        foreach (var path in Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open"))
        {
            try
            {
                LogSegmentMeta? meta = ReadMetaFile(path + ".meta.json", Path.GetFileName(path));
                SealFileIncomplete(path, meta);
            }
            catch (Exception)
            {
                counters.RecordCorruptSegment();
            }
        }

        try
        {
            WriteFileDurable(layout.RetiredPath, "retired"u8.ToArray());
        }
        catch (Exception)
        {
            counters.RecordCorruptSegment();
        }
    }

    private void RecoverSealPairs()
    {
        foreach (var path in SegmentFiles())
        {
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".ndjson", StringComparison.Ordinal))
            {
                continue;
            }

            RecoverSealPair(path, name);
        }
    }

    private void RecoverSealPair(string path, string name)
    {
        var sealedMetaPath = path + ".meta.json";
        var openMetaPath = path + ".open.meta.json";
        var tempPath = sealedMetaPath + ".tmp";
        LogSegmentMeta? sealedMeta = ReadMetaFile(sealedMetaPath, name);
        if (sealedMeta?.HasIntactPositionMap == true && sealedMeta.Sealed)
        {
            TryDelete(openMetaPath);
            TryDelete(tempPath);
            return;
        }

        LogSegmentMeta? candidate = ReadMetaFile(tempPath, name);
        if (candidate?.HasIntactPositionMap != true)
        {
            candidate = ReadMetaFile(openMetaPath, name + ".open");
        }

        if (candidate?.HasIntactPositionMap == true)
        {
            ScannedPrefix? scanned = ScanPrefix(path, candidate, publishedThrough, long.MaxValue);
            if (scanned is not null)
            {
                var sha = ComputeDigestPrefix(path, scanned.Bytes);
                LogSegmentMeta completed = MetaFromPrefix(path, candidate, scanned, isSealed: true, complete: true, sha);
                WriteFileDurable(sealedMetaPath, JsonlSegmentMeta.Serialize(completed));
                TruncateFile(path, scanned.Bytes);
                TryDelete(openMetaPath);
                TryDelete(tempPath);
                return;
            }
        }

        // An unparseable sealed sidecar is replaced with an explicit
        // complete=false marker. This never reconstructs positions or
        // payloads; it records that the segment is unavailable so repeated
        // starts are idempotent and the segment is never scanned.
        LogSegmentMeta minimal = MinimalMeta(name, new FileInfo(path).Length);
        WriteFileDurable(sealedMetaPath, JsonlSegmentMeta.Serialize(minimal));
        TryDelete(openMetaPath);
        TryDelete(tempPath);
    }

    private void RecoverActiveSegments()
    {
        foreach (var path in SegmentFiles())
        {
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".ndjson.open", StringComparison.Ordinal))
            {
                continue;
            }

            RecoverActiveSegment(path, name);
        }
    }

    private void RecoverActiveSegment(string path, string name)
    {
        LogSegmentMeta? meta = ReadMetaFile(path + ".meta.json", name);
        if (meta?.HasIntactPositionMap != true || meta.Sealed || meta.Complete)
        {
            SealFileIncomplete(path, meta);
            return;
        }

        var length = new FileInfo(path).Length;
        if (length < meta.Bytes)
        {
            SealFileIncomplete(path, meta);
            return;
        }

        ScannedPrefix? scanned = ScanPrefix(path, meta, publishedThrough, meta.Bytes);
        if (scanned is null)
        {
            SealFileIncomplete(path, meta);
            return;
        }

        LogSegmentMeta narrowed = MetaFromPrefix(path, meta, scanned, isSealed: false, complete: false, sha256: null);
        WriteFileDurable(path + ".meta.json", JsonlSegmentMeta.Serialize(narrowed));
        TruncateFile(path, scanned.Bytes);
        OpenRecoveredActiveSegment(path, name, narrowed, scanned);
    }

    private void OpenRecoveredActiveSegment(
        string path,
        string name,
        LogSegmentMeta narrowed,
        ScannedPrefix scanned)
    {
        ActiveSegment segment = CreateRecoveredSegment(path, name, narrowed);
        RegisterActive(segment, () =>
        {
            segment.Stream.Position = scanned.Bytes;
            ApplyPrefix(segment, scanned);
        });
    }

    private ActiveSegment CreateRecoveredSegment(
        string path,
        string name,
        LogSegmentMeta narrowed)
    {
        var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        return new ActiveSegment(
            name[..^".ndjson.open".Length],
            narrowed.Process,
            narrowed.Instance,
            name,
            stream)
        {
            CreatedDate = narrowed.FirstReceiptTimestamp ?? clock.UtcNow,
            LastWrite = narrowed.LastReceiptTimestamp ?? clock.UtcNow,
        };
    }

    /// <summary>
    /// A rotation inside a failed batch can publish a complete sealed map that
    /// includes positions above the committed watermark. Narrow such a segment
    /// to its committed prefix (meta first, then truncate); a ghost-only
    /// segment is removed so a retry can allocate its positions again.
    /// </summary>
    private void NarrowSealedSegmentsToWatermark()
    {
        foreach (var path in SegmentFiles())
        {
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".ndjson", StringComparison.Ordinal))
            {
                continue;
            }

            NarrowSealedSegment(path, name);
        }
    }

    private void NarrowSealedSegment(string path, string name)
    {
        var metaPath = path + ".meta.json";
        LogSegmentMeta? meta = ReadMetaFile(metaPath, name);
        if (meta?.HasIntactPositionMap != true || !meta.Sealed || !meta.Complete)
        {
            return;
        }

        var length = new FileInfo(path).Length;
        if (meta.LastPosition <= publishedThrough)
        {
            if (length > meta.Bytes)
            {
                TruncateFile(path, meta.Bytes);
            }

            return;
        }

        ScannedPrefix? scanned = ScanPrefix(path, meta, publishedThrough, meta.Bytes);
        if (scanned is null)
        {
            // No trustworthy committed prefix can be derived. Mark the
            // segment unavailable rather than let a ghost position surface
            // after the watermark advances.
            WriteFileDurable(
                metaPath,
                JsonlSegmentMeta.Serialize(meta with
                {
                    Complete = false,
                    Bytes = length,
                    Sha256 = null,
                }));
            return;
        }

        if (scanned.Runs.Count == 0)
        {
            TryDelete(path);
            TryDelete(metaPath);
            LogStoreDurability.FsyncDirectory(layout.SegmentsDirectory, windows);
            return;
        }

        LogSegmentMeta narrowed = MetaFromPrefix(
            path,
            meta,
            scanned,
            isSealed: true,
            complete: true,
            sha256: ComputeDigestPrefix(path, scanned.Bytes));
        WriteFileDurable(metaPath, JsonlSegmentMeta.Serialize(narrowed));
        TruncateFile(path, scanned.Bytes);
        LogStoreDurability.FsyncDirectory(layout.SegmentsDirectory, windows);
    }

    /// <summary>
    /// Removes a sidecar whose data file no longer exists. Retention deletes
    /// data before metadata, and the seal publishes metadata before renaming
    /// the data, so a crash can leave only an orphan sidecar.
    /// </summary>
    private void SweepOrphanMetaFiles()
    {
        foreach (var metaPath in Directory.GetFiles(layout.SegmentsDirectory, "*.meta.json*"))
        {
            var name = Path.GetFileName(metaPath);
            if (name.EndsWith(".meta.json.tmp", StringComparison.Ordinal))
            {
                // A publication temp is never authoritative after a crash.
                TryDelete(metaPath);
                continue;
            }

            if (!name.EndsWith(".meta.json", StringComparison.Ordinal))
            {
                continue;
            }

            var dataName = name[..^".meta.json".Length];
            if (!File.Exists(Path.Combine(layout.SegmentsDirectory, dataName)))
            {
                TryDelete(metaPath);
            }
        }
    }

    /// <summary>
    /// The duplicate high-water is bounded to instances with a retained active
    /// or sealed segment. Once retention removes every proof, a replay may be
    /// accepted again after a restart; logging delivery is best-effort.
    /// </summary>
    private void PruneDedupeHighWater()
    {
        var retained = new HashSet<string>(active.Keys, StringComparer.Ordinal);
        foreach (var path in SegmentFiles())
        {
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".ndjson", StringComparison.Ordinal))
            {
                continue;
            }

            LogSegmentMeta? meta = ReadMetaFile(path + ".meta.json", name);
            if (meta?.HasIntactPositionMap == true)
            {
                retained.Add(meta.Instance);
            }
        }

        foreach (var instance in dedupeHighWater.Keys.ToArray())
        {
            if (!retained.Contains(instance))
            {
                dedupeHighWater.Remove(instance);
            }
        }
    }

    private void RecoverDedupe()
    {
        dedupeHighWater.Clear();
        foreach (var path in SegmentFiles())
        {
            var name = Path.GetFileName(path);
            LogSegmentMeta? meta = ReadMetaFile(path + ".meta.json", name);
            if (meta is not { HasIntactPositionMap: true })
            {
                continue;
            }

            if (name.EndsWith(".ndjson", StringComparison.Ordinal))
            {
                if (meta.Sealed && meta.Complete)
                {
                    AdvanceHighWater(meta.Instance, meta.LastSequence);
                }

                continue;
            }

            AdvanceHighWater(meta.Instance, meta.LastSequence);
        }
    }

    private void AdvanceHighWater(string instance, long sequence)
    {
        if (dedupeHighWater.TryGetValue(instance, out var existing))
        {
            dedupeHighWater[instance] = Math.Max(existing, sequence);
        }
        else
        {
            dedupeHighWater[instance] = sequence;
        }
    }

    private static LogSegmentMeta MetaFromPrefix(
        string path,
        LogSegmentMeta source,
        ScannedPrefix scanned,
        bool isSealed,
        bool complete,
        string? sha256)
    {
        return new LogSegmentMeta(
            LogLimits.SchemaVersion,
            source.Process,
            source.Instance,
            isSealed ? LogSegmentStates.Sealed : LogSegmentStates.Open,
            complete,
            Path.GetFileName(path),
            scanned.Bytes,
            scanned.Runs.Sum(run => run.Count),
            scanned.Runs,
            scanned.Entries.Count == 0 ? 0 : scanned.Entries[0].Record.Sequence,
            scanned.Entries.Count == 0 ? 0 : scanned.Entries[^1].Record.Sequence,
            scanned.Entries.Count == 0 ? null : scanned.Entries[0].Record.Timestamp,
            scanned.Entries.Count == 0 ? null : scanned.Entries[^1].Record.Timestamp,
            scanned.Entries.Count == 0 ? null : scanned.Entries[0].Record.ReceiptTimestamp,
            scanned.Entries.Count == 0 ? null : scanned.Entries[^1].Record.ReceiptTimestamp,
            scanned.Runs.Count == 0 ? 0 : scanned.Runs[0].FirstPosition,
            scanned.Runs.Count == 0 ? 0 : scanned.Runs[^1].LastPosition,
            scanned.Levels,
            scanned.Subsystems,
            scanned.Bloom,
            sha256,
            PruningIntact: true);
    }

    private static string ComputeDigestPrefix(string path, long bytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[Math.Min(bytes, 64 * 1024)];
        var remaining = bytes;
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        while (remaining > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void TruncateFile(string path, long bytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > bytes)
        {
            stream.SetLength(bytes);
        }

        stream.Flush(flushToDisk: true);
    }

    private sealed class ScannedPrefix(
        IReadOnlyList<LogPositionRun> runs,
        long bytes,
        IReadOnlyList<(long Position, LogRecord Record)> entries)
    {
        public IReadOnlyList<LogPositionRun> Runs { get; } = runs;

        public long Bytes { get; } = bytes;

        public IReadOnlyList<(long Position, LogRecord Record)> Entries { get; } = entries;

        public Dictionary<LogLevel, long> Levels { get; } = BuildLevels(entries);

        public IReadOnlyList<LogSubsystem> Subsystems { get; } = entries
            .Select(entry => entry.Record.Subsystem)
            .Distinct()
            .Order()
            .ToArray();

        public CorrelationBloom Bloom { get; } = BuildBloom(entries);

        private static Dictionary<LogLevel, long> BuildLevels(
            IReadOnlyList<(long Position, LogRecord Record)> entries)
        {
            Dictionary<LogLevel, long> levels = Enum.GetValues<LogLevel>().ToDictionary(level => level, _ => 0L);
            foreach ((long Position, LogRecord Record) entry in entries)
            {
                levels[entry.Record.Level]++;
            }

            return levels;
        }

        private static CorrelationBloom BuildBloom(
            IReadOnlyList<(long Position, LogRecord Record)> entries)
        {
            return JsonlSegmentPlanner.BuildBloom(
                entries.Select(entry => entry.Record.CorrelationId));
        }
    }

    private sealed record PreparedRecord(LogRecord Record, byte[] Line);

    private sealed class ActiveSegment : IDisposable
    {
        public ActiveSegment(
            string stem,
            string process,
            string instance,
            string fileName,
            FileStream stream)
        {
            Stem = stem;
            Process = process;
            Instance = instance;
            FileName = fileName;
            Stream = stream;
        }

        public void Dispose() => Stream.Dispose();

        public string Stem { get; }

        public string Process { get; }

        public string Instance { get; }

        public string FileName { get; }

        public string MetaFileName => FileName + ".meta.json";

        public FileStream Stream { get; }

        public long Bytes { get; set; }

        public long Records { get; set; }

        public IReadOnlyList<LogPositionRun> Runs { get; set; } = [];

        public long FirstSequence { get; set; }

        public long LastSequence { get; set; }

        public DateTimeOffset? FirstTimestamp { get; set; }

        public DateTimeOffset? LastTimestamp { get; set; }

        public DateTimeOffset? FirstReceipt { get; set; }

        public DateTimeOffset? LastReceipt { get; set; }

        public long FirstPosition { get; set; }

        public long LastPosition { get; set; }

        public long[] Levels { get; } = new long[Enum.GetValues<LogLevel>().Length];

        public HashSet<LogSubsystem> Subsystems { get; } = [];

        public byte[] Bloom { get; } = new byte[BloomBits / 8];

        public DateTimeOffset CreatedDate { get; set; }

        public DateTimeOffset LastWrite { get; set; }
    }
}
