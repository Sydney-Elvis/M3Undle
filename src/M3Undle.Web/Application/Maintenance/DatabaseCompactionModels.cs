namespace M3Undle.Web.Application.Maintenance;

public enum CompactionOutcome { Running, Succeeded, Failed, Interrupted }

/// <summary>Persisted record of the most recent compaction run.</summary>
public sealed record DatabaseCompactionResult(
    CompactionOutcome Outcome,
    DateTime StartedUtc,
    DateTime? CompletedUtc,
    long BeforeFileBytes,
    long AfterFileBytes,
    long BeforeReusableBytes,
    string? Message)
{
    public long ReclaimedBytes => Outcome == CompactionOutcome.Succeeded
        ? Math.Max(0, BeforeFileBytes - AfterFileBytes)
        : 0;

    public double? DurationSeconds => CompletedUtc is { } done ? (done - StartedUtc).TotalSeconds : null;
}

public sealed record DatabaseCompactionStatus(
    bool IsRunning,
    string? Phase,
    DateTime? StartedUtc,
    DatabaseCompactionResult? LastResult);

public enum CompactionStartOutcome
{
    /// <summary>The run was accepted and continues on a background task.</summary>
    Started,

    /// <summary>Nothing was changed: another operation is active, or preflight failed.</summary>
    Rejected,

    /// <summary>Nothing was changed: there is effectively nothing to reclaim.</summary>
    NothingToReclaim,
}

public sealed record CompactionStartResult(CompactionStartOutcome Outcome, string Message)
{
    public bool Started => Outcome == CompactionStartOutcome.Started;
}
