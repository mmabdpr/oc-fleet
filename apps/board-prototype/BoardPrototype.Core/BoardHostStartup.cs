namespace BoardPrototype.Core;

/// <summary>
/// Prepared startup state for a board host: parsed options, the read-only
/// loader, and the first rendered view descriptor.
/// </summary>
public sealed record BoardHostStartup(
    BoardHostOptions Options,
    BoardScreenLoader Loader,
    BoardView InitialView)
{
    public static BoardHostStartup Create(IReadOnlyList<string> args, string currentDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(currentDirectory);

        var options = BoardHostOptions.Parse(args);
        var root = Path.GetFullPath(options.Root ?? currentDirectory);
        var composition = BoardReadComposition.Create(root);
        return new BoardHostStartup(options, composition.Loader, composition.Loader.Load());
    }
}
