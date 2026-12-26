using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcFleet.Core;

public sealed record FleetTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string Body { get; init; } = string.Empty;
    public required TaskStatus Status { get; init; }
    public required int Priority { get; init; }
    public required TaskSize Size { get; init; }
    public required TaskRisk Risk { get; init; }
    public required int ReviewCount { get; init; }
    public required bool VerifyRequired { get; init; }
    public required int Iteration { get; init; }
    public required string Acceptance { get; init; }
    public required IReadOnlyList<string> Touches { get; init; }

    /// <summary>Normalized task tags; always present, empty when untagged.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? ParentId { get; init; }
    public IReadOnlyList<FleetTaskLink>? Children { get; init; }
    public string? Owner { get; init; }
    public string? OwnerSession { get; init; }
    public string? LeaseUntil { get; init; }
    public string? Worktree { get; init; }
    public string? Branch { get; init; }
    public string? HeadSha { get; init; }
    public string Checkpoint { get; init; } = string.Empty;
    public int Attempts { get; init; }
    public string? BlockedReason { get; init; }
    public string? IntegratedAt { get; init; }
    public string? IntegrationSha { get; init; }
    public DeliveryRecord? Delivery { get; init; }

    /// <summary>Architect effort chosen for this task; populated on detail reads only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EffortDecision? Effort { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SyncReference { get; init; }

    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
    public string? CompletedAt { get; init; }

    /// <summary>
    /// The first time this task was claimed for work, derived from the `claimed`
    /// activity event so reads expose the working start without a schema change.
    /// </summary>
    public string? StartedAt { get; init; }
    public string? ArchivedAt { get; init; }

    /// <summary>
    /// Waiting-for-quota marker derived from the activity log; the task keeps its lane while set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuotaWait? QuotaWait { get; init; }

    public IReadOnlyList<string> Deps { get; init; } = [];
    public IReadOnlyList<string> Dependents { get; init; } = [];
    public bool DepsDone { get; init; } = true;
    public int Approvals { get; init; }
    public IReadOnlyList<string> ApprovingFamilies { get; init; } = [];
    public int BlockCount { get; init; }
    public int ReviewTotal { get; init; }
    public bool Verified { get; init; }
    public bool LeaseExpired { get; init; }
    public bool CanFinish { get; init; }

    /// <summary>
    /// Test-first phase derived from the task's tdd records: none, red, green, or skipped.
    /// </summary>
    public string TddPhase { get; init; } = TddRules.NoPhase;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewRecord>? Reviews { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<VerificationRecord>? Verifications { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TaskEventRecord>? Events { get; init; }

    /// <summary>
    /// Attachment metadata, populated only for task detail reads. List payloads
    /// omit the field so they stay unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FleetAttachment>? Attachments { get; init; }

    /// <summary>
    /// Number of attachments, populated only for task detail reads.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AttachmentCount { get; init; }
}

public sealed record FleetTaskLink
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required TaskStatus Status { get; init; }
}

public sealed record ReviewRecord
{
    public long Id { get; init; }
    public required string TaskId { get; init; }
    public required string At { get; init; }
    public required string ModelFamily { get; init; }
    public string? ModelId { get; init; }
    public required ReviewVerdict Verdict { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string Findings { get; init; } = string.Empty;
    public string? Session { get; init; }
    public string? HeadSha { get; init; }
}

public sealed record VerificationRecord
{
    public long Id { get; init; }
    public required string TaskId { get; init; }
    public required string At { get; init; }
    public required VerificationStatus Status { get; init; }
    public string Evidence { get; init; } = string.Empty;
    public string? Session { get; init; }
    public string? HeadSha { get; init; }
}

public sealed record TaskEventRecord
{
    public long Id { get; init; }
    public string? TaskId { get; init; }
    public required string At { get; init; }
    public required string Kind { get; init; }
    public string? Actor { get; init; }
    public JsonElement Data { get; init; }
}

public sealed record FleetAttachment
{
    public required string Id { get; init; }
    public required string TaskId { get; init; }
    public required string OriginalFileName { get; init; }
    public required string DisplayName { get; init; }
    public required string MediaType { get; init; }
    public required long ByteSize { get; init; }
    public required string Sha256 { get; init; }
    public required string CreatedAt { get; init; }

    /// <summary>Path relative to the board root, for example .fleet/attachments/T-0001/A-...</summary>
    public required string StoragePath { get; init; }
}

public sealed record AddAttachmentRequest
{
    public required string TaskId { get; init; }
    public required string FileName { get; init; }
    public required string MediaType { get; init; }
    public required byte[] Content { get; init; }
    public string Actor { get; init; } = "fleet";
}

public sealed record AttachmentCleanupResult
{
    public int RemovedFiles { get; init; }
    public int RemovedRecords { get; init; }
    public int RemovedDirectories { get; init; }

