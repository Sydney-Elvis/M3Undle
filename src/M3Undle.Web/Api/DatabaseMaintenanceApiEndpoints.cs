using M3Undle.Web.Application.Maintenance;
using M3Undle.Web.Contracts;
using M3Undle.Web.Security;
using Microsoft.AspNetCore.Http.HttpResults;

namespace M3Undle.Web.Api;

public static class DatabaseMaintenanceApiEndpoints
{
    public static IEndpointRouteBuilder MapDatabaseMaintenanceApiEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/maintenance/database");
        group.RequireAuthorization(UiAccessPolicy.Name);
        group.WithTags("Database maintenance");

        group.MapGet("/", GetAsync).WithSummary("Get database storage statistics and the current or last compaction status");
        group.MapPost("/compact", CompactAsync)
            .WithSummary("Start a database compaction. Returns 202 immediately; poll GET for progress.")
            .RequireRateLimiting(BackupApiEndpoints.RateLimitPolicyName);

        return app;
    }

    private static async Task<Ok<DatabaseMaintenanceResponse>> GetAsync(
        DatabaseStorageService storage, DatabaseCompactionService compaction, CancellationToken cancellationToken)
    {
        var stats = await storage.GetStatsAsync(cancellationToken);
        var status = compaction.GetStatus();

        return TypedResults.Ok(new DatabaseMaintenanceResponse
        {
            Storage = new DatabaseStorageResponse
            {
                FileBytes = stats.FileBytes,
                WalBytes = stats.WalBytes,
                AllocatedBytes = stats.AllocatedBytes,
                OccupiedBytes = stats.OccupiedBytes,
                ReusableBytes = stats.ReusableBytes,
                ReusableFraction = stats.ReusableFraction,
                AutoVacuumMode = stats.AutoVacuumMode,
                JournalMode = stats.JournalMode,
                CompactionSuggested = stats.ShouldSuggestCompaction,
            },
            Compaction = new DatabaseCompactionStatusResponse
            {
                IsRunning = status.IsRunning,
                Phase = status.Phase,
                StartedUtc = status.StartedUtc,
                LastResult = status.LastResult is { } last
                    ? new DatabaseCompactionResultResponse
                    {
                        Outcome = last.Outcome.ToString(),
                        StartedUtc = last.StartedUtc,
                        CompletedUtc = last.CompletedUtc,
                        DurationSeconds = last.DurationSeconds,
                        BeforeFileBytes = last.BeforeFileBytes,
                        AfterFileBytes = last.AfterFileBytes,
                        ReclaimedBytes = last.ReclaimedBytes,
                        Message = last.Message,
                    }
                    : null,
            },
        });
    }

    private static async Task<Results<Accepted<StartCompactionResponse>, Ok<StartCompactionResponse>, Conflict<string>>> CompactAsync(
        DatabaseCompactionService compaction, CancellationToken cancellationToken)
    {
        var result = await compaction.TryStartAsync(cancellationToken);
        return result.Outcome switch
        {
            CompactionStartOutcome.Started => TypedResults.Accepted((string?)null, new StartCompactionResponse { Message = result.Message }),
            CompactionStartOutcome.NothingToReclaim => TypedResults.Ok(new StartCompactionResponse { Message = result.Message }),
            _ => TypedResults.Conflict(result.Message),
        };
    }
}
