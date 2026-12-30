using System.Collections.Immutable;

namespace M3Undle.Web.Application;

/// <summary>What one refresh run has to do. Requests waiting for the same run are merged, never dropped.</summary>
public sealed record RefreshRequest
{
    /// <summary>Download every provider, and build each profile whose provider answered.</summary>
    public static RefreshRequest Full { get; } = new() { FetchAll = true };

    /// <summary>Build every profile from stored data.</summary>
    public static RefreshRequest Build { get; } = new() { BuildAll = true };

    public bool FetchAll { get; private init; }

    public bool BuildAll { get; private init; }

    /// <summary>Providers to download even when their data is already stored. Every profile using them is built.</summary>
    public ImmutableHashSet<string> FetchProviderIds { get; private init; } = [];

    /// <summary>Profiles to build, after downloading only those of their providers whose data is not stored.</summary>
    public ImmutableHashSet<string> ProfileIds { get; private init; } = [];

    public static RefreshRequest ForProfiles(IEnumerable<string> profileIds, IEnumerable<string>? fetchProviderIds = null) => new()
    {
        ProfileIds = [.. profileIds],
        FetchProviderIds = [.. fetchProviderIds ?? []],
    };

    /// <summary>True when no provider can be downloaded by this run.</summary>
    public bool IsBuildOnly => !FetchAll && FetchProviderIds.IsEmpty && ProfileIds.IsEmpty;

    public RefreshRequest Merge(RefreshRequest other) => new()
    {
        FetchAll = FetchAll || other.FetchAll,
        BuildAll = BuildAll || other.BuildAll,
        FetchProviderIds = FetchProviderIds.Union(other.FetchProviderIds),
        ProfileIds = ProfileIds.Union(other.ProfileIds),
    };
}
