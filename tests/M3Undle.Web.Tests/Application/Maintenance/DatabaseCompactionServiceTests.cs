using System.Text.Json;
using M3Undle.Web.Application.Maintenance;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Application.Maintenance;

[TestClass]
public sealed class DatabaseCompactionServiceTests
{
    private static async Task<CompactionFixture> CreateBloatedAsync()
    {
        var fixture = await CompactionFixture.CreateAsync();
        await fixture.InsertFillerAsync(3000);       // ~12 MB
        await fixture.DeleteFillerAboveAsync(300);   // leaves ~90% of the pages on the freelist
        return fixture;
    }

    [TestMethod]
    public async Task Compact_AfterLargeDelete_ShrinksFileKeepsDataAndRemovesCheckpoint()
    {
        await using var fixture = await CreateBloatedAsync();
        var before = await fixture.Storage.GetStatsAsync(CancellationToken.None);
        var fileBefore = fixture.FileLength;
        Assert.IsTrue(before.HasReclaimableSpace);

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);
        await fixture.Service.WhenIdleAsync();

        Assert.AreEqual(CompactionStartOutcome.Started, start.Outcome, start.Message);

        var status = fixture.Service.GetStatus();
        Assert.IsFalse(status.IsRunning);
        Assert.IsNotNull(status.LastResult);
        Assert.AreEqual(CompactionOutcome.Succeeded, status.LastResult.Outcome, status.LastResult.Message);

        // The file really shrank on disk — this is the WAL checkpoint(TRUNCATE) working, not just a freelist change.
        Assert.IsLessThan(fileBefore / 2, fixture.FileLength);
        Assert.AreEqual(fixture.FileLength, status.LastResult.AfterFileBytes);
        Assert.AreEqual(fileBefore, status.LastResult.BeforeFileBytes);
        Assert.AreEqual(fileBefore - fixture.FileLength, status.LastResult.ReclaimedBytes);

        var after = await fixture.Storage.GetStatsAsync(CancellationToken.None);
        Assert.AreEqual(0L, after.FreelistCount);

