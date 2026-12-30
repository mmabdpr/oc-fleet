using System.Text;

namespace OcFleet.VmRunner;

internal sealed record VmPolicy(string Driver, string Selected, string SelectedId, IReadOnlyList<string> Allowed);

internal sealed record PolicyResult(VmPolicy? Policy, string? Problem)
{
    public bool Ok => Policy is not null;

    public static PolicyResult Success(VmPolicy policy) => new(policy, null);

    public static PolicyResult Denied(string problem) => new(null, problem);
}

internal static class ProcessTimeouts
{
    public const int CommandMilliseconds = 600_000;
    public const int ProbeMilliseconds = 30_000;
    public const int ChannelMilliseconds = 10_000;
}

internal sealed record ProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    int TimeoutMilliseconds = ProcessTimeouts.CommandMilliseconds,
    IReadOnlyDictionary<string, string>? Environment = null,
    byte[]? StandardInput = null,
    string? AuditAction = null,
    bool ScrubGitEnvironment = false);

internal sealed record ProcessResult(
    int ExitCode,
    byte[] StandardOutput,
    byte[] StandardError,
    bool TimedOut = false)
{
    public string StdOut => Encoding.UTF8.GetString(StandardOutput);

    public string StdErr => Encoding.UTF8.GetString(StandardError);

    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

internal sealed record ExecCommand(
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? Environment = null,
    bool AsRoot = false,
    int TimeoutMilliseconds = ProcessTimeouts.CommandMilliseconds,
    string? AuditAction = null,
    bool ReadOnlyProbe = false,
    bool RetryTransient = false,
    bool Cleanup = false);

internal sealed record AuditRecord(
    string TimestampUtc,
    string RunId,
    string Vm,
    string Phase,
    string Action,
    string Command,
    int? ExitCode,
    long? DurationMs,
    string? Output,
    string? Failure);

internal sealed record AuditResult(
    int? ExitCode,
    long DurationMs,
    string? Output,
    string? Failure);

internal enum VmPowerState
{
    Unknown,
    Running,
    Stopped,
    Suspended,
    Paused,
}

public abstract class VmRunnerException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal sealed class PolicyDeniedException(string message)
    : VmRunnerException("policy_denied", message);

internal sealed class RunLockHeldException(string message)
    : VmRunnerException("run_lock_held", message);

internal sealed class RunLockUnavailableException(string message)
    : VmRunnerException("run_lock_unavailable", message);

internal sealed class DriverUnavailableException(string message)
    : VmRunnerException("driver_unavailable", message);

internal sealed class AuditFailedException(
    string message,
    bool dispatched = false,
    ProcessResult? result = null,
    bool intentRejected = false)
    : VmRunnerException("audit_failed", message)
{
    public bool Dispatched { get; } = dispatched;

    public ProcessResult? Result { get; } = result;

    public bool IntentRejected { get; } = intentRejected;
}

internal sealed class ProcessUnavailableException(string message)
    : VmRunnerException("process_unavailable", message);

internal sealed class CommandPolicyException(string message)
    : VmRunnerException("command_denied", message);

internal sealed class ArchiveException(string code, string message)
    : VmRunnerException(code, message);

internal sealed class TrxInvalidException(string message)
    : VmRunnerException("trx_invalid", message);

internal sealed record VmRunRequest(
    string Root,
    string Workspace,
    string Suite,
    string ArtifactsRoot,
    string GuestRoot,
    bool Keep,
    bool UpdateBaselines,
    string ReviewNote,
    bool SkipSetup,
    string? Commit = null);

internal sealed record VmExecRequest(
    string Root,
    string Workspace,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    bool AsRoot);

internal sealed record VmProvisionRequest(string Root);

internal sealed class EvidenceException(string message)
    : VmRunnerException("evidence_reused", message);
