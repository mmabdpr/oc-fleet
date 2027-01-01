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
    string? SortDirection,
    string? Preview = null,
    string? Appearance = null)
{
    public const int DefaultRefreshMilliseconds = 3000;

    public const string Usage =
        "usage: BoardPrototype [--root <dir>] [--ready-file <path>] [--screenshot <png>] "
        + "[--refresh-ms <ms>] [--exit-after-ms <ms>] [--filter <query>] [--detail <task-id>] "
        + "[--sort <choice>] [--sort-direction <asc|desc>] [--preview <state>] "
        + "[--appearance <system|light|dark>]";

    public int EffectiveRefreshMilliseconds => RefreshMilliseconds ?? DefaultRefreshMilliseconds;

    public static BoardHostOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        OptionAccumulator accumulator = new();
        for (var index = 0; index < args.Count; index++)
        {
            accumulator.Apply(args, ref index);
        }

        if (accumulator.SortDirection is not null && accumulator.Sort is null)
        {
            throw new ArgumentException($"option '--sort-direction' needs '--sort'. {Usage}");
        }

        return accumulator.ToOptions();
    }

    private sealed class OptionAccumulator
    {
        public string? Root { get; set; }

        public string? ReadyFile { get; set; }

        public string? ScreenshotPath { get; set; }

        public int? RefreshMilliseconds { get; set; }

        public int? ExitAfterMilliseconds { get; set; }

        public string? Filter { get; set; }

        public string? DetailTaskId { get; set; }

        public string? Sort { get; set; }

        public string? SortDirection { get; set; }

        public string? Preview { get; set; }

        public string? Appearance { get; set; }

        public void Apply(IReadOnlyList<string> args, ref int index)
        {
            var flag = args[index];
            switch (flag)
            {
                case "--root":
                    Root = NextValue(args, ref index, flag);
                    return;
                case "--ready-file":
                    ReadyFile = NextValue(args, ref index, flag);
                    return;
                case "--screenshot":
                    ScreenshotPath = NextValue(args, ref index, flag);
                    return;
                case "--filter":
                    Filter = NextValue(args, ref index, flag);
                    return;
                case "--detail":
                    DetailTaskId = NextValue(args, ref index, flag);
                    return;
                case "--sort":
                    Sort = NextValue(args, ref index, flag);
                    return;
                default:
                    ApplyValueOption(args, ref index, flag);
                    return;
            }
        }

        public BoardHostOptions ToOptions() =>
            new(
                Root,
                ReadyFile,
                ScreenshotPath,
                RefreshMilliseconds,
                ExitAfterMilliseconds,
                Filter,
                DetailTaskId,
                Sort,
                SortDirection,
                Preview,
                Appearance);

        private void ApplyValueOption(IReadOnlyList<string> args, ref int index, string flag)
        {
            switch (flag)
            {
                case "--refresh-ms":
                    RefreshMilliseconds = ParsePositive(args, ref index, flag);
                    return;
                case "--exit-after-ms":
                    ExitAfterMilliseconds = ParsePositive(args, ref index, flag);
                    return;
                case "--sort-direction":
                    SortDirection = ParseDirection(args, ref index, flag);
                    return;
                case "--preview":
                    Preview = ParsePreview(args, ref index, flag);
                    return;
                case "--appearance":
                    Appearance = ParseAppearance(args, ref index, flag);
                    return;
                default:
                    throw new ArgumentException($"unknown option '{flag}'. {Usage}");
            }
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

        private static string ParsePreview(IReadOnlyList<string> args, ref int index, string flag)
        {
            var raw = NextValue(args, ref index, flag);
            if (raw is not ("import-confirm" or "import-blocked" or "importing" or "import-success" or "import-error"
                or "welcome-recents" or "opening" or "verifying" or "read-only" or "board-read-failure"))
            {
                throw new ArgumentException(
                    $"option '{flag}' needs 'import-confirm', 'import-blocked', 'importing', 'import-success', 'import-error', 'welcome-recents', 'opening', 'read-only', 'board-read-failure', or 'verifying'. {Usage}");
            }

            return raw;
        }

        private static string ParseAppearance(IReadOnlyList<string> args, ref int index, string flag)
        {
            var raw = NextValue(args, ref index, flag);
            if (raw is not ("system" or "light" or "dark"))
            {
                throw new ArgumentException($"option '{flag}' needs 'system', 'light', or 'dark'. {Usage}");
            }

            return raw;
        }
    }
}
