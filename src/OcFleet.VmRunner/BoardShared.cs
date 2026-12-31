using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner;

internal sealed class BoardException(string message) : VmRunnerException("board_failed", message);

internal sealed class BoardCommandRunner(IProcessPort process)
{
    public ProcessResult Run(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null,
        string? label = null)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            arguments[0],
            arguments.Skip(1).ToArray(),
            workingDirectory,
            Environment: environment));
        if (!result.Succeeded)
        {
            var detail = result.StdErr.Trim();
            if (detail.Length == 0)
            {
                detail = $"exit {result.ExitCode}";
            }

            throw new BoardException($"{label ?? arguments[0]} failed: {detail}");
        }

        return result;
    }

    public IProcessHandle Start(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null) =>
        process.Start(new ProcessRequest(
            arguments[0],
            arguments.Skip(1).ToArray(),
            workingDirectory,
            Environment: environment));
}

internal sealed record ReadyState(
    string Board,
    int Columns,
    int Cards,
    string? Filter,
    string? Detail,
    bool Sync,
    string? Error,
    int Pid,
    DateTimeOffset ReadyAt,
    string? Screenshot);

internal sealed record ReadyExpectation(
    string Board,
    int Columns,
    int Cards,
    string? Filter,
    string? Detail,
    bool Sync,
    string? ErrorContains)
{
    public static ReadyExpectation DefaultPayload { get; } =
        new("oc-fleet-demo", 8, 10, null, null, true, null);

    public static ReadyExpectation DetailPayload { get; } =
        new("oc-fleet-demo", 8, 1, "example-task-05", "example-task-05", true, null);

    public static ReadyExpectation DefaultPayloadForRoot(string root)
    {
        ArgumentNullException.ThrowIfNull(root);

        return DefaultPayload with { Board = BoardNameForRoot(root) };
    }

    public static string BoardNameForRoot(string root)
    {
        ArgumentNullException.ThrowIfNull(root);

        return Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
    }

    public static ReadyExpectation Refreshed(string board, int cards) =>
        new(board, 8, cards, null, null, true, null);

    public static ReadyExpectation MissingBoard(string board, int cards) =>
        new(board, 8, cards, null, null, true, "no fleet board");
}

