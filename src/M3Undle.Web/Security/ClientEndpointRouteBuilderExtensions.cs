namespace M3Undle.Web.Security;

/// <summary>Marks the HDHomeRun addresses.</summary>
internal sealed class HdhrSurface
{
    public static bool Contains(HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<HdhrSurface>() is not null;
}

public static class ClientEndpointRouteBuilderExtensions
{
    public static RouteGroupBuilder MapClientSurface(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(string.Empty);
        group.AddEndpointFilter<ClientEndpointAccessFilter>();
        group.ExcludeFromDescription();
        return group;
    }

    /// <summary>HDHomeRun discovery, lineup and tuning. It has its own password switch and its own allowed networks.</summary>
    public static RouteGroupBuilder MapHdhrSurface(this IEndpointRouteBuilder app)
    {
        // The network check comes first, so a device from elsewhere can't try passwords either.
        var group = app.MapGroup(string.Empty);
        group.WithMetadata(new HdhrSurface());
        group.AddEndpointFilter<HdhrNetworkFilter>();
        return group.MapClientSurface();
    }
}
