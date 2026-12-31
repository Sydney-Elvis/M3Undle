using M3Undle.Web.Application;
using M3Undle.Web.Contracts;
using M3Undle.Web.Security;
using Microsoft.AspNetCore.Http.HttpResults;

namespace M3Undle.Web.Api;

public static class LoginApiEndpoints
{
    public static IEndpointRouteBuilder MapLoginApiEndpoints(this IEndpointRouteBuilder app)
    {
        var logins = app.MapGroup("/api/v1/logins");
        logins.RequireAuthorization(UiAccessPolicy.Name);
        logins.WithTags("Logins");

        logins.MapGet("/", async (LoginService svc, CancellationToken ct) => TypedResults.Ok(await svc.ListAsync(ct)))
            .WithSummary("List playback logins");
        logins.MapPost("/", CreateAsync).WithSummary("Create a playback login");
        logins.MapPut("/{loginId}", async (string loginId, SaveLoginRequest request, LoginService svc, CancellationToken ct) =>
            ToResult(await svc.UpdateAsync(loginId, request, ct))).WithSummary("Replace a playback login's settings");
        logins.MapDelete("/{loginId}", async (string loginId, LoginService svc, CancellationToken ct) =>
            ToResult(await svc.DeleteAsync(loginId, ct))).WithSummary("Delete a playback login");
        return app;
    }

    private static async Task<Results<Ok<LoginDto>, ValidationProblem>> CreateAsync(SaveLoginRequest request, LoginService svc, CancellationToken ct)
    {
        var (id, error) = await svc.CreateAsync(request, ct);
        return error is not null
            ? Problem(error)
            : TypedResults.Ok((await svc.ListAsync(ct)).Single(x => x.LoginId == id));
    }

    private static Results<NoContent, NotFound, ValidationProblem> ToResult(string? error) => error switch
    {
        null => TypedResults.NoContent(),
        LoginService.LoginMissing => TypedResults.NotFound(),
        _ => Problem(error),
    };

    private static ValidationProblem Problem(string error) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["login"] = [error] });
}
