namespace BoardPrototype.Core;

/// <summary>
/// Read-only launch options for the prototype host. They control only the
/// native window lifecycle and evidence output, never board data.
/// </summary>
public sealed record BoardHostOptions(
    string? Root,
    string? ReadyFile,
    string? ScreenshotPath,
    int? RefreshMilliseconds,
    int? ExitAfterMilliseconds)
{
    public const string Usage =
        "usage: BoardPrototype [--root <dir>] [--ready-file <path>] [--screenshot <png>] "
        + "[--refresh-ms <ms>] [--exit-after-ms <ms>]";

    public static BoardHostOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? root = null;
        string? readyFile = null;
        string? screenshot = null;
        int? refresh = null;
        int? exitAfter = null;

        for (var index = 0; index < args.Count; index++)
        {
            var flag = args[index];
            switch (flag)
            {
                case "--root":
                    root = NextValue(args, ref index, flag);
                    break;
                case "--ready-file":
                    readyFile = NextValue(args, ref index, flag);
                    break;
                case "--screenshot":
                    screenshot = NextValue(args, ref index, flag);
                    break;
                case "--refresh-ms":
                    refresh = ParsePositive(args, ref index, flag);
                    break;
                case "--exit-after-ms":
                    exitAfter = ParsePositive(args, ref index, flag);
                    break;
                default:
                    throw new ArgumentException($"unknown option '{flag}'. {Usage}");
            }
        }

        return new BoardHostOptions(root, readyFile, screenshot, refresh, exitAfter);
    }

    private static string NextValue(IReadOnlyList<string> args, ref int index, string flag)
    {
        if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new ArgumentException($"option '{flag}' needs a value. {Usage}");
        }

        index++;
        return args[index];
    }

    private static int ParsePositive(IReadOnlyList<string> args, ref int index, string flag)
    {
        var raw = NextValue(args, ref index, flag);
        if (!int.TryParse(raw, out var value) || value <= 0)
        {
            throw new ArgumentException($"option '{flag}' needs a positive integer. {Usage}");
        }

        return value;
    }
}