    /// <summary>Abandoned temporary files older than the documented age.</summary>
    public int RemovedTemporaryFiles { get; init; }

    /// <summary>Records whose bytes are gone; metadata is kept so they stay visible.</summary>
    public IReadOnlyList<string> MissingFiles { get; init; } = [];
}

public sealed record StatusCounts
{
    public int Backlog { get; init; }
    public int Ready { get; init; }
    public int Doing { get; init; }
    public int Review { get; init; }
    public int Done { get; init; }
    public int Blocked { get; init; }
    public int Cancelled { get; init; }
}

public sealed record WipStatus
{
    public int Doing { get; init; }
    public int Max { get; init; }
    public int Review { get; init; }
    public int Load { get; init; }
    public int MaxLoad { get; init; }
    public string Mode { get; init; } = "auto";
}

public sealed record CapacityStatus
{
    public required string Mode { get; init; }
    public int MaxTasks { get; init; }
    public int MaxLoad { get; init; }
    public int Load { get; init; }
    public bool HardBlock { get; init; }
    public required string Reason { get; init; }
    public int ProcessorCount { get; init; }
    public long MemoryBytes { get; init; }
    public long FreeDiskBytes { get; init; }
    public int TrackedFiles { get; init; }
}

public sealed record InFlightTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required TaskSize Size { get; init; }
    public string? Owner { get; init; }
    public string? OwnerSession { get; init; }
    public string? LeaseUntil { get; init; }
    public bool LeaseExpired { get; init; }
    public string? Worktree { get; init; }
    public int Attempts { get; init; }

    /// <summary>Owner session liveness: alive, missing, idle, or unknown when no reading was supplied.</summary>
    public string OwnerLiveness { get; init; } = "unknown";

    /// <summary>When an idle owner session went idle, as a UTC timestamp.</summary>
    public string? OwnerIdleSince { get; init; }

    /// <summary>Test-first phase derived from the task's tdd records: none, red, green, or skipped.</summary>
    public string TddPhase { get; init; } = TddRules.NoPhase;
}

public sealed record ReviewPendingTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public int Approvals { get; init; }
    public int Required { get; init; }
    public bool Verified { get; init; }
    public bool VerifyRequired { get; init; }
    public string? HeadSha { get; init; }
}

public sealed record BoardTask(
    string Id,
    string Title,
    TaskStatus Status,
    TaskSize Size,
    TaskRisk Risk,
    int Priority,
    int Approvals,
    int ReviewCount,
    IReadOnlyList<string> Deps,
    string? BlockedReason,
    bool LeaseExpired,
    DateTimeOffset? IntegratedAt,
    string? Owner,
    string UpdatedAt,
    DeliveryRecord? Delivery = null,
    string? CreatedAt = null,
    string? CompletedAt = null,
    string? StartedAt = null,
    QuotaWait? QuotaWait = null)
{
    /// <summary>Tags on the task; empty when it has none.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}

public sealed record DeliveryPendingTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Url { get; init; }
    public string? BaseBranch { get; init; }
    public string? StackParentId { get; init; }
    public int? StackOrder { get; init; }
    public string? ChecksState { get; init; }
    public int ChecksTotal { get; init; }
    public int ChecksPassing { get; init; }
    public int ChecksFailing { get; init; }
    public int ChecksPending { get; init; }
    public string? ReviewState { get; init; }
    public int Approvals { get; init; }
    public int ChangesRequested { get; init; }
    public string? Mergeable { get; init; }
    public string? MergeState { get; init; }
}

public sealed record ReadyTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public int Priority { get; init; }
    public required TaskSize Size { get; init; }
    public required TaskRisk Risk { get; init; }
    public IReadOnlyList<string> Touches { get; init; } = [];
    public IReadOnlyList<string> Deps { get; init; } = [];
    public bool Claimable { get; init; }
}

public sealed record BlockedTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Reason { get; init; }
}

public sealed record DoneTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? HeadSha { get; init; }
}

