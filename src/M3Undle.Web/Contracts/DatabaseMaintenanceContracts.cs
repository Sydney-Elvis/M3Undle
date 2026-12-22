namespace M3Undle.Web.Contracts;

public sealed class DatabaseStorageResponse
{
    public long FileBytes { get; set; }
    public long WalBytes { get; set; }
    public long AllocatedBytes { get; set; }
    public long OccupiedBytes { get; set; }
    public long ReusableBytes { get; set; }
    public double ReusableFraction { get; set; }
    public string AutoVacuumMode { get; set; } = string.Empty;
    public string JournalMode { get; set; } = string.Empty;
    public bool CompactionSuggested { get; set; }
}

public sealed class DatabaseCompactionResultResponse
{
    public string Outcome { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public double? DurationSeconds { get; set; }
    public long BeforeFileBytes { get; set; }
    public long AfterFileBytes { get; set; }
    public long ReclaimedBytes { get; set; }
    public string? Message { get; set; }
}

public sealed class DatabaseCompactionStatusResponse
{
    public bool IsRunning { get; set; }
    public string? Phase { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DatabaseCompactionResultResponse? LastResult { get; set; }
}

public sealed class DatabaseMaintenanceResponse
{
    public DatabaseStorageResponse Storage { get; set; } = new();
    public DatabaseCompactionStatusResponse Compaction { get; set; } = new();
}

public sealed class StartCompactionResponse
{
    public string Message { get; set; } = string.Empty;
}
