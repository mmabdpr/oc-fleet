using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration fake for <see cref="IProcessRunner"/>: records the exact
/// command, working directory, timeout, and environment each effect receives
/// and returns queued results without spawning a process.
/// </summary>
internal sealed class RecordingProcessRunner : IProcessRunner
{
    private readonly Dictionary<string, string?> _commands = [with(StringComparer.Ordinal)];
    private readonly Queue<ProcessResult> _responses = new();

    public RecordingProcessRunner()
    {
    }

    public RecordingProcessRunner(ProcessResult result)
    {
        _responses.Enqueue(result);
    }

    public List<ProcessRunCall> RunCalls { get; } = [];

    public List<ShellRunCall> ShellCalls { get; } = [];

    public RecordingProcessRunner Missing(string command)
    {
        _commands[command] = null;
        return this;
    }

    public RecordingProcessRunner Resolves(string command, string path)
    {
        _commands[command] = path;
        return this;
    }

    public RecordingProcessRunner Respond(ProcessResult result)
    {
        _responses.Enqueue(result);
        return this;
    }

    public string? Which(string command) =>
        _commands.TryGetValue(command, out var path) ? path : "/fake/" + command;

    public ProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null,
        int maxOutputChars = 2_000_000)
    {
        RunCalls.Add(new ProcessRunCall(
            fileName,
            [.. arguments],
            workingDirectory,
            timeoutMilliseconds,
            environment,
            maxOutputChars));
        return _responses.Count > 0 ? _responses.Dequeue() : new ProcessResult(0, "{}", string.Empty);
    }

    public ProcessResult RunShell(
        string command,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        ShellCalls.Add(new ShellRunCall(command, workingDirectory, timeoutMilliseconds, environment));
        return _responses.Count > 0 ? _responses.Dequeue() : new ProcessResult(0, string.Empty, string.Empty);
    }
}

internal sealed record ProcessRunCall(
    string FileName,
    string[] Arguments,
    string WorkingDirectory,
    int TimeoutMilliseconds,
    IReadOnlyDictionary<string, string?>? Environment,
    int MaxOutputChars);

internal sealed record ShellRunCall(
    string Command,
    string WorkingDirectory,
    int TimeoutMilliseconds,
    IReadOnlyDictionary<string, string?>? Environment);
