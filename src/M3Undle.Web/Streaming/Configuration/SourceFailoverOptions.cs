namespace M3Undle.Web.Streaming.Configuration;

// Limits for channels that have backup sources. The values are provisional until client
// timeouts have been measured.
public sealed class SourceFailoverOptions
{
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(12);

    // How long a source that was playing may try to come back before its viewers move to a backup.
    public TimeSpan SwitchAfter { get; set; } = TimeSpan.FromSeconds(4);

    // A source that drops this often within a minute is left, even if it comes back each time.
    public int MaxDropsPerMinute { get; set; } = 5;
}
