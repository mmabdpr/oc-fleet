using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcFleet.Core.Logging;

/// <summary>
/// Owned loader for the shared logging catalog manifest. The manifest is the
/// cross-language declaration of event codes, default levels, subsystems, typed
/// field rules, closed domains, and allowed errors; the compiled
/// <see cref="LogCatalog.CreateCore"/> catalog is validated against it by a
/// registry-drift test so code and manifest cannot diverge silently.
/// </summary>
public static class LogCatalogJson
{
    public const string ManifestPath = "spec/logging/catalog.v1.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static LogCatalog Load(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var manifest = JsonSerializer.Deserialize<CatalogManifest>(json, SerializerOptions)
            ?? throw new JsonException("log catalog manifest is empty");
        return ToCatalog(manifest);
    }

    public static LogCatalog Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);
        return Load(reader.ReadToEnd());
    }

    private static LogCatalog ToCatalog(CatalogManifest manifest)
    {
        if (manifest.SchemaVersion != LogLimits.SchemaVersion)
        {
            throw new JsonException("unsupported log catalog schema version");
        }

        if (manifest.Events is null || manifest.Events.Count == 0)
        {
            throw new JsonException("log catalog manifest needs at least one event");
        }

        return new LogCatalog(manifest.Events.Select(ToDefinition));
    }

    private static LogEventDefinition ToDefinition(CatalogEvent source)
    {
        if (source.Fields is null)
        {
            throw new JsonException("log catalog event needs a field list");
        }

        var code = source.Code ?? throw new JsonException("log catalog event needs a code");
        var fields = new List<LogFieldDefinition>(source.Fields.Count);
        foreach (var field in source.Fields)
        {
            fields.Add(ToField(field));
        }

        return new LogEventDefinition(
            code,
            source.DefaultLevel,
            source.Subsystem,
            fields,
            source.AllowedErrors,
            source.Outcomes,
            source.AliasOf);
    }

    private static LogFieldDefinition ToField(CatalogField source)
    {
        var name = source.Name ?? throw new JsonException("log catalog field needs a name");
        return source.Kind switch
        {
            CatalogFieldKind.Number => LogFieldDefinition.Number(
                name,
                source.Minimum ?? long.MinValue,
                source.Maximum ?? long.MaxValue),
            CatalogFieldKind.Boolean => LogFieldDefinition.Boolean(name),
            CatalogFieldKind.Text => LogFieldDefinition.Text(
                name,
                (source.AllowedValues
                    ?? throw new JsonException("closed text fields need allowed values")).ToArray()),
            CatalogFieldKind.Token => LogFieldDefinition.Token(name, source.MaxLength ?? 64),
            _ => throw new JsonException("unsupported log catalog field kind"),
        };
    }

    private sealed class CatalogManifest
    {
        public int SchemaVersion { get; set; }

        public List<CatalogEvent>? Events { get; set; }
    }

    private sealed class CatalogEvent
    {
        public string? Code { get; set; }

        public string? AliasOf { get; set; }

        public LogLevel DefaultLevel { get; set; }

        public LogSubsystem Subsystem { get; set; }

        public List<CatalogField>? Fields { get; set; }

        public List<string>? AllowedErrors { get; set; }

        public List<LogOutcome>? Outcomes { get; set; }
    }

    private sealed class CatalogField
    {
        public string? Name { get; set; }

        public CatalogFieldKind Kind { get; set; }

        public long? Minimum { get; set; }

        public long? Maximum { get; set; }

        public int? MaxLength { get; set; }

        public List<string>? AllowedValues { get; set; }
    }

    private enum CatalogFieldKind
    {
        Number,
        Boolean,
        Text,
        Token,
    }
}