internal static class ReadyPayload
{
    public static ReadyState Validate(byte[] bytes, ReadyExpectation expectation, string path)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException error)
        {
            throw new BoardException($"ready signal {path} is not valid JSON: {error.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new BoardException($"ready signal {path} is not a JSON object");
            }

            RequireString(root, "board", expectation.Board, path);
            RequireInt(root, "columns", expectation.Columns, path);
            RequireInt(root, "cards", expectation.Cards, path);
            RequireNullableString(root, "filter", expectation.Filter, path);
            RequireNullableString(root, "detail", expectation.Detail, path);
            RequireBool(root, "sync", expectation.Sync, path);
            CheckError(root, expectation, path);
            var pid = RequirePositiveInt(root, "pid", path);
            DateTimeOffset readyAt = RequireTimestamp(root, "readyAt", path);
            var screenshot = NullableString(root, "screenshot");
            return new ReadyState(
                expectation.Board,
                expectation.Columns,
                expectation.Cards,
                expectation.Filter,
                expectation.Detail,
                expectation.Sync,
                NullableString(root, "error"),
                pid,
                readyAt,
                screenshot);
        }
    }

    public static byte[] NormalizedEvidence() =>
        Encoding.UTF8.GetBytes(
            "{\"board\":\"oc-fleet-demo\",\"cards\":10,\"columns\":8,\"detail\":\"example-task-05\","
            + "\"detailCards\":1,\"detailScreenshot\":\"board-prototype-detail.png\","
            + "\"topologicalScreenshot\":\"board-prototype-topological.png\","
            + "\"cycleWarningScreenshot\":\"board-prototype-cycle-warning.png\","
            + "\"screenshot\":\"board-prototype.png\",\"sync\":true}\n");

    private static void CheckError(JsonElement root, ReadyExpectation expectation, string path)
    {
        var error = NullableString(root, "error");
        if (expectation.ErrorContains is null)
        {
            if (error is not null)
            {
                throw new BoardException($"ready signal {path} has unexpected error");
            }

            return;
        }

        if (error?.Contains(expectation.ErrorContains, StringComparison.Ordinal) != true)
        {
            throw new BoardException(
                $"ready signal {path} error does not contain '{expectation.ErrorContains}'");
        }
    }

    private static string? NullableString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => throw new BoardException($"ready signal field '{name}' is not a string or null"),
        };
    }

    private static void RequireString(JsonElement root, string name, string expected, string path)
    {
        if (!root.TryGetProperty(name, out JsonElement value)
            || value.ValueKind != JsonValueKind.String
            || !string.Equals(value.GetString(), expected, StringComparison.Ordinal))
        {
            throw new BoardException($"ready signal {path} has unexpected {name}");
        }
    }

    private static void RequireNullableString(JsonElement root, string name, string? expected, string path)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
        {
            throw new BoardException($"ready signal {path} is missing {name}");
        }

        var valid = expected is null
            ? value.ValueKind == JsonValueKind.Null
            : value.ValueKind == JsonValueKind.String
                && string.Equals(value.GetString(), expected, StringComparison.Ordinal);
        if (!valid)
        {
            throw new BoardException($"ready signal {path} has unexpected {name}");
        }
    }

    private static void RequireInt(JsonElement root, string name, int expected, string path)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var actual) || actual != expected)
        {
            throw new BoardException($"ready signal {path} has unexpected {name}");
        }
    }

    private static int RequirePositiveInt(JsonElement root, string name, string path)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var actual) || actual <= 0)
        {
            throw new BoardException($"ready signal {path} does not include a positive {name}");
        }

        return actual;
    }

    private static void RequireBool(JsonElement root, string name, bool expected, string path)
    {
        if (!root.TryGetProperty(name, out JsonElement value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || value.GetBoolean() != expected)
        {
            throw new BoardException($"ready signal {path} has unexpected {name}");
        }
    }

    private static DateTimeOffset RequireTimestamp(JsonElement root, string name, string path)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsed))
        {
            throw new BoardException($"ready signal {path} does not include a valid {name}");
        }

        return parsed;
    }
}

