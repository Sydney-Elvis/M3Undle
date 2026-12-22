namespace M3Undle.Web.Application.Maintenance;

/// <summary>Reports free space for the filesystem containing a path. Abstracted so preflight is testable.</summary>
public interface IFreeSpaceProvider
{
    /// <summary>Bytes available to this process on the volume holding <paramref name="path"/>, or null if unknown.</summary>
    long? GetAvailableBytes(string path);

    /// <summary>Directory SQLite will use for its transient VACUUM database (an approximation of its search order).</summary>
    string GetTempDirectory();

    /// <summary>
    /// True when both paths are, or may be, on the same volume. Implementations must err toward
    /// true when unsure: a false positive only makes preflight more conservative.
    /// </summary>
    bool MayShareVolume(string pathA, string pathB);
}

public sealed class DriveInfoFreeSpaceProvider : IFreeSpaceProvider
{
    public long? GetAvailableBytes(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            // Windows DriveInfo wants a drive root; on Unix it stats the given path, which
            // yields the mount that actually holds it (the /data volume, not "/").
            var target = OperatingSystem.IsWindows() ? Path.GetPathRoot(full) : full;
            if (string.IsNullOrEmpty(target))
                return null;
            return new DriveInfo(target).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public string GetTempDirectory()
    {
        // SQLite's unix order is SQLITE_TMPDIR, TMPDIR, /var/tmp, /usr/tmp, /tmp.
        var sqliteTmp = Environment.GetEnvironmentVariable("SQLITE_TMPDIR");
        if (!string.IsNullOrWhiteSpace(sqliteTmp) && Directory.Exists(sqliteTmp))
            return sqliteTmp;
        return Path.GetTempPath();
    }

    public bool MayShareVolume(string pathA, string pathB)
    {
        // On Windows the drive root is exact. Elsewhere we cannot cheaply tell mounts apart,
        // so assume shared (conservative).
        if (OperatingSystem.IsWindows())
        {
            return string.Equals(
                Path.GetPathRoot(Path.GetFullPath(pathA)),
                Path.GetPathRoot(Path.GetFullPath(pathB)),
                StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }
}
