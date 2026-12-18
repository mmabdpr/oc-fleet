namespace BoardPrototype.Core;

/// <summary>
/// Read-only launch options for the native board host. They control the window
/// lifecycle, initial read-only view state, and evidence output, never board
/// data or persistence.
/// </summary>
public sealed record BoardHostOptions(
    string? Root,
    string? ReadyFile,
    string? ScreenshotPath,
    int? RefreshMilliseconds,
    int? ExitAfterMilliseconds,
    string? Filter,
    string? DetailTaskId,
    string? SortChoice,
    string? SortDirection)
{
    public const int DefaultRefreshMilliseconds = 3000;

    public const string Usage =
        "usage: BoardPrototype [--root <dir>] [--ready-file <path>] [--screenshot <png>] "
        + "[--refresh-ms <ms>] [--exit-after-ms <ms>] [--filter <query>] [--detail <task-id>] "
        + "[--sort <choice>] [--sort-direction <asc|desc>]";

    public int EffectiveRefreshMilliseconds => RefreshMilliseconds ?? DefaultRefreshMilliseconds;

    public static BoardHostOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? root = null;
        string? readyFile = null;
        string? screenshot = null;
        int? refresh = null;
        int? exitAfter = null;
        string? filter = null;
        string? detail = null;
        string? sort = null;
        string? sortDirection = null;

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
                case "--filter":
                    filter = NextValue(args, ref index, flag);
                    break;
                case "--detail":
                    detail = NextValue(args, ref index, flag);
                    break;
                case "--sort":
                    sort = NextValue(args, ref index, flag);
                    break;
                case "--sort-direction":
                    sortDirection = ParseDirection(args, ref index, flag);
                    break;
                default:
                    throw new ArgumentException($"unknown option '{flag}'. {Usage}");
            }
        }

        if (sortDirection is not null && sort is null)
        {
            throw new ArgumentException($"option '--sort-direction' needs '--sort'. {Usage}");
        }

        return new BoardHostOptions(
            root,
            readyFile,
            screenshot,
            refresh,
            exitAfter,
            filter,
            detail,
            sort,
            sortDirection);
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

    private static string ParseDirection(IReadOnlyList<string> args, ref int index, string flag)
    {
        var raw = NextValue(args, ref index, flag);
        if (raw is not ("asc" or "desc"))
        {
            throw new ArgumentException($"option '{flag}' needs 'asc' or 'desc'. {Usage}");
        }

        return raw;
    }
}