internal static class PngValidator
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly (int R, int G, int B, int Minimum, string Name)[] RequiredColors =
    [
        (26, 29, 39, 1000, "panel"),
        (34, 38, 52, 1000, "card"),
        (43, 48, 64, 100, "line"),
        (230, 232, 239, 500, "text"),
        (152, 160, 179, 200, "muted"),
    ];

    private static readonly (int R, int G, int B, int Minimum, string Name)[] DefaultAccents =
    [
        (122, 162, 247, 100, "doing accent"),
        (158, 206, 106, 100, "ready accent"),
        (187, 154, 247, 100, "review accent"),
        (247, 118, 142, 100, "blocked accent"),
        (125, 207, 255, 100, "backlog accent"),
        (154, 165, 206, 100, "done accent"),
        (209, 154, 102, 100, "cancelled accent"),
        (122, 129, 153, 100, "archived accent"),
    ];

    private static readonly (int R, int G, int B, int Minimum, string Name)[] DetailAccents =
    [
        (187, 154, 247, 100, "review accent"),
    ];

    public static void Validate(byte[] data, bool detail, string label)
    {
        Image image = Decode(data, label);
        var total = image.Pixels.Length;
        var counts = new Dictionary<int, int>();
        foreach (var pixel in image.Pixels)
        {
            counts[pixel] = counts.GetValueOrDefault(pixel) + 1;
        }

        RequireColor(counts, 17, 19, 26, total / 4, "background", label);
        foreach ((int R, int G, int B, int Minimum, string Name) color in RequiredColors)
        {
            RequireColor(counts, color.R, color.G, color.B, color.Minimum, color.Name, label);
        }

        (int R, int G, int B, int Minimum, string Name)[] accents = detail ? DetailAccents : DefaultAccents;
        foreach ((int R, int G, int B, int Minimum, string Name) color in accents)
        {
            RequireColor(counts, color.R, color.G, color.B, color.Minimum, color.Name, label);
        }

        if (!detail)
        {
            RequireColor(counts, 224, 175, 104, 20, "warning", label);
        }

        if (counts.Count < 500)
        {
            throw new BoardException($"screenshot {label} has only {counts.Count} distinct colors; expected at least 500");
        }
    }

    public static void ValidateHeader(byte[] data, string label)
    {
        _ = ParseHeader(data, label);
    }

    private static void RequireColor(
        Dictionary<int, int> counts,
        int r,
        int g,
        int b,
        int minimum,
        string name,
        string label)
    {
        var key = (r << 16) | (g << 8) | b;
        if (counts.GetValueOrDefault(key) < minimum)
        {
            throw new BoardException($"screenshot {label} is missing the required {name} palette");
        }
    }

    private sealed record Header(int Width, int Height, int ColorType, byte[] Compressed);

    private sealed record Image(int Width, int Height, int[] Pixels);

    private static Header ParseHeader(byte[] data, string label)
    {
        if (data.Length < 1024 || !data.AsSpan(0, Signature.Length).SequenceEqual(Signature))
        {
            throw new BoardException($"screenshot {label} is not a valid PNG artifact");
        }

        var offset = 8;
        var width = 0;
        var height = 0;
        var bitDepth = 0;
        var colorType = 0;
        var interlace = 0;
        var sawHeader = false;
        using var compressed = new MemoryStream();
        while (offset + 12 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            if (length > (uint)(data.Length - offset - 12))
            {
                throw new BoardException($"screenshot {label} has a truncated PNG chunk");
            }

            var type = Encoding.ASCII.GetString(data, offset + 4, 4);
            var payload = offset + 8;
            if (type == "IHDR")
            {
                if (sawHeader || length != 13)
                {
                    throw new BoardException($"screenshot {label} has an invalid IHDR chunk");
                }

                sawHeader = true;
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(payload, 4));
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(payload + 4, 4));
                bitDepth = data[payload + 8];
                colorType = data[payload + 9];
                interlace = data[payload + 12];
            }
            else if (type == "IDAT")
            {
                compressed.Write(data, payload, (int)length);
            }
            else if (type == "IEND")
            {
                break;
            }

            offset += 12 + (int)length;
        }

        ValidateHeaderFields(label, sawHeader, width, height, bitDepth, colorType, interlace);
        return new Header(width, height, colorType, compressed.ToArray());
    }

    private static void ValidateHeaderFields(
        string label,
        bool sawHeader,
        int width,
        int height,
        int bitDepth,
        int colorType,
        int interlace)
    {
        if (!sawHeader)
        {
            throw new BoardException($"screenshot {label} has no PNG header");
        }

        if (width <= 0 || height <= 0 || width < 1200 || height < 800)
        {
            throw new BoardException($"screenshot {label} has unsupported dimensions {width}x{height}");
        }

        if (bitDepth != 8)
        {
            throw new BoardException($"screenshot {label} has unsupported PNG bit depth {bitDepth}");
        }

        if (colorType is not (2 or 6))
        {
            throw new BoardException($"screenshot {label} has unsupported PNG color type {colorType}");
        }

        if (interlace != 0)
        {
            throw new BoardException($"screenshot {label} is an unsupported interlaced PNG");
        }
    }

    private static Image Decode(byte[] data, string label)
    {
        Header header = ParseHeader(data, label);
        using var input = new MemoryStream(header.Compressed, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var inflated = new MemoryStream();
        zlib.CopyTo(inflated);
        var raw = inflated.ToArray();
        var channels = header.ColorType == 6 ? 4 : 3;
        var stride = header.Width * channels;
        var expected = header.Height * (stride + 1);
        if (raw.Length != expected)
        {
            throw new BoardException($"screenshot {label} has an invalid decoded size");
        }

        var pixels = new int[header.Width * header.Height];
        var previous = new byte[stride];
        var current = new byte[stride];
        var rowOffset = 0;
        for (var y = 0; y < header.Height; y++)
        {
            var filter = raw[rowOffset];
            rowOffset++;
            Array.Copy(raw, rowOffset, current, 0, stride);
            rowOffset += stride;
            Unfilter(filter, current, previous, channels, label);
            for (var x = 0; x < header.Width; x++)
            {
                var index = x * channels;
                pixels[(y * header.Width) + x] = (current[index] << 16) | (current[index + 1] << 8) | current[index + 2];
            }

            (previous, current) = (current, previous);
        }

        return new Image(header.Width, header.Height, pixels);
    }

    private static void Unfilter(byte filter, byte[] row, byte[] previous, int channels, string label)
    {
        for (var index = 0; index < row.Length; index++)
        {
            var left = index >= channels ? row[index - channels] : 0;
            var up = previous[index];
            var upLeft = index >= channels ? previous[index - channels] : 0;
            row[index] = filter switch
            {
                0 => row[index],
                1 => (byte)(row[index] + left),
                2 => (byte)(row[index] + up),
                3 => (byte)(row[index] + ((left + up) >> 1)),
                4 => (byte)(row[index] + Paeth(left, up, upLeft)),
                _ => throw new BoardException($"screenshot {label} uses an unsupported PNG filter"),
            };
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var pLeft = Math.Abs(estimate - left);
        var pUp = Math.Abs(estimate - up);
        var pUpLeft = Math.Abs(estimate - upLeft);
        if (pLeft <= pUp && pLeft <= pUpLeft)
        {
            return left;
        }

        return pUp <= pUpLeft ? up : upLeft;
    }
}

internal sealed class EnvironmentHostGuard(GuestGuard guard, Func<IReadOnlyDictionary<string, string?>> environment, Func<string> workingDirectory) : IHostGuard
{
    public GuardResult Verify(string surface) => guard.Verify(surface, environment(), workingDirectory());
}

internal sealed class BoardAppLauncher(
    IProcessPort process,
    IWaiter waiter,
    IClock clock,
    int pollAttempts = 300,
    Func<string, byte[]>? readFile = null)
{
    private readonly Func<string, byte[]> _readFile = readFile ?? File.ReadAllBytes;
    public IProcessHandle Start(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null) =>
        process.Start(new ProcessRequest(
            executable,
            arguments,
            workingDirectory,
            Environment: environment));

    public ReadyState WaitForReady(
        IProcessHandle handle,
        string readyFile,
        ReadyExpectation expectation,
        DateTimeOffset? after = null)
    {
        BoardException? last = null;
        for (var attempt = 0; attempt < pollAttempts; attempt++)
        {
            if (handle.HasExited)
            {
                var stderr = handle.ReadStandardError().Trim();
                throw new BoardException(
                    $"native host exited before signaling ready (exit {handle.ExitCode}): {stderr}");
            }

            if (TryReadReady(readyFile, expectation, after, out ReadyState? ready, out BoardException? failure))
            {
                return ready!;
            }

            if (failure is not null)
            {
                last = failure;
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(50));
        }

        throw last ?? new BoardException($"native host did not signal ready within the timeout: {readyFile}");
    }

    private bool TryReadReady(
        string readyFile,
        ReadyExpectation expectation,
        DateTimeOffset? after,
        out ReadyState? ready,
        out BoardException? failure)
    {
        ready = null;
        failure = null;
        if (!File.Exists(readyFile))
        {
            return false;
        }

        try
        {
            var bytes = _readFile(readyFile);
            if (bytes.Length == 0)
            {
                return false;
            }

            ReadyState state = ReadyPayload.Validate(bytes, expectation, readyFile);
            if (after is not null && state.ReadyAt <= after.Value)
            {
                return false;
            }

            ready = state;
            return true;
        }
        catch (IOException error)
        {
            failure = new BoardException($"cannot read ready signal: {error.Message}");
            return false;
        }
        catch (BoardException error)
        {
            failure = error;
            return false;
        }
    }

    public static void WaitForExit(IProcessHandle handle, int timeoutMilliseconds, string label)
    {
        if (!handle.WaitForExit(timeoutMilliseconds))
        {
            handle.Kill();
            throw new BoardException($"{label} timed out waiting for the native host to exit");
        }

        if (handle.ExitCode != 0)
        {
            var stderr = handle.ReadStandardError().Trim();
            throw new BoardException($"{label} exited with status {handle.ExitCode}: {stderr}");
        }
    }

    public void Sleep(int milliseconds) => waiter.Sleep(TimeSpan.FromMilliseconds(milliseconds));

    public DateTimeOffset Now => clock.UtcNow;
}
