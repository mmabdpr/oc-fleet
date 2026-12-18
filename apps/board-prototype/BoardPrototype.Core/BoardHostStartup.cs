namespace BoardPrototype.Core;

/// <summary>
/// Prepared startup state for a board host: parsed options, the read-only
/// board client, and the first rendered view descriptor.
/// </summary>
public sealed record BoardHostStartup(
    BoardHostOptions Options,
    BoardClient Client,
    BoardView InitialView)
{
    public static BoardHostStartup Create(IReadOnlyList<string> args, string currentDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(currentDirectory);

        var options = BoardHostOptions.Parse(args);
        var root = Path.GetFullPath(options.Root ?? currentDirectory);
        var composition = BoardReadComposition.Create(root);
        var client = composition.Client;
        var initialView = client.LoadInitial();
        if (options.Filter is not null)
        {
            client.SetFilter(options.Filter);
        }

        if (options.SortChoice is not null)
        {
            client.ChooseSort("doing", options.SortChoice, options.SortDirection);
        }

        if (options.DetailTaskId is not null)
        {
            client.OpenDetail(options.DetailTaskId);
        }

        return new BoardHostStartup(options, client, client.CurrentView());
    }
}
