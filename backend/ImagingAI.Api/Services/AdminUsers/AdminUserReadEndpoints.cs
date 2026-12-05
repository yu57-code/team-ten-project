using System.Globalization;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Contracts.AdminUsers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ImagingAI.Api.Services.AdminUsers;

internal static class AdminUserReadEndpoints
{
    internal static void AddAdminReadAuthorizationResponses(this IServiceCollection services)
    {
        var existing = services.Last(service => service.ServiceType == typeof(IAuthorizationMiddlewareResultHandler));
        services.RemoveAll<IAuthorizationMiddlewareResultHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler>(provider =>
            new ReadAuthorizationResultHandler((IAuthorizationMiddlewareResultHandler)
                ActivatorUtilities.CreateInstance(provider, existing.ImplementationType!)));
    }

    internal static void MapAdminUserReads(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/admin");
        group.WithMetadata(new AdminReadEndpoint()).RequireAuthorization(SystemAdminAuthorization.PolicyName);
        group.MapGet("/users", ListAsync);
        group.MapGet("/users/{userId}", GetAsync);
        group.MapGet("/roles", ListRolesAsync);
    }

    internal static bool IsAdminReadEndpoint(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<AdminReadEndpoint>() is not null;

    private static Task<IResult> ListAsync(HttpContext context, IAdminUserReadStore store)
    {
        var input = context.Request.Query;
        if (input.Any(parameter => parameter.Value.Count != 1) ||
            !TryPage(input, "page", 1, out var page) ||
            !TryPage(input, "pageSize", 25, out var pageSize) ||
            (input.TryGetValue("isActive", out var value) && !bool.TryParse(value[0], out _)))
        {
            return Task.FromResult(Problem(AdminUserError.InvalidRequest));
        }

        var query = new AdminUserListQuery(input["search"].Count == 0 ? null : input["search"][0],
            input["roleCode"].Count == 0 ? null : input["roleCode"][0],
            input.ContainsKey("isActive") ? bool.Parse(input["isActive"][0]!) : null, page, pageSize);

        return AdminUserContractValidation.IsValid(query)
            ? ReadAsync(context, () => store.ListAsync(query, context.RequestAborted), response => Results.Json(response))
            : Task.FromResult(Problem(AdminUserError.InvalidRequest));
    }

    private static Task<IResult> GetAsync(HttpContext context, IAdminUserReadStore store,
        AdminUserEntityTag entityTag, IOptions<JsonOptions> json)
    {
        if (!long.TryParse(context.Request.RouteValues["userId"] as string, NumberStyles.None,
                CultureInfo.InvariantCulture, out var userId) || !AdminUserContractValidation.IsUserIdValid(userId))
        {
            return Task.FromResult(Problem(AdminUserError.InvalidRequest));
        }

        return ReadAsync(context, () => store.GetAsync(userId, context.RequestAborted), detail =>
        {
            if (detail is null)
                return Problem(AdminUserError.NotFound);

            var (representation, tag) = CreateRepresentation(detail, entityTag, json.Value.SerializerOptions);
            context.Response.Headers.ETag = tag;
            return Results.Bytes(representation, "application/json; charset=utf-8");
        });
    }

    internal static (byte[] Bytes, string Tag) CreateRepresentation(AdminUserDetailResult detail,
        AdminUserEntityTag entityTag, JsonSerializerOptions options)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(detail.User, options);
        return (bytes, entityTag.Create(detail.User.UserId, detail.AuthVersion, bytes));
    }

    private static Task<IResult> ListRolesAsync(HttpContext context, IAdminUserReadStore store) =>
        ReadAsync(context, () => store.ListRolesAsync(context.RequestAborted), response => Results.Json(response));

    private static bool TryPage(IQueryCollection input, string name, int fallback, out int number)
    {
        number = fallback;
        return !input.TryGetValue(name, out var value) ||
            int.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static async Task<IResult> ReadAsync<T>(HttpContext context, Func<Task<T>> read, Func<T, IResult> respond)
    {
        T value;
        try
        {
            value = await read();
        }
        catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Problem(AdminUserError.Unavailable);
        }
        return respond(value);
    }

    private static IResult Problem(AdminUserError error)
    {
        var problem = AdminUserProblem.Create(error);
        return Results.Json(problem, statusCode: problem.Status, contentType: AdminUserProblem.ContentType);
    }

    private sealed class AdminReadEndpoint;

    // Policy evaluation remains in the existing middleware.
    // Unrelated endpoint results are delegated.
    internal sealed class ReadAuthorizationResultHandler(IAuthorizationMiddlewareResultHandler existing)
        : IAuthorizationMiddlewareResultHandler
    {
        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
            PolicyAuthorizationResult result)
        {
            if (!IsAdminReadEndpoint(context))
                return existing.HandleAsync(next, context, policy, result);

            context.Response.Headers.CacheControl = "no-store";
            if (AuthRegistration.IsAccountStoreUnavailable(context))
                return Problem(AdminUserError.Unavailable).ExecuteAsync(context);
            if (!result.Succeeded)
                return Problem(result.Forbidden ? AdminUserError.Forbidden : AdminUserError.Unauthenticated)
                    .ExecuteAsync(context);

            return existing.HandleAsync(next, context, policy, result);
        }
    }
}
