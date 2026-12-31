using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Prepared startup state for a board host: parsed options, the read-only
/// board client, and the first rendered view descriptor. The initial board
/// read can be deferred so the native host attaches its status item before the
/// first read and can present loading, read-error, and no-Fleet states.
/// </summary>
public sealed class BoardHostStartup
{
    private BoardHostStartup(
        BoardHostOptions options,
        BoardClient client,
        ILoopPauseReadPort loopPause,
        bool workspaceOpen,
        string workspaceRoot)
    {
        Options = options;
        Client = client;
        LoopPause = loopPause;
        WorkspaceOpen = workspaceOpen;
        WorkspaceRoot = workspaceRoot;
        _ = client.ConfigureLaunchState(
            options.Filter,
            options.SortChoice,
            options.SortDirection,
            options.DetailTaskId);
    }

    public BoardHostOptions Options { get; }

    public BoardClient Client { get; }

    public ILoopPauseReadPort LoopPause { get; }

    public bool WorkspaceOpen { get; }

    public string WorkspaceRoot { get; }

    public BoardView InitialPlaceholderView => WorkspaceOpen
        ? PlaceholderView(WorkspaceNameFor(WorkspaceRoot), "Reading board…", error: null)
        : NoFleetPlaceholderView();

    public static BoardHostStartup Create(IReadOnlyList<string> args, string currentDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(currentDirectory);

        var options = BoardHostOptions.Parse(args);
        if (options.SortChoice is not null)
        {
            _ = BoardSortModel.ApplyShared(BoardSortModel.Default(), options.SortChoice, options.SortDirection);
        }

        var root = Path.GetFullPath(options.Root ?? currentDirectory);
        BoardReadComposition composition;
        if (options.Root is null)
        {
            try
            {
                composition = BoardReadComposition.Create(root);
            }
            catch (FleetException exception) when (IsMissingBoard(exception))
            {
                BoardReadComposition none = BoardReadComposition.CreateNoWorkspace();
                return new BoardHostStartup(
                    options,
                    none.Client,
                    none.LoopPause,
                    workspaceOpen: false,
                    workspaceRoot: root);
            }
        }
        else
        {
            composition = BoardReadComposition.Create(root);
        }

        return new BoardHostStartup(
            options,
            composition.Client,
            composition.LoopPause,
            workspaceOpen: true,
            workspaceRoot: root);
    }

    /// <summary>
    /// Loads the initial board read for the native host after the status item
    /// is attached. A read failure returns an error placeholder while the
    /// client keeps the failure for the status presenter.
    /// </summary>
    public BoardView TryLoadInitialView()
    {
        if (!WorkspaceOpen)
        {
            return NoFleetPlaceholderView();
        }

        if (Client.TryLoadInitial())
        {
            return Client.CurrentView();
        }

        string name = WorkspaceNameFor(WorkspaceRoot);
        return Client.CurrentView() with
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

    private static BoardView NoFleetPlaceholderView() =>
        new(
            "Fleet board — no workspace open",
            "Fleet",
            "No workspace open",
            "Read-only board snapshot",
            "Sort: Default order",
            "Link sorts: on",
            true,
            string.Empty,
            false,
            null,
            [],
            null);

    private static bool IsMissingBoard(FleetException exception) =>
        exception.Code == "not_initialized";
}
