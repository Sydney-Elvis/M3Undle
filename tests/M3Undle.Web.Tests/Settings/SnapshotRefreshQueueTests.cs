using M3Undle.Web.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace M3Undle.Web.Tests.Settings;

[TestClass]
public sealed class SnapshotRefreshQueueTests
{
    [TestMethod]
    public void RequestsWaitingTogether_AreMerged_NotDropped()
    {
        var merged = RefreshRequest.ForProfiles(["p1"])
            .Merge(RefreshRequest.ForProfiles(["p2"], ["a"]))
            .Merge(RefreshRequest.Build);

        Assert.IsTrue(merged.ProfileIds.SetEquals(["p1", "p2"]));
        Assert.IsTrue(merged.FetchProviderIds.SetEquals(["a"]));
        Assert.IsTrue(merged.BuildAll);
        Assert.IsFalse(merged.FetchAll);
        Assert.IsFalse(merged.IsBuildOnly, "A build must not hide the profiles waiting for a download.");
        Assert.IsTrue(merged.Merge(RefreshRequest.Full).FetchAll);
        Assert.IsTrue(RefreshRequest.Build.IsBuildOnly);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task QueueBuild_WhileARunIsInProgress_RunsAfterIt()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var eventBus = new AppEventBus();
        var events = eventBus.Subscribe(out var unsubscriber);
        using var _ = unsubscriber;
        var heavyWork = new HeavyWorkGate();
        using var service = new SnapshotRefreshService(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RefreshOptions { StartupDelaySeconds = 0 }),
            eventBus,
            eventService: null!,
            TimeProvider.System,
            new RefreshActivityTracker(),
            heavyWork,
            NullLogger<SnapshotRefreshService>.Instance);

        // Holding the gate keeps the first run in progress.
        var holdFirstRun = await heavyWork.AcquireAsync(CancellationToken.None);
        service.TriggerBuildOnly();
        await service.StartAsync(CancellationToken.None);
        await WaitForRunStartAsync();

        Assert.IsFalse(service.TriggerBuildOnly());
        service.QueueBuild();
        holdFirstRun.Dispose();

        await WaitForRunStartAsync();
        await service.StopAsync(CancellationToken.None);

        async Task WaitForRunStartAsync()
        {
            while ((await events.ReadAsync()).Kind != AppEventKind.RefreshStarted) { }
        }
    }
}