public sealed record BoardStatus
{
    public required string Root { get; init; }
    public required StatusCounts Counts { get; init; }
    public required WipStatus Wip { get; init; }
    public CapacityStatus? Capacity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuotaPlan? Quota { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EffortSettings? Effort { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EngineVersion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EngineProtocol { get; init; }

    public bool Paused { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PausedReason { get; init; }

    public bool NeedsTick { get; init; }
    public int ActionableBacklog { get; init; }
    public bool Stalled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StallReason { get; init; }

    /// <summary>Read-only loop stall watchdog view; null when the engine did not attach one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LoopStallSnapshot? LoopStall { get; init; }

    /// <summary>Why a stale loop context has not been refreshed yet; null when nothing is deferred.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LoopRefreshSnapshot? LoopRefresh { get; init; }

    public IReadOnlyList<string> Reasons { get; init; } = [];
    public IReadOnlyList<InFlightTask> InFlight { get; init; } = [];
    public IReadOnlyList<ReviewPendingTask> ReviewsPending { get; init; } = [];
    public IReadOnlyList<QuotaWaitingTask> QuotaWaiting { get; init; } = [];
    public IReadOnlyList<DeliveryPendingTask> DeliveryPending { get; init; } = [];
    public IReadOnlyList<ReadyTask> Ready { get; init; } = [];

    /// <summary>Ids of ready tasks a claim would accept now, in priority order.</summary>
    public IReadOnlyList<string> ClaimableReady { get; init; } = [];

    /// <summary>Claim attempts the loop must make this tick: min(claimable, free slots).</summary>
    public int RequiredClaims { get; init; }

    public IReadOnlyList<BlockedTask> Blocked { get; init; } = [];
    public IReadOnlyList<DoneTask> DoneUnintegrated { get; init; } = [];
    public IReadOnlyList<string> ExpiredLeases { get; init; } = [];
    public required string GeneratedAt { get; init; }
}

public sealed record InitResult
{
    public required string Root { get; init; }
    public required string Board { get; init; }
    public required string BaseBranch { get; init; }
    public int WipDoing { get; init; }
}

public sealed record RecoveredTask
{
    public required string Id { get; init; }
    public required TaskStatus Status { get; init; }
    public string? Reason { get; init; }

    /// <summary>Why the task was released: <c>lease_expired</c> or <c>dead_owner_requeued</c>.</summary>
    public string Cause { get; init; } = "lease_expired";
}

public sealed record AssumptionRecord
{
    public long Id { get; init; }
    public string? TaskId { get; init; }
    public required string At { get; init; }
    public required string Text { get; init; }
    public string Rationale { get; init; } = string.Empty;
    public bool Reversible { get; init; } = true;
    public string Status { get; init; } = "active";
}

public sealed record MergedTask
{
    public required string Id { get; init; }
    public required string Sha { get; init; }
}

public sealed record IntegrationConflict
{
    public required string Id { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<string>? Files { get; init; }
    public string? Resolver { get; init; }
}

public sealed record IntegrationTestResult
{
    public required string Command { get; init; }
    public int ExitCode { get; init; }
    public required string Output { get; init; }
}

public sealed record PromotionResult
{
    public bool Ok { get; init; }
    public string? Reason { get; init; }
    public string? Sha { get; init; }
}

public sealed record IntegrationResult
{
    public IReadOnlyList<MergedTask> Merged { get; init; } = [];
    public IReadOnlyList<IntegrationConflict> Conflicts { get; init; } = [];
    public IntegrationTestResult? Test { get; init; }
    public PromotionResult? Promoted { get; init; }
    public string? IntegrationBranch { get; init; }
    public string? IntegrationWorktree { get; init; }
    public string? Message { get; init; }
}

public sealed record ReviewerChoice
{
    public required string Family { get; init; }
    public required string Model { get; init; }
    public required string Status { get; init; }
    public int? Rank { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EffortDecision? Effort { get; init; }
}

/// <summary>A configured reviewer model left out of the smart list, with the reason it was dropped.</summary>
public sealed record ExcludedModel(string Family, string Model, string Reason, string? Detail = null);

/// <summary>The model chosen to launch for one role, with the reason for the choice.</summary>
public sealed record RoleSelection(string Role, string Family, string Model, string Reason);

public sealed record QuotaPlan
{
    public required string GeneratedAt { get; init; }
    public IReadOnlyList<ReviewerChoice> Smart { get; init; } = [];
    public IReadOnlyList<ReviewerChoice> Healthy { get; init; } = [];
    public ReviewerChoice? Fallback { get; init; }
    public bool Degraded { get; init; }
    public string? Reason { get; init; }
    public bool ProbeOk { get; init; }
    public string? ProbeError { get; init; }
    public bool Cached { get; init; }
    public IReadOnlyList<string> ConfigErrors { get; init; } = [];
    public int ProbeAttempts { get; init; }

    public IReadOnlyList<ExcludedModel> ExcludedModels { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RoleSelection>? RoleSelections { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewerChoice>? Selected { get; init; }
}

public sealed record DaemonState
{
    public int Failures { get; init; }
    public int Ticks { get; init; }
    public string? LastTickAt { get; init; }
    public int? LastExitCode { get; init; }
    public double? LastDurationSeconds { get; init; }
    public string? LastLog { get; init; }
    public bool? TimedOut { get; init; }
}

public sealed record DaemonStatus
{
    public bool Running { get; init; }
    public int? Pid { get; init; }
    public string? Session { get; init; }
    public DaemonState State { get; init; } = new();
    public required string Log { get; init; }
    public IReadOnlyList<string> LastTickLogs { get; init; } = [];
}

public sealed record TickResult
{
    public bool Ran { get; init; }
    public string? Reason { get; init; }
    public bool? DryRun { get; init; }
    public IReadOnlyList<string>? Command { get; init; }
    public int? ExitCode { get; init; }
    public double? DurationSeconds { get; init; }
    public string? Session { get; init; }
    public string? Log { get; init; }
    public bool? TimedOut { get; init; }
    public BoardStatus? Status { get; init; }
    public string? Error { get; init; }
}

public sealed record StatsResult
{
    public int Total { get; init; }
    public required StatusCounts Counts { get; init; }
    public int Throughput7d { get; init; }
    public double? CycleTimeMedianMinutes { get; init; }
    public double ReviewBlockRate { get; init; }
    public IReadOnlyDictionary<string, int> BlockedReasons { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
    public int ActiveAssumptions { get; init; }
    public IReadOnlyDictionary<string, int> ByRisk { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
}

public sealed record GcSkipped
{
    public required string Id { get; init; }
    public required string Reason { get; init; }
}

public sealed record GcResult
{
    public IReadOnlyList<string> Removed { get; init; } = [];
    public IReadOnlyList<GcSkipped> Skipped { get; init; } = [];
    public bool DryRun { get; init; }
}

internal enum GcStepKind
{
    Clear,
    Skip,
    ReportOnly,
    Remove,
}

internal sealed record GcStep
{
    public required string Id { get; init; }
    public required string Worktree { get; init; }
    public GcStepKind Kind { get; init; }
    public string Branch { get; init; } = string.Empty;
    public IReadOnlyList<string> RemoveArguments { get; init; } = [];
    public string? SkipReason { get; init; }
    public bool Removed { get; init; }
}

internal sealed record GcClearDecision(bool PersistWorktree, bool LogEvent);

/// <summary>
/// Pure garbage-collection decisions over a task row and the facts gathered
/// from the filesystem and git ports. No collaborators are called here, so
/// every policy branch is a state-based unit.
/// </summary>
internal static class GcPlanner
{
    public static GcStep Decide(
        string id,
        string worktree,
        string? branch,
        bool directoryExists,
        string? status,
        bool force,
        bool dryRun)
    {
        if (!directoryExists)
        {
            return new GcStep
            {
                Id = id,
                Worktree = worktree,
                Kind = GcStepKind.Clear,
            };
        }

        if (!string.IsNullOrWhiteSpace(status) && !force)
        {
            return new GcStep
            {
                Id = id,
                Worktree = worktree,
                Kind = GcStepKind.Skip,
                SkipReason = "worktree is dirty",
            };
        }

        if (dryRun)
        {
            return new GcStep
            {
                Id = id,
                Worktree = worktree,
                Kind = GcStepKind.ReportOnly,
                Removed = true,
            };
        }

        var arguments = new List<string> { "worktree", "remove", worktree };
        if (force)
        {
            arguments.Add("--force");
        }

        return new GcStep
        {
            Id = id,
            Worktree = worktree,
            Kind = GcStepKind.Remove,
            Branch = branch ?? FleetBoard.BranchName(id),
            RemoveArguments = arguments,
            Removed = true,
        };
    }

    public static GcStep AfterRemoval(GcStep step, GitResult result) =>
        result.ExitCode == 0
            ? step
            : new GcStep
            {
                Id = step.Id,
                Worktree = step.Worktree,
                Kind = GcStepKind.Skip,
                SkipReason = result.Detail,
            };

    public static GcClearDecision Clear(bool taskExists, bool log) =>
        taskExists
            ? new GcClearDecision(PersistWorktree: true, LogEvent: log)
            : new GcClearDecision(PersistWorktree: false, LogEvent: false);
}

public sealed record DoctorCheck
{
    public required string Check { get; init; }
    public bool Ok { get; init; }
    public string? Path { get; init; }
    public string? Detail { get; init; }
}

public sealed record DoctorResult
{
    public bool Ok { get; init; }
    public IReadOnlyList<DoctorCheck> Checks { get; init; } = [];
    public IReadOnlyList<RoleModelStatus> Roles { get; init; } = [];
    public IReadOnlyList<ModelOverrideConflict> Conflicts { get; init; } = [];
}
