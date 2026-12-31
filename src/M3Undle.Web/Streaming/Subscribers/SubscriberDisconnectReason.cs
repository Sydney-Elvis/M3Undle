namespace M3Undle.Web.Streaming.Subscribers;

public enum SubscriberDisconnectReason
{
    Completed = 0,
    ClientAborted = 1,
    WriteFailure = 2,
    SlowClient = 3,
    SessionClosed = 4,
    Retuned = 5,
    WriteStall = 6,
    Superseded = 7,
    // The source failed and this viewer can go on with a backup.
    SourceLost = 8,
    // The backup uses another codec, which the player can't follow in the same stream.
    IncompatibleBackup = 9,
}
