using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;

internal static class BoardTestData
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static byte[] DefaultPng => CreatePng();

    public static byte[] DetailPng => CreatePng(detail: true);

    public static byte[] CreatePng(
        int width = 1200,
        int height = 800,
        int colorType = 2,
        bool detail = false,
        Action<Dictionary<int, int>>? mutate = null,
        byte filterCycleStart = 0,
        int pins = 500,
        bool includeIend = true,
        int filterOverride = -1,
        bool unknownChunk = false)
    {
        var total = width * height;
        Dictionary<int, int> counts = CreateColorCounts(total, detail, pins, mutate);
        var pixels = FillPixels(total, counts, pins);
        var channels = colorType == 6 ? 4 : 3;
        var stride = width * channels;
        var raw = new byte[height * (stride + 1)];
        EncodeScanlines(width, height, channels, stride, pixels, raw, filterCycleStart, filterOverride);
        return BuildPng(width, height, 8, (byte)colorType, 0, raw, includeIend, unknownChunk);
    }

    private static Dictionary<int, int> CreateColorCounts(
        int total,
        bool detail,
        int pins,
        Action<Dictionary<int, int>>? mutate)
    {
        var counts = new Dictionary<int, int>()
        {
            [0x010203] = 0,
            [Rgb(17, 19, 26)] = 300_000,
            [Rgb(26, 29, 39)] = 10_000,
            [Rgb(34, 38, 52)] = 10_000,
            [Rgb(43, 48, 64)] = 1_000,
            [Rgb(230, 232, 239)] = 1_000,
            [Rgb(152, 160, 179)] = 1_000,
            [Rgb(122, 162, 247)] = 1_000,
            [Rgb(158, 206, 106)] = 1_000,
            [Rgb(187, 154, 247)] = 1_000,
            [Rgb(247, 118, 142)] = 1_000,
            [Rgb(125, 207, 255)] = 1_000,
            [Rgb(154, 165, 206)] = 1_000,
            [Rgb(209, 154, 102)] = 1_000,
            [Rgb(122, 129, 153)] = 1_000,
            [Rgb(224, 175, 104)] = 100,
        };
        if (detail)
        {
            counts[Rgb(224, 175, 104)] = 0;
        }

        var used = counts.Values.Sum() + pins;
        counts[0x010203] += total - used;
        mutate?.Invoke(counts);
        return counts;
    }

    private static int[] FillPixels(int total, Dictionary<int, int> counts, int pins)
    {
        var pixels = new int[total];
        var index = 0;
        foreach (KeyValuePair<int, int> entry in counts.OrderBy(pair => pair.Key))
        {
            for (var i = 0; i < entry.Value && index < total; i++)
            {
                pixels[index++] = entry.Key;
            }
        }

        for (var pin = 0; pin < pins; pin++)
        {
            if (index >= total)
            {
                break;
            }

            pixels[index++] = 0x400000 + pin;
        }

        while (index < total)
        {
            pixels[index++] = 0x010203;
        }

        return pixels;
    }

    private static void EncodeScanlines(
        int width,
        int height,
        int channels,
        int stride,
        int[] pixels,
        byte[] raw,
        byte filterCycleStart,
        int filterOverride)
    {
        var previous = new byte[stride];
        var current = new byte[stride];
        var position = 0;
        for (var y = 0; y < height; y++)
        {
            var filter = filterOverride >= 0 ? (byte)filterOverride : (byte)((y + filterCycleStart) % 5);
            raw[position++] = filter;
            for (var x = 0; x < width; x++)
            {
                var pixel = pixels[(y * width) + x];
                current[x * channels] = (byte)((pixel >> 16) & 0xFF);
                current[(x * channels) + 1] = (byte)((pixel >> 8) & 0xFF);
                current[(x * channels) + 2] = (byte)(pixel & 0xFF);
                if (channels == 4)
                {
                    current[(x * channels) + 3] = 255;
                }
            }

            ApplyFilter(filter, channels, current, previous, stride, raw, ref position);
            (previous, current) = (current, previous);
        }
    }

    private static void ApplyFilter(
        byte filter,
        int channels,
        byte[] current,
        byte[] previous,
        int stride,
        byte[] raw,
        ref int position)
    {
        for (var i = 0; i < stride; i++)
        {
            var left = i >= channels ? current[i - channels] : 0;
            var up = previous[i];
            var upLeft = i >= channels ? previous[i - channels] : 0;
            var value = current[i];
            raw[position++] = filter switch
            {
                0 => value,
                1 => (byte)(value - left),
                2 => (byte)(value - up),
                3 => (byte)(value - ((left + up) >> 1)),
                _ => (byte)(value - Paeth(left, up, upLeft)),
            };
        }
    }

    public static byte[] BuildPng(
        int width,
        int height,
        byte bitDepth,
        byte colorType,
        byte interlace,
        byte[]? raw = null,
        bool includeIend = true,
        bool unknownChunk = false,
        byte[]? compressedOverride = null)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = bitDepth;
        header[9] = colorType;
        header[12] = interlace;
        var compressed = compressedOverride ?? Compress(raw ?? []);
        using var output = new MemoryStream();
        output.Write(PngSignature);
        WriteChunk(output, "IHDR", header);
        if (unknownChunk)
        {
            WriteChunk(output, "JUNK", [1, 2, 3]);
        }

        WriteChunk(output, "IDAT", compressed);
        if (includeIend)
        {
            WriteChunk(output, "IEND", []);
        }

        while (output.Length < 1024)
        {
            output.WriteByte(0);
        }

        return output.ToArray();
    }

    public static byte[] ReadyJson(Action<Dictionary<string, object?>>? mutate = null)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["board"] = "oc-fleet-demo",
            ["columns"] = 8,
            ["cards"] = 10,
            ["filter"] = null,
            ["detail"] = null,
            ["sync"] = true,
            ["error"] = null,
            ["pid"] = 1234,
            ["readyAt"] = "2026-01-01T00:00:00.0000000+00:00",
            ["screenshot"] = "board.png",
        };
        mutate?.Invoke(payload);
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    }

    private static int Rgb(int r, int g, int b) => (r << 16) | (g << 8) | b;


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

    private static void WriteChunk(Stream stream, string type, byte[] payload)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)payload.Length);
        stream.Write(length);
        stream.Write(Encoding.ASCII.GetBytes(type));
        stream.Write(payload);
        stream.Write(new byte[4]);
    }

    private static byte[] Compress(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        return output.ToArray();
    }
}
