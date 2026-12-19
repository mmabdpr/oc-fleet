using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcFleet.Core.Logging;

/// <summary>
/// Immutable structured record. Producers omit receipt time; only the
/// collector stamps it. The field order and names are the version-one wire
/// schema; every field is bounded by the catalog and record cap.
/// </summary>
public sealed record LogRecord
{
    [JsonPropertyName("v")]
    public int Version { get; init; } = LogLimits.SchemaVersion;

    [JsonPropertyName("ts")]
    public required DateTimeOffset Timestamp { get; init; }

    [JsonPropertyName("rt")]
    [JsonConverter(typeof(LogTimestampConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReceiptTimestamp { get; init; }

    [JsonPropertyName("seq")]
    public required long Sequence { get; init; }

    [JsonPropertyName("inst")]
    public required string Instance { get; init; }

    [JsonPropertyName("proc")]
    public required LogProcess Process { get; init; }

    [JsonPropertyName("build")]
    public required string Build { get; init; }

    [JsonPropertyName("lvl")]
    public required LogLevel Level { get; init; }

    [JsonPropertyName("sub")]
    public required LogSubsystem Subsystem { get; init; }

    [JsonPropertyName("evt")]
    public required string Event { get; init; }

    [JsonPropertyName("out")]
    public LogOutcome? Outcome { get; init; }

    [JsonPropertyName("dur_us")]
    public long? DurationMicroseconds { get; init; }

    [JsonPropertyName("try")]
    public int Attempt { get; init; } = 1;

    [JsonPropertyName("err")]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("corr")]
    public required string CorrelationId { get; init; }

    [JsonPropertyName("span")]
    public required string SpanId { get; init; }

    [JsonPropertyName("parent")]
    public string? ParentSpanId { get; init; }

    [JsonPropertyName("ws")]
    public string? WorkspaceRef { get; init; }

    [JsonPropertyName("task")]
    public string? TaskRef { get; init; }

    [JsonPropertyName("session")]
    public string? SessionRef { get; init; }

    [JsonPropertyName("attrs")]
    public required LogFields Attributes { get; init; }
}

/// <summary>UTC RFC 3339 timestamp with microseconds and a literal Z.</summary>
public sealed class LogTimestampConverter : JsonConverter<DateTimeOffset>
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    public override DateTimeOffset Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            throw new JsonException("timestamp value is missing");
        }

        return DateTimeOffset.Parse(
            reader.GetString()!,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
    }

    public override void Write(
        Utf8JsonWriter writer,
        DateTimeOffset value,
        JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToUniversalTime().ToString(Format, CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Canonical JSON encoding used to enforce the record and batch byte caps and
/// to freeze the version-one wire fixture. No I/O is performed here.
/// </summary>
public static class LogRecordJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower),
            new LogTimestampConverter(),
            new LogValueJsonConverter(),
            new LogFieldsJsonConverter(),
        },
    };

    public static byte[] Serialize(LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return JsonSerializer.SerializeToUtf8Bytes(record, Options);
    }

    public static string SerializeToString(LogRecord record) =>
        JsonSerializer.Serialize(record, Options);

    public static int Measure(LogRecord record) => Serialize(record).Length;

    public static LogRecord Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize<LogRecord>(json, Options)
            ?? throw new JsonException("log record is missing");
    }
}
