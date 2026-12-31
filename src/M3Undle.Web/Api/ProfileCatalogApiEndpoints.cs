using M3Undle.Web.Application;
using M3Undle.Web.Contracts;
using M3Undle.Web.Security;
using Microsoft.AspNetCore.Http.HttpResults;

namespace M3Undle.Web.Api;

public static class ProfileCatalogApiEndpoints
{
    public static IEndpointRouteBuilder MapProfileCatalogApiEndpoints(this IEndpointRouteBuilder app)
    {
        var catalog = app.MapGroup("/api/v1/profiles/{profileId}/catalog-selection");
        catalog.RequireAuthorization(UiAccessPolicy.Name);
        catalog.WithTags("Profiles");
        catalog.MapGet("/", GetAsync).WithSummary("Get the movie and series categories a profile publishes");
        catalog.MapPut("/", SetAsync).WithSummary("Choose the movie and series categories a profile publishes");
        return app;
    }

    private static async Task<Results<Ok<ProfileCatalogDto>, NotFound>> GetAsync(string profileId, ProfileCatalogService svc, CancellationToken ct) =>
        await svc.GetAsync(profileId, ct) is { } catalog ? TypedResults.Ok(catalog) : TypedResults.NotFound();

    private static async Task<Results<NoContent, NotFound, ValidationProblem>> SetAsync(
        string profileId, SetProfileCatalogRequest request, ProfileCatalogService svc, CancellationToken ct) =>
        await svc.SetAsync(profileId, request, ct) switch
        {
            null => TypedResults.NoContent(),
            ProfileCatalogService.ProfileMissing => TypedResults.NotFound(),
            var error => TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["catalog"] = [error] }),
        };
}
