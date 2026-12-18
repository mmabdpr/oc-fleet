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
    public static int Run(
        string[] args,
        string currentDirectory,
        IBoardHostLauncher launcher,
        TextWriter error)
    {
        try
        {
            var startup = BoardHostStartup.Create(args, currentDirectory);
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
