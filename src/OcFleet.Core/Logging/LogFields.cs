using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OcFleet.Core.Logging;

/// <summary>
/// One typed, bounded attribute value. The schema permits integers, booleans,
/// text up to 400 characters, and arrays of at most 20 values with a maximum
/// nesting depth of three. No arbitrary objects or exception payloads fit.
/// </summary>
[JsonConverter(typeof(LogValueJsonConverter))]
public sealed record LogValue
{
    private LogValue(
        LogValueKind kind,
        long integerValue,
        bool booleanValue,
        string? text,
        IReadOnlyList<LogValue>? items)
    {
        Kind = kind;
        IntegerValue = integerValue;
        BooleanValue = booleanValue;
        Text = text;
        Items = items;
    }

    public LogValueKind Kind { get; }

    public long IntegerValue { get; }

    public bool BooleanValue { get; }

    public string? Text { get; }

    public IReadOnlyList<LogValue>? Items { get; }

    public static LogValue FromInteger(long value) =>
        new(LogValueKind.Number, value, false, null, null);

    public static LogValue FromBoolean(bool value) =>
        new(LogValueKind.Boolean, 0, value, null, null);

    public static LogValue FromText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 400)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "log text is limited to 400 characters");
        }

        return new(LogValueKind.Text, 0, false, value, null);
    }

    public static LogValue FromArray(params LogValue[] items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Length > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(items), "log arrays are limited to 20 items");
        }

        var copy = new LogValue[items.Length];
        for (var index = 0; index < items.Length; index++)
        {
            copy[index] = items[index] ?? throw new ArgumentException("log array items cannot be null", nameof(items));
        }

        return new(LogValueKind.Array, 0, false, null, Array.AsReadOnly(copy));
    }
}

/// <summary>
/// Immutable allowlisted attribute map. Field names are lower snake case and
/// unique; values carry their own type and bound.
/// </summary>
[JsonConverter(typeof(LogFieldsJsonConverter))]
public sealed partial record LogFields
{
    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldName();

    private LogFields(IReadOnlyDictionary<string, LogValue> values)
    {
        Values = values;
    }

    public static LogFields Empty { get; } = new(
        new ReadOnlyDictionary<string, LogValue>(
            new SortedDictionary<string, LogValue>(StringComparer.Ordinal)));

    public IReadOnlyDictionary<string, LogValue> Values { get; }

    public LogFields(IEnumerable<KeyValuePair<string, LogValue>> values)
        : this(Validate(values))
    {
    }

    public static LogFields From(params (string Key, LogValue Value)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var pairs = new KeyValuePair<string, LogValue>[fields.Length];
        for (var index = 0; index < fields.Length; index++)
        {
            pairs[index] = new KeyValuePair<string, LogValue>(fields[index].Key, fields[index].Value);
        }

        return new LogFields(pairs);
    }

    private static ReadOnlyDictionary<string, LogValue> Validate(
        IEnumerable<KeyValuePair<string, LogValue>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var map = new SortedDictionary<string, LogValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, LogValue> pair in values)
        {
            if (!FieldName().IsMatch(pair.Key))
            {
                throw new ArgumentException($"invalid log field name '{pair.Key}'", nameof(values));
            }

            if (pair.Value is null)
            {
                throw new ArgumentException($"log field '{pair.Key}' has no value", nameof(values));
            }

            if (Depth(pair.Value) > 3)
            {
                throw new ArgumentException($"log field '{pair.Key}' exceeds nesting depth 3", nameof(values));
            }

            map.Add(pair.Key, pair.Value);
        }

        return new ReadOnlyDictionary<string, LogValue>(map);
    }

    private static int Depth(LogValue value)
    {
        if (value.Kind != LogValueKind.Array)
        {
            return 1;
        }

        IReadOnlyList<LogValue> items = value.Items!;
        if (items.Count == 0)
        {
            return 2;
        }

        var deepest = 0;
        foreach (LogValue item in items)
        {
            var depth = Depth(item);
            if (depth > deepest)
            {
                deepest = depth;
            }
        }

        return 1 + deepest;
    }
}

/// <summary>JSON shape for a typed attribute value.</summary>
public sealed class LogValueJsonConverter : JsonConverter<LogValue>
{
    public override LogValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return LogValue.FromInteger(reader.GetInt64());
            case JsonTokenType.True:
                return LogValue.FromBoolean(true);
            case JsonTokenType.False:
                return LogValue.FromBoolean(false);
            case JsonTokenType.String:
                return LogValue.FromText(reader.GetString()!);
            case JsonTokenType.StartArray:
                var items = new List<LogValue>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    items.Add(Read(ref reader, typeof(LogValue), options));
                }

                if (items.Count > 20)
                {
                    throw new JsonException("log attribute array exceeds 20 items");
                }

                return LogValue.FromArray([.. items]);
            default:
                throw new JsonException("unsupported log attribute token");
        }
    }

    public override void Write(Utf8JsonWriter writer, LogValue value, JsonSerializerOptions options)
    {
        switch (value.Kind)
        {
            case LogValueKind.Number:
                writer.WriteNumberValue(value.IntegerValue);
                break;
            case LogValueKind.Boolean:
                writer.WriteBooleanValue(value.BooleanValue);
                break;
            case LogValueKind.Text:
                writer.WriteStringValue(value.Text);
                break;
            case LogValueKind.Array:
                writer.WriteStartArray();
                foreach (LogValue item in value.Items!)
                {
                    Write(writer, item, options);
                }

                writer.WriteEndArray();
                break;
            default:
                throw new JsonException("unsupported log attribute kind");
        }
    }
}

/// <summary>JSON shape for the attribute map.</summary>
public sealed class LogFieldsJsonConverter : JsonConverter<LogFields>
{
    public override LogFields Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("log attributes must be an object");
        }

        var fields = new List<KeyValuePair<string, LogValue>>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var key = reader.GetString()!;
            reader.Read();
            fields.Add(new KeyValuePair<string, LogValue>(
                key,
                JsonSerializer.Deserialize<LogValue>(ref reader, options)!));
        }

        return new LogFields(fields);
    }

    public override void Write(Utf8JsonWriter writer, LogFields value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (KeyValuePair<string, LogValue> pair in value.Values)
        {
            writer.WritePropertyName(pair.Key);
            JsonSerializer.Serialize(writer, pair.Value, options);
        }

        writer.WriteEndObject();
    }
}
