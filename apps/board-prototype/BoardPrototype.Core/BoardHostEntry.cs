using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Owned launch port implemented by a native UI host adapter.
/// </summary>
public interface IBoardHostLauncher
{
    int Launch(string[] args, BoardHostStartup startup);
}

/// <summary>
/// Entry-point logic shared by the host adapter and tests. It prepares the
/// read-only startup state, delegates the native launch to an owned port, and
/// maps domain/argument failures to stable process exit codes.
/// </summary>
public static class BoardHostEntry
{
    public const string ProofOption = "--board-app-proof";

    public const string ProofMode = "pre-ui";

    public const string ProofMarker = "BOARD_APP_ACTIVE_ENTRY_PROOF_OK";

    /// <summary>
    /// Handles the reserved host-safe proof mode before any root resolution or
    /// UI launcher construction. Returns null when the arguments do not use the
    /// reserved proof option.
    /// </summary>
    public static int? TryRunProof(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var reserved = false;
        foreach (var arg in args)
        {
            if (string.Equals(arg, ProofOption, StringComparison.Ordinal)
                || arg.StartsWith(ProofOption + "=", StringComparison.Ordinal))
            {
                reserved = true;
                break;
            }
        }

        if (!reserved)
        {
            return null;
        }

        if (args.Length == 2
            && string.Equals(args[0], ProofOption, StringComparison.Ordinal)
            && string.Equals(args[1], ProofMode, StringComparison.Ordinal))
        {
            output.WriteLine(ProofMarker);
            return 0;
        }

        error.WriteLine($"invalid board app proof arguments. usage: BoardPrototype {ProofOption} {ProofMode}");
        return 2;
    }

    public static int Run(
        string[] args,
        string currentDirectory,
        string? processPath,
        IFleetFileSystem files,
        IBoardHostLauncher launcher,
        TextWriter error)
    {
        try
        {
            BoardHostOptions options = BoardHostOptions.Parse(args);
            var effectiveDirectory = options.Root is null
                ? BoardDefaultRoot.Resolve(null, processPath, currentDirectory, files)
                : currentDirectory;
            var startup = BoardHostStartup.Create(args, effectiveDirectory);
            return launcher.Launch(args, startup);
        }
        catch (FleetException exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }
        catch (ArgumentException exception)
        {
            error.WriteLine(exception.Message);
            return 2;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            error.WriteLine($"board read failed: {exception.Message}");
            return 1;
        }
    }
}
