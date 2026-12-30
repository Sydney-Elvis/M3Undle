namespace M3Undle.Web.Streaming.Configuration;

// Startup budgets for channels that have backup sources. The values are provisional until
// client startup timeouts have been measured.
public sealed class SourceFailoverOptions
{
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(12);
}
