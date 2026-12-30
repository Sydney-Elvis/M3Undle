using M3Undle.Web.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace M3Undle.Web.Tests.Settings;

[TestClass]
public sealed class SnapshotRefreshQueueTests
{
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
