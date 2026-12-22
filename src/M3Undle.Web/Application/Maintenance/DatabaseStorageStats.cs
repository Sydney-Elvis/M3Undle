namespace M3Undle.Web.Application.Maintenance;

/// <summary>
/// Page-allocation facts about the SQLite database. These are allocation estimates, not
/// table-level accounting: "reusable" pages are on SQLite's freelist and will be reused by
/// later writes, but are not returned to the filesystem until the database is compacted.
/// </summary>
public sealed record DatabaseStorageStats(
    long PageSize,
    long PageCount,
    long FreelistCount,
    string AutoVacuumMode,
    string JournalMode,
    long FileBytes,
    long WalBytes)
{
    /// <summary>Suggest compaction only when at least this many bytes are reusable…</summary>
    public const long SuggestMinReusableBytes = 500L * 1024 * 1024;

    /// <summary>…and at least this fraction of allocated pages are reusable.</summary>
    public const double SuggestMinReusableFraction = 0.5;

    /// <summary>Below this, a manual compaction completes as a no-op rather than rebuilding the file.</summary>
    public const long MinReclaimableBytes = 1024 * 1024;

    public long AllocatedBytes => PageCount * PageSize;

    public long ReusableBytes => FreelistCount * PageSize;

    public long OccupiedBytes => Math.Max(0, PageCount - FreelistCount) * PageSize;

    public double ReusableFraction => PageCount <= 0 ? 0 : (double)FreelistCount / PageCount;

    public bool ShouldSuggestCompaction =>
        ReusableBytes >= SuggestMinReusableBytes && ReusableFraction >= SuggestMinReusableFraction;

    public bool HasReclaimableSpace => ReusableBytes >= MinReclaimableBytes;
}
