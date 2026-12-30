using M3Undle.Web.Application;
using M3Undle.Web.Contracts;
using M3Undle.Web.Security;
using Microsoft.AspNetCore.Http.HttpResults;

namespace M3Undle.Web.Api;

public static class SharedGroupApiEndpoints
{
    public static IEndpointRouteBuilder MapSharedGroupApiEndpoints(this IEndpointRouteBuilder app)
    {
        var groups = app.MapGroup("/api/v1/shared-groups");
        groups.RequireAuthorization(UiAccessPolicy.Name);
        groups.WithTags("Shared Groups");

        groups.MapGet("/", async (SharedGroupService svc, CancellationToken ct) => TypedResults.Ok(await svc.ListAsync(ct)))
            .WithSummary("List shared groups");
        groups.MapPost("/", CreateAsync).WithSummary("Create a shared group");
        groups.MapPut("/{groupId}", async (string groupId, UpdateSharedGroupRequest request, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.UpdateAsync(groupId, request, ct))).WithSummary("Replace a shared group's settings");
        groups.MapPost("/{groupId}/copy", CopyAsync).WithSummary("Copy a shared group");
        groups.MapDelete("/{groupId}", async (string groupId, SharedGroupService svc, CancellationToken ct, bool evenIfUsed = false) =>
            ToResult(await svc.DeleteAsync(groupId, evenIfUsed, ct))).WithSummary("Delete a shared group");
        groups.MapPost("/{groupId}/publish", async (string groupId, SharedGroupService svc, CancellationToken ct) =>
        {
            await svc.PublishAsync(groupId, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Update the lineups of the profiles that use a shared group");

        groups.MapGet("/{groupId}/channels", async (string groupId, SharedGroupService svc, CancellationToken ct) =>
            TypedResults.Ok(await svc.ListChannelsAsync(groupId, ct))).WithSummary("List a shared group's channels in order");
        groups.MapPost("/{groupId}/channels", async (string groupId, SharedGroupChannelIdsRequest request, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.AddChannelsAsync(groupId, request.ChannelIds, ct))).WithSummary("Add provider channels to a shared group");
        groups.MapPut("/{groupId}/channel-order", async (string groupId, SharedGroupChannelIdsRequest request, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.SetChannelOrderAsync(groupId, request.ChannelIds, ct))).WithSummary("Set the order of a shared group's channels");
        groups.MapPut("/channels/{channelId}", async (string channelId, UpdateSharedGroupChannelRequest request, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.UpdateChannelAsync(channelId, request, ct))).WithSummary("Set a channel's number, name and guide ID");
        groups.MapDelete("/channels/{channelId}", async (string channelId, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.RemoveChannelAsync(channelId, ct))).WithSummary("Remove a channel from its shared group");
        groups.MapPut("/channels/{channelId}/sources", async (string channelId, SetChannelSourcesRequest request, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.SetSourcesAsync(channelId, request.ProviderChannelIds, ct))).WithSummary("Set what a channel plays from, in order");
        groups.MapGet("/channel-search", async (string? q, string? providerId, SharedGroupService svc, CancellationToken ct) =>
            TypedResults.Ok(await svc.SearchChannelsAsync(q, providerId, ct))).WithSummary("Search every provider's live channels");

        groups.MapGet("/{groupId}/links", async (string groupId, SharedGroupService svc, CancellationToken ct) =>
            TypedResults.Ok(await svc.ListLinksAsync(groupId, ct))).WithSummary("List linked provider groups");
        groups.MapPut("/{groupId}/links/{providerGroupId}", async (string groupId, string providerGroupId, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.AddLinkAsync(groupId, providerGroupId, ct))).WithSummary("Link a provider group");
        groups.MapDelete("/{groupId}/links/{providerGroupId}", async (string groupId, string providerGroupId, SharedGroupService svc, CancellationToken ct) =>
        {
            await svc.RemoveLinkAsync(groupId, providerGroupId, ct);
            return TypedResults.NoContent();
        }).WithSummary("Unlink a provider group");

        var profile = app.MapGroup("/api/v1/profiles/{profileId}/groups");
        profile.RequireAuthorization(UiAccessPolicy.Name);
        profile.WithTags("Shared Groups");
        profile.MapGet("/", async (string profileId, SharedGroupService svc, CancellationToken ct) =>
            TypedResults.Ok(await svc.GetProfileGroupsAsync(profileId, ct))).WithSummary("List a profile's groups in order");
        profile.MapPut("/", async (string profileId, SetProfileGroupsRequest request, SharedGroupService svc, CancellationToken ct) =>
            ToResult(await svc.SetProfileGroupsAsync(profileId, request.Groups, ct))).WithSummary("Set a profile's shared groups and the order of its groups");
        profile.MapPost("/save-as-shared", SaveAsSharedAsync).WithSummary("Make a shared group from one of the profile's groups");

        return app;
    }

    private static async Task<Results<Ok<SharedGroupDto>, ProblemHttpResult>> CreateAsync(
        CreateSharedGroupRequest request, SharedGroupService svc, CancellationToken ct)
    {
        var (group, error) = await svc.CreateAsync(request.Name, request.DisplayName, ct);
        return group is null ? Problem(error) : TypedResults.Ok(group);
    }

    private static async Task<Results<Ok<string>, ProblemHttpResult>> CopyAsync(
        string groupId, CreateSharedGroupRequest request, SharedGroupService svc, CancellationToken ct)
    {
        var (copyId, error) = await svc.CopyAsync(groupId, request.Name, ct);
        return copyId is null ? Problem(error) : TypedResults.Ok(copyId);
    }

    private static async Task<Results<Ok<string>, ProblemHttpResult>> SaveAsSharedAsync(
        string profileId, SaveAsSharedGroupRequest request, SharedGroupService svc, CancellationToken ct)
    {
        var (groupId, error) = await svc.SaveAsSharedAsync(profileId, request, ct);
        return groupId is null ? Problem(error) : TypedResults.Ok(groupId);
    }

    private static Results<NoContent, ProblemHttpResult> ToResult(string? error) =>
        error is null ? TypedResults.NoContent() : Problem(error);

    private static ProblemHttpResult Problem(string? error) =>
        TypedResults.Problem(error, statusCode: StatusCodes.Status400BadRequest);
}
