using System.Text.Json;
using System.Text.Json.Serialization;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Version-one sidecar metadata encoding. The durable position runs, byte
/// count, and record count are required; pruning fields degrade independently
/// so a damaged histogram or Bloom filter causes a scan rather than a lost
/// segment. Parsing never repairs or rewrites storage.
/// </summary>
public static class JsonlSegmentMeta
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new LogTimestampConverter() },
    };

    public static byte[] Serialize(LogSegmentMeta meta)
    {
        ArgumentNullException.ThrowIfNull(meta);
        var dto = new MetaDto
        {
            Version = meta.Version,
            Process = meta.Process,
            Instance = meta.Instance,
            State = meta.State,
            Complete = meta.Complete,
            File = meta.File,
            Bytes = meta.Bytes,
            Records = meta.Records,
            PositionRuns = meta.PositionRuns
                .Select(run => new[] { run.FirstPosition, run.Count })
                .ToList(),
            FirstSequence = meta.FirstSequence,
            LastSequence = meta.LastSequence,
            FirstTimestamp = meta.FirstTimestamp,
            LastTimestamp = meta.LastTimestamp,
            FirstReceiptTimestamp = meta.FirstReceiptTimestamp,
            LastReceiptTimestamp = meta.LastReceiptTimestamp,
            FirstPosition = meta.FirstPosition,
            LastPosition = meta.LastPosition,
            Levels = meta.Levels.ToDictionary(
                pair => JsonlSegmentPlanner.LevelName(pair.Key),
                pair => pair.Value,
                StringComparer.Ordinal),
            Subsystems = meta.Subsystems
                .Select(subsystem => subsystem.ToString().ToLowerInvariant())
                .ToList(),
            CorrelationBloom = meta.CorrelationBloom is null
                ? null
                : new BloomDto
                {
                    Bits = meta.CorrelationBloom.Bits,
                    Hashes = meta.CorrelationBloom.Hashes,
                    Encoding = meta.CorrelationBloom.Encoding,
                    Value = meta.CorrelationBloom.Value,
                },
            Sha256 = meta.Sha256,
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, Options);
    }

    /// <summary>
    /// Parses metadata for the expected segment file. Returns null when the
    /// required map is unparseable or internally inconsistent; optional pruning
    /// damage yields a meta with <see cref="LogSegmentMeta.PruningIntact"/>
    /// false. File-name mismatch and unknown schema versions are corruption.
    /// </summary>
    public static LogSegmentMeta? TryParse(string json, string expectedFile)
    {
        ArgumentNullException.ThrowIfNull(expectedFile);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        MetaDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<MetaDto>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }

        dto = ValidateHeader(dto, expectedFile);
        if (dto is null)
        {
            return null;
        }

        List<LogPositionRun>? runs = ParseRuns(dto.PositionRuns!);
        if (runs is null)
        {
            return null;
        }

        var levels = new Dictionary<LogLevel, long>();
        var levelsIntact = ParseLevels(dto.Levels, levels);
        var subsystems = new List<LogSubsystem>();
        var subsystemsIntact = ParseSubsystems(dto.Subsystems, subsystems);
        CorrelationBloom? bloom = null;
        var bloomIntact = ParseBloom(dto.CorrelationBloom, out bloom);
        var pruningIntact = levelsIntact && subsystemsIntact && bloomIntact;
        var meta = new LogSegmentMeta(
            dto.Version,
            dto.Process!,
            dto.Instance!,
            dto.State!,
            dto.Complete,
            dto.File!,
            dto.Bytes,
            dto.Records,
            runs,
            dto.FirstSequence,
            dto.LastSequence,
            dto.FirstTimestamp,
            dto.LastTimestamp,
            dto.FirstReceiptTimestamp,
            dto.LastReceiptTimestamp,
            dto.FirstPosition,
            dto.LastPosition,
            levels,
            subsystems,
            bloom,
            dto.Sha256,
            pruningIntact);
        return meta.HasIntactPositionMap ? meta : null;
    }

    private static MetaDto? ValidateHeader(MetaDto? dto, string expectedFile)
    {
        if (dto is null
            || dto.Version != LogLimits.SchemaVersion
            || dto.Bytes < 0
            || dto.Records < 0
            || dto.PositionRuns is null)
        {
            return null;
        }

        return ValidateIdentity(dto, expectedFile);
    }

    private static MetaDto? ValidateIdentity(MetaDto dto, string expectedFile)
    {
        if (string.IsNullOrEmpty(dto.Process)
            || string.IsNullOrEmpty(dto.Instance)
            || (dto.State != LogSegmentStates.Open && dto.State != LogSegmentStates.Sealed)
            || string.IsNullOrEmpty(dto.File)
            || !string.Equals(dto.File, expectedFile, StringComparison.Ordinal))
        {
            return null;
        }

        return dto;
    }

    private static List<LogPositionRun>? ParseRuns(List<long[]> positionalRuns)
    {
        var runs = new List<LogPositionRun>(positionalRuns.Count);
        foreach (var run in positionalRuns)
        {
            if (run is null || run.Length != 2 || run[1] <= 0 || run[0] < 1)
            {
                return null;
            }

            runs.Add(new LogPositionRun(run[0], run[1]));
        }

        return runs;
    }

    private static bool ParseLevels(
        Dictionary<string, long>? source,
        Dictionary<LogLevel, long> levels)
    {
        if (source is null)
        {
            return false;
        }

        var intact = true;
        foreach (KeyValuePair<string, long> pair in source)
        {
            LogLevel? level = JsonlSegmentPlanner.ParseLevel(pair.Key);
            if (level is null || pair.Value < 0)
            {
                intact = false;
                continue;
            }

            levels[level.Value] = pair.Value;
        }

        if (levels.Count != Enum.GetValues<LogLevel>().Length)
        {
            intact = false;
        }

        return intact;
    }

    private static bool ParseSubsystems(
        List<string>? source,
        List<LogSubsystem> subsystems)
    {
        if (source is null)
        {
            return false;
        }

        var intact = true;
        foreach (var name in source)
        {
            if (!Enum.TryParse<LogSubsystem>(name, ignoreCase: true, out LogSubsystem subsystem)
                || !Enum.IsDefined(subsystem))
            {
                intact = false;
                continue;
            }

            if (!subsystems.Contains(subsystem))
            {
                subsystems.Add(subsystem);
            }
        }

        return intact;
    }

    private static bool ParseBloom(BloomDto? bloomDto, out CorrelationBloom? bloom)
    {
        bloom = null;
        if (bloomDto is null)
        {
            return false;
        }

        if (bloomDto.Bits <= 0
            || bloomDto.Hashes <= 0
            || !string.Equals(bloomDto.Encoding, "base64", StringComparison.Ordinal)
            || string.IsNullOrEmpty(bloomDto.Value))
        {
            return false;
        }

        try
        {
            _ = Convert.FromBase64String(bloomDto.Value);
            bloom = new CorrelationBloom(
                bloomDto.Bits,
                bloomDto.Hashes,
                bloomDto.Encoding!,
                bloomDto.Value!);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed class MetaDto
    {
        [JsonPropertyName("v")]
        public int Version { get; set; }

        [JsonPropertyName("proc")]
        public string? Process { get; set; }

        [JsonPropertyName("inst")]
        public string? Instance { get; set; }

        [JsonPropertyName("state")]
        public string? State { get; set; }

        [JsonPropertyName("complete")]
        public bool Complete { get; set; }

        [JsonPropertyName("file")]
        public string? File { get; set; }

        [JsonPropertyName("bytes")]
        public long Bytes { get; set; }

        [JsonPropertyName("records")]
        public long Records { get; set; }

        [JsonPropertyName("position_runs")]
        public List<long[]>? PositionRuns { get; set; }

        [JsonPropertyName("first_seq")]
        public long FirstSequence { get; set; }

        [JsonPropertyName("last_seq")]
        public long LastSequence { get; set; }

        [JsonPropertyName("first_ts")]
        public DateTimeOffset? FirstTimestamp { get; set; }

        [JsonPropertyName("last_ts")]
        public DateTimeOffset? LastTimestamp { get; set; }

        [JsonPropertyName("first_rt")]
        public DateTimeOffset? FirstReceiptTimestamp { get; set; }

        [JsonPropertyName("last_rt")]
        public DateTimeOffset? LastReceiptTimestamp { get; set; }

        [JsonPropertyName("first_pos")]
        public long FirstPosition { get; set; }

        [JsonPropertyName("last_pos")]
        public long LastPosition { get; set; }

        [JsonPropertyName("levels")]
        public Dictionary<string, long>? Levels { get; set; }

        [JsonPropertyName("subsystems")]
        public List<string>? Subsystems { get; set; }

        [JsonPropertyName("correlation_bloom")]
        public BloomDto? CorrelationBloom { get; set; }

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; set; }
    }

    private sealed class BloomDto
    {
        [JsonPropertyName("bits")]
        public int Bits { get; set; }

        [JsonPropertyName("hashes")]
        public int Hashes { get; set; }

        [JsonPropertyName("encoding")]
        public string? Encoding { get; set; }

        [JsonPropertyName("value")]
        public string? Value { get; set; }
    }
}
