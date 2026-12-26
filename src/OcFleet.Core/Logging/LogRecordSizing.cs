namespace OcFleet.Core.Logging;

/// <summary>
/// Sizing rules shared by producer admission and queue accounting. Wire bytes
/// are a conservative upper bound on the serialized batch frame, including the
/// reserved width of the dispatch-assigned sequence number, so the hot path
/// never serializes a record just to measure it. Retained bytes conservatively
/// bound the live object graph, so a record that serializes just under the
/// record cap but keeps hundreds of small separately allocated values is still
/// charged for the memory it retains.
/// </summary>
public static class LogRecordSizing
{
    private const int WireOverheadBytes = 1_024;
    private const int FieldWireOverheadBytes = 64;
    private const int ArrayItemWireOverheadBytes = 8;
    private const int MaxEscapedBytesPerChar = 6;
    private const int NumberWireBytes = 20;
    private const int BooleanWireBytes = 5;
    private const int NullWireBytes = 4;

    private const int RecordOverheadBytes = 256;
    private const int FieldEntryOverheadBytes = 64;
    private const int ValueOverheadBytes = 80;
    private const int ArrayItemOverheadBytes = 16;
    private const int TextOverheadBytes = 32;
    private const int CharBytes = 2;

    /// <summary>
    /// Conservative serialized-size bound. It is used as the queue's wire
    /// budget and as the fast record-cap check; only a record whose bound
    /// exceeds the cap is measured exactly before admission.
    /// </summary>
    public static int WireBytes(LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var total = WireOverheadBytes
            + WireText(record.Instance)
            + WireText(record.Build)
            + WireText(record.Event)
            + WireText(record.CorrelationId)
            + WireText(record.SpanId)
            + WireText(record.ParentSpanId)
            + WireText(record.WorkspaceRef)
            + WireText(record.TaskRef)
            + WireText(record.SessionRef)
            + WireText(record.ErrorCode);

        foreach (KeyValuePair<string, LogValue> pair in record.Attributes.Values)
        {
            total += FieldWireOverheadBytes + WireText(pair.Key) + WireValue(pair.Value);
        }

        return total + LogLimits.RecordSequenceReserveBytes;
    }

    public static int RetainedBytes(LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var total = RecordOverheadBytes
            + RetainedText(record.Instance)
            + RetainedText(record.Build)
            + RetainedText(record.Event)
            + RetainedText(record.CorrelationId)
            + RetainedText(record.SpanId)
            + RetainedText(record.ParentSpanId)
            + RetainedText(record.WorkspaceRef)
            + RetainedText(record.TaskRef)
            + RetainedText(record.SessionRef)
            + RetainedText(record.ErrorCode);

        foreach (KeyValuePair<string, LogValue> pair in record.Attributes.Values)
        {
            total += FieldEntryOverheadBytes + RetainedText(pair.Key) + Value(pair.Value);
        }

        return total;
    }

    private static int WireValue(LogValue value)
    {
        if (value.Kind == LogValueKind.Text)
        {
            return WireText(value.Text);
        }

        if (value.Kind == LogValueKind.Array)
        {
            var total = 2 + (ArrayItemWireOverheadBytes * value.Items!.Count);
            foreach (LogValue item in value.Items)
            {
                total += WireValue(item);
            }

            return total;
        }

        return value.Kind switch
        {
            LogValueKind.Number => NumberWireBytes,
            LogValueKind.Boolean => BooleanWireBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(value), "unknown log value kind"),
        };
    }

    private static int Value(LogValue value)
    {
        if (value.Kind == LogValueKind.Text)
        {
            return ValueOverheadBytes + RetainedText(value.Text);
        }

        if (value.Kind != LogValueKind.Array)
        {
            return ValueOverheadBytes;
        }

        var total = ValueOverheadBytes + (ArrayItemOverheadBytes * value.Items!.Count);
        foreach (LogValue item in value.Items)
        {
            total += Value(item);
        }

        return total;
    }

    private static int WireText(string? value) =>
        value is null
            ? NullWireBytes
            : 2 + (value.Length * MaxEscapedBytesPerChar);

    private static int RetainedText(string? value) =>
        value is null ? 0 : TextOverheadBytes + (value.Length * CharBytes);
}