        Assert.AreEqual(300L, await fixture.CountFillerAsync(), "Retained rows must be unchanged.");
        Assert.AreEqual(0, fixture.CheckpointFiles().Length, "The pre-compaction copy is removed once the result verifies.");
    }

    [TestMethod]
    public async Task Compact_ReleasesBothLocksWhenFinished()
    {
        await using var fixture = await CreateBloatedAsync();

        await fixture.Service.TryStartAsync(CancellationToken.None);
        await fixture.Service.WhenIdleAsync();

        Assert.IsNull(fixture.OperationLock.CurrentOperation);
        Assert.IsFalse(fixture.HeavyWork.IsHeld);
        Assert.IsFalse(fixture.Service.IsRunning);
    }

    [TestMethod]
    public async Task Compact_UsesTheDestructiveLockNameWhileRunning()
    {
        await using var fixture = await CreateBloatedAsync();

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);

        Assert.IsTrue(start.Started);
        // Either still running (lock held under our name) or already finished (lock free).
        var holder = fixture.OperationLock.CurrentOperation;
        Assert.IsTrue(holder is null or DatabaseCompactionService.OperationName, $"Unexpected lock holder '{holder}'.");
        await fixture.Service.WhenIdleAsync();
    }

    [TestMethod]
    public async Task Compact_WhenNothingToReclaim_ChangesNothingAndRecordsNoResult()
    {
        await using var fixture = await CompactionFixture.CreateAsync();
        var fileBefore = fixture.FileLength;

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);

        Assert.AreEqual(CompactionStartOutcome.NothingToReclaim, start.Outcome);
        Assert.IsFalse(fixture.Service.IsRunning);
        Assert.IsNull(fixture.Service.GetStatus().LastResult);
        Assert.AreEqual(fileBefore, fixture.FileLength);
        Assert.AreEqual(0, fixture.CheckpointFiles().Length);
        Assert.IsNull(fixture.OperationLock.CurrentOperation);
        Assert.IsFalse(fixture.HeavyWork.IsHeld);
    }

    [TestMethod]
    public async Task Compact_WhenAnotherDestructiveOperationHoldsTheLock_IsRejectedWithoutTouchingTheDatabase()
    {
        await using var fixture = await CreateBloatedAsync();
        var fileBefore = fixture.FileLength;
        Assert.IsTrue(fixture.OperationLock.TryAcquire("portable-backup", out var held));

        try
        {
            var start = await fixture.Service.TryStartAsync(CancellationToken.None);

            Assert.AreEqual(CompactionStartOutcome.Rejected, start.Outcome);
            StringAssert.Contains(start.Message, "portable-backup");
            Assert.IsFalse(fixture.Service.IsRunning);
            Assert.AreEqual(fileBefore, fixture.FileLength);
            Assert.AreEqual("portable-backup", fixture.OperationLock.CurrentOperation, "The other holder must keep its lock.");
        }
        finally
        {
            held!.Dispose();
        }

        // A rejection must not wedge later attempts.
        var retry = await fixture.Service.TryStartAsync(CancellationToken.None);
        Assert.IsTrue(retry.Started, retry.Message);
    }

    [TestMethod]
    public async Task Compact_WhenRefreshHoldsTheHeavyWorkGate_IsRejectedAndReleasesItsOwnLock()
    {
        await using var fixture = await CreateBloatedAsync();
        using var refreshHolding = await fixture.HeavyWork.AcquireAsync(CancellationToken.None);

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);

        Assert.AreEqual(CompactionStartOutcome.Rejected, start.Outcome);
        StringAssert.Contains(start.Message, "refresh");
        Assert.IsFalse(fixture.Service.IsRunning);
        Assert.IsNull(fixture.OperationLock.CurrentOperation, "The destructive lock taken before the gate wait must be released.");
        Assert.IsTrue(fixture.HeavyWork.IsHeld, "The refresh's hold on the gate must be untouched.");
    }

    [TestMethod]
    public async Task Compact_WhenCallerCancelsWhileWaitingForTheGate_PropagatesCancellationAndReleasesLocks()
    {
        await using var fixture = await CreateBloatedAsync();
        using var refreshHolding = await fixture.HeavyWork.AcquireAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => fixture.Service.TryStartAsync(cts.Token));

        Assert.IsFalse(fixture.Service.IsRunning);
        Assert.IsNull(fixture.OperationLock.CurrentOperation);
    }

    [TestMethod]
    public async Task Compact_WhenDataVolumeLacksSpace_IsRejectedBeforeAnythingIsCreated()
    {
        await using var fixture = await CreateBloatedAsync();
        var stats = await fixture.Storage.GetStatsAsync(CancellationToken.None);
        var (dataNeeded, tempNeeded) = DatabaseCompactionService.CalculateRequiredBytes(stats);
        fixture.FreeSpace.Shared = true;
        fixture.FreeSpace.DataFree = dataNeeded + tempNeeded - 1;   // one byte short when the volumes are shared

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);

        Assert.AreEqual(CompactionStartOutcome.Rejected, start.Outcome);
        StringAssert.Contains(start.Message, "free disk space");
        StringAssert.Contains(start.Message, "data volume");
        Assert.AreEqual(0, fixture.CheckpointFiles().Length);
        Assert.IsNull(fixture.Service.GetStatus().LastResult);
        Assert.IsNull(fixture.OperationLock.CurrentOperation);
        Assert.IsFalse(fixture.HeavyWork.IsHeld);
    }

    [TestMethod]
    public async Task Compact_WhenDataVolumeHasExactlyEnoughSpace_Proceeds()
    {
        await using var fixture = await CreateBloatedAsync();
        var stats = await fixture.Storage.GetStatsAsync(CancellationToken.None);
        var (dataNeeded, tempNeeded) = DatabaseCompactionService.CalculateRequiredBytes(stats);
        fixture.FreeSpace.Shared = true;
        fixture.FreeSpace.DataFree = dataNeeded + tempNeeded;
        fixture.FreeSpace.TempFree = tempNeeded;

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);
        await fixture.Service.WhenIdleAsync();

        Assert.IsTrue(start.Started, start.Message);
    }

    [TestMethod]
    public async Task Compact_WhenVolumesAreSeparate_ChecksEachAgainstItsOwnNeed()
    {
        await using var fixture = await CreateBloatedAsync();
        var stats = await fixture.Storage.GetStatsAsync(CancellationToken.None);
        var (dataNeeded, tempNeeded) = DatabaseCompactionService.CalculateRequiredBytes(stats);
        fixture.FreeSpace.Shared = false;
        fixture.FreeSpace.DataFree = dataNeeded;          // enough without the temp need added
        fixture.FreeSpace.TempFree = tempNeeded - 1;      // temp directory is one byte short

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);

        Assert.AreEqual(CompactionStartOutcome.Rejected, start.Outcome);
        StringAssert.Contains(start.Message, "temporary directory");
        StringAssert.Contains(start.Message, "SQLITE_TMPDIR");
    }

    [TestMethod]
    public async Task Compact_WhenFreeSpaceCannotBeDetermined_FailsClosed()
    {
        await using var fixture = await CreateBloatedAsync();
        fixture.FreeSpace.DataFree = null;

        var start = await fixture.Service.TryStartAsync(CancellationToken.None);

        Assert.AreEqual(CompactionStartOutcome.Rejected, start.Outcome);
        StringAssert.Contains(start.Message, "could not be determined");
        Assert.AreEqual(0, fixture.CheckpointFiles().Length);
    }

    [TestMethod]
    public async Task CalculateRequiredBytes_UsesOccupiedSizeNotFileLength()
    {
        await using var fixture = await CreateBloatedAsync();
        var stats = await fixture.Storage.GetStatsAsync(CancellationToken.None);

        var (dataNeeded, tempNeeded) = DatabaseCompactionService.CalculateRequiredBytes(stats);

        const long margin = 64L * 1024 * 1024;
        Assert.AreEqual(2 * stats.OccupiedBytes + margin, dataNeeded);
        Assert.AreEqual(stats.OccupiedBytes + margin, tempNeeded);
        Assert.IsLessThan(stats.AllocatedBytes, stats.OccupiedBytes, "Fixture should be mostly free pages.");
    }

    [TestMethod]
    public async Task GetStatus_WhenRunningMarkerIsLeftBehindWithNoActiveRun_ReportsInterrupted()
    {
        await using var fixture = await CompactionFixture.CreateAsync();
        var marker = new
        {
            Outcome = "Running",
            StartedUtc = DateTime.UtcNow.AddMinutes(-5),
            CompletedUtc = (DateTime?)null,
            BeforeFileBytes = 1000L,
            AfterFileBytes = 1000L,
            BeforeReusableBytes = 900L,
            Message = (string?)null,
        };
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Paths.DataDirectory, "database-compaction.json"),
            JsonSerializer.Serialize(marker));

        var status = fixture.Service.GetStatus();

        Assert.IsFalse(status.IsRunning);
        Assert.IsNotNull(status.LastResult);
        Assert.AreEqual(CompactionOutcome.Interrupted, status.LastResult.Outcome);
        Assert.AreEqual(0L, status.LastResult.ReclaimedBytes, "An interrupted run must never claim reclaimed space.");
    }

    [TestMethod]
    public async Task GetStatus_WhenResultFileIsCorrupt_ReturnsNoResultInsteadOfThrowing()
    {
        await using var fixture = await CompactionFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Paths.DataDirectory, "database-compaction.json"), "{ not json");

        var status = fixture.Service.GetStatus();

        Assert.IsNull(status.LastResult);
    }

    [TestMethod]
    public async Task Compact_ResultPersistsAcrossServiceInstances()
    {
        await using var fixture = await CreateBloatedAsync();
        await fixture.Service.TryStartAsync(CancellationToken.None);
        await fixture.Service.WhenIdleAsync();

        // A new service over the same data directory stands in for an application restart.
        var restarted = fixture.CreateSiblingService();
        var last = restarted.GetStatus().LastResult;

        Assert.IsNotNull(last);
        Assert.AreEqual(CompactionOutcome.Succeeded, last.Outcome);
        Assert.IsGreaterThan(0L, last.ReclaimedBytes);
    }

    [TestMethod]
    public async Task Compact_WhileARunIsActive_SecondStartIsRejectedAndFirstRunStillCompletes()
    {
        await using var fixture = await CreateBloatedAsync();
        var blocking = new BlockingScopeFactory(fixture.ScopeFactory);
        var service = fixture.CreateSiblingService(blocking);

        var first = await service.TryStartAsync(CancellationToken.None);
        Assert.IsTrue(first.Started, first.Message);
        Assert.IsTrue(blocking.WaitUntilEntered(TimeSpan.FromSeconds(10)), "The run never reached its first step.");

        var status = service.GetStatus();
        Assert.IsTrue(status.IsRunning);
        Assert.IsNotNull(status.Phase);
        Assert.IsNotNull(status.StartedUtc);
        Assert.AreEqual(DatabaseCompactionService.OperationName, fixture.OperationLock.CurrentOperation);
        Assert.IsTrue(fixture.HeavyWork.IsHeld, "A running compaction must hold the heavy-work gate so refreshes wait.");

        var second = await service.TryStartAsync(CancellationToken.None);
        Assert.AreEqual(CompactionStartOutcome.Rejected, second.Outcome);
        StringAssert.Contains(second.Message, "already running");
        Assert.IsTrue(service.IsRunning, "Rejecting the second request must not disturb the first run.");

        // While running, the marker on disk is the "Running" record — surfaced by status only after a crash.
        blocking.Release();
        await service.WhenIdleAsync();

        Assert.IsFalse(service.IsRunning);
        Assert.AreEqual(CompactionOutcome.Succeeded, service.GetStatus().LastResult!.Outcome);
        Assert.IsNull(fixture.OperationLock.CurrentOperation);
        Assert.IsFalse(fixture.HeavyWork.IsHeld);
    }

    [TestMethod]
    public async Task CompletedRuns_IncrementsOncePerFinishedRunAfterRunningClears_AndNotForRejections()
    {
        await using var fixture = await CreateBloatedAsync();
        Assert.AreEqual(0, fixture.Service.CompletedRuns);

        // A rejected request is not a run.
        Assert.IsTrue(fixture.OperationLock.TryAcquire("portable-backup", out var held));
        await fixture.Service.TryStartAsync(CancellationToken.None);
        held!.Dispose();
        Assert.AreEqual(0, fixture.Service.CompletedRuns);

        await fixture.Service.TryStartAsync(CancellationToken.None);
        await fixture.Service.WhenIdleAsync();

        Assert.AreEqual(1, fixture.Service.CompletedRuns);
        Assert.IsFalse(fixture.Service.IsRunning, "The counter must only advance once IsRunning has cleared, so a poller reacting to it sees a finished run.");
    }

    [TestMethod]
    public async Task Compact_WhenTwoStartsRace_ExactlyOneRunIsAccepted()
    {
        await using var fixture = await CreateBloatedAsync();
        var blocking = new BlockingScopeFactory(fixture.ScopeFactory);
        var service = fixture.CreateSiblingService(blocking);

        var results = await Task.WhenAll(
            Task.Run(() => service.TryStartAsync(CancellationToken.None)),
            Task.Run(() => service.TryStartAsync(CancellationToken.None)));

        Assert.AreEqual(1, results.Count(r => r.Started), "Exactly one concurrent start may win.");
        Assert.AreEqual(1, results.Count(r => r.Outcome == CompactionStartOutcome.Rejected));

        blocking.Release();
        await service.WhenIdleAsync();
        Assert.AreEqual(1, service.CompletedRuns);
    }

    [TestMethod]
    public async Task Compact_WhenTheCheckpointCannotBeCreated_RecordsFailureAndReleasesEverything()
    {
        await using var fixture = await CreateBloatedAsync();
        var fileBefore = fixture.FileLength;
        var service = fixture.CreateSiblingService(new ThrowingScopeFactory());

        var start = await service.TryStartAsync(CancellationToken.None);
        await service.WhenIdleAsync();

        Assert.IsTrue(start.Started, "Preflight passes; the failure happens inside the run.");
        var last = service.GetStatus().LastResult;
        Assert.IsNotNull(last);
        Assert.AreEqual(CompactionOutcome.Failed, last.Outcome);
        StringAssert.Contains(last.Message, "Simulated failure");
        Assert.AreEqual(0L, last.ReclaimedBytes, "A failed run must never claim reclaimed space.");
        Assert.IsFalse(service.IsRunning);
        Assert.IsNull(fixture.OperationLock.CurrentOperation, "The destructive lock must be released after a failure.");
        Assert.IsFalse(fixture.HeavyWork.IsHeld, "The heavy-work gate must be released after a failure.");
        Assert.AreEqual(fileBefore, fixture.FileLength, "The database must be untouched when the run fails before the rebuild.");
        Assert.AreEqual(0, fixture.CheckpointFiles().Length, "No pre-compaction copy is left when nothing was rebuilt.");
        Assert.AreEqual(1, service.CompletedRuns);

        // A failed run must not wedge the service: the next attempt is accepted.
        var retry = await fixture.Service.TryStartAsync(CancellationToken.None);
        Assert.IsTrue(retry.Started, retry.Message);
    }

    [TestMethod]
    public async Task Compact_WhenARefreshIsWaitingForTheGate_ItWaitsForTheRunInsteadOfFailing()
    {
        await using var fixture = await CreateBloatedAsync();
        var blocking = new BlockingScopeFactory(fixture.ScopeFactory);
        var service = fixture.CreateSiblingService(blocking);
        Assert.IsTrue((await service.TryStartAsync(CancellationToken.None)).Started);
        Assert.IsTrue(blocking.WaitUntilEntered(TimeSpan.FromSeconds(10)));

        // This is what SnapshotRefreshService does at the start of a refresh.
        var refreshWaiter = fixture.HeavyWork.AcquireAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.IsFalse(refreshWaiter.IsCompleted, "A refresh must not run concurrently with the rebuild.");

        blocking.Release();
        await service.WhenIdleAsync();

        using var handle = await refreshWaiter.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsNotNull(handle, "The waiting refresh proceeds once compaction releases the gate.");
    }

    [TestMethod]
    public async Task Compact_WhenTheDatabaseFileIsDamaged_FailsAndLeavesTheFileUnchanged()
    {
        await using var fixture = await CreateBloatedAsync();
        // Drop the tail of the file so pages the header promises are missing.
        SqliteConnection.ClearAllPools();
        await using (var stream = new FileStream(fixture.DatabasePath, FileMode.Open, FileAccess.Write))
            stream.SetLength(stream.Length / 2);
        var hashBefore = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(fixture.DatabasePath)));

        CompactionStartResult? start = null;
        Exception? startError = null;
        try { start = await fixture.Service.TryStartAsync(CancellationToken.None); }
        catch (Exception ex) { startError = ex; }
        await fixture.Service.WhenIdleAsync();

        // Either preflight refuses it or the run fails integrity checks; what matters is it never "succeeds".
        var last = fixture.Service.GetStatus().LastResult;
        var refused = startError is not null || start is { Outcome: not CompactionStartOutcome.Started };
        var failed = last is { Outcome: CompactionOutcome.Failed };
        Assert.IsTrue(refused || failed, $"A damaged database must not compact (start={start?.Outcome}, last={last?.Outcome}).");
        Assert.AreNotEqual(CompactionOutcome.Succeeded, last?.Outcome);
        Assert.AreEqual(
            hashBefore,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(fixture.DatabasePath))),
            "The damaged file must not be modified by a refused or failed run.");
        Assert.IsNull(fixture.OperationLock.CurrentOperation);
        Assert.IsFalse(fixture.HeavyWork.IsHeld);
    }
}
