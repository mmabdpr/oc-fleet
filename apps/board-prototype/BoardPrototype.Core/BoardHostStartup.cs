using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Prepared startup state for a board host: parsed options, the read-only
/// board client, and the first rendered view descriptor. The initial board
/// read can be deferred so the native host attaches its status item before the
/// first read and can present loading and read-error states. Without an
/// explicit root the host receives the app-owned open/import services instead
/// and starts at Welcome.
/// </summary>
public sealed class BoardHostStartup
{
    private BoardHostStartup(
        BoardHostOptions options,
        BoardClient? client,
        ILoopPauseReadPort? loopPause,
        string workspaceRoot,
        FleetOpenServices? fleetOpen)
    {
        Options = options;
        Client = client;
        LoopPause = loopPause;
        WorkspaceRoot = workspaceRoot;
        FleetOpen = fleetOpen;
        if (client is not null)
        {
            _ = client.ConfigureLaunchState(
                options.Filter,
                options.SortChoice,
                options.SortDirection,
                options.DetailTaskId);
        }
    }

    public BoardHostOptions Options { get; }

    public BoardClient? Client { get; }

    public ILoopPauseReadPort? LoopPause { get; }

    public FleetOpenServices? FleetOpen { get; }

    public string WorkspaceRoot { get; }

    public BoardView InitialPlaceholderView =>
        PlaceholderView(WorkspaceNameFor(WorkspaceRoot), "Reading board…", error: null);

    public static BoardHostStartup Create(IReadOnlyList<string> args, string currentDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(currentDirectory);

        var options = BoardHostOptions.Parse(args);
        if (options.Root is null)
        {
            return new BoardHostStartup(
                options,
                null,
                null,
                workspaceRoot: string.Empty,
                FleetOpenComposition.CreateServices());
        }

        var root = Path.GetFullPath(options.Root);
        BoardReadComposition composition = BoardReadComposition.CreateReadOnly(root);
        return new BoardHostStartup(
            options,
            composition.Client,
            composition.LoopPause,
            workspaceRoot: root,
            fleetOpen: null);
    }

    /// <summary>
    /// Loads the initial board read for the native host after the status item
    /// is attached. A read failure returns an error placeholder while the
    /// client keeps the failure for the status presenter.
    /// </summary>
    public BoardView TryLoadInitialView()
    {
        BoardClient client = Client!;
        if (client.TryLoadInitial())
        {
            return client.CurrentView();
        }

        string name = WorkspaceNameFor(WorkspaceRoot);
        return client.CurrentView() with
        {
            Heading = $"Fleet board — {name}",
            BoardName = name,
        };
    }

    internal static string WorkspaceNameFor(string workspaceRoot)
    {
        string trimmed = workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? "Fleet" : name;
    }

    private static BoardView PlaceholderView(string boardName, string statusLine, string? error) =>
        BoardViewBuilder.Placeholder(boardName, statusLine, error);
}
