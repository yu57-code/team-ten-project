using ImagingAI.Api.Services;
using Npgsql;

namespace ImagingAI.Api.Auth;

internal static class ReviewerActivityEndpoints
{
    private const string HistoryPath = "/api/reviewer/history";
    private const string AuditPath = "/api/reviewer/audit";
    private sealed record ActivityRoute(string Path, bool HasId);

    internal static void MapReviewerActivity(this IEndpointRouteBuilder endpoints)
    {
        Map(HistoryPath, HistoryPath, false,
            async (HttpContext context, ReviewerActivityService service, string? range, CancellationToken token) =>
            {
                var today = DateTime.Today;
                DateTime? start = range switch
                {
                    null or "week" => today.AddDays(-(((int)today.DayOfWeek + 6) % 7)),
                    "month" => new DateTime(today.Year, today.Month, 1),
                    "last90Days" => today.AddDays(-90),
                    _ => null
                };
                if (start is null) return Results.BadRequest(AuthRegistration.Problem(400, "invalid_request"));
                return Results.Ok(await service.HistoryAsync(MedicalReviewerAuthorization.GetActor(context.User)!,
                    DateTime.SpecifyKind(start.Value, DateTimeKind.Unspecified), token));
            });
        Map(AuditPath, AuditPath, false,
            async (HttpContext context, ReviewerActivityService service, string? range, CancellationToken token) =>
            {
                var now = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);
                if (range is not (null or "last24Hours" or "last7Days" or "all"))
                    return Results.BadRequest(AuthRegistration.Problem(400, "invalid_request"));
                DateTime? start = range switch { "all" => null, "last7Days" => now.AddDays(-7), _ => now.AddHours(-24) };
                return Results.Ok(await service.AuditAsync(MedicalReviewerAuthorization.GetActor(context.User)!, start, token));
            });
        Map(AuditPath + "/{id:long:min(1)}", AuditPath, true,
            async (long id, HttpContext context, ReviewerActivityService service, CancellationToken token) =>
                await service.AuditDetailAsync(MedicalReviewerAuthorization.GetActor(context.User)!, id, token) is { } row
                    ? Results.Ok(row) : Results.NotFound(AuthRegistration.Problem(404, "not_found")));

        void Map(string pattern, string root, bool hasId, Delegate handler) =>
            endpoints.MapGet(pattern, handler)
                .WithMetadata(new ActivityRoute(root, hasId))
                .RequireAuthorization(MedicalReviewerAuthorization.PolicyName)
                .AddEndpointFilter(async (invocation, next) =>
                {
                    var context = invocation.HttpContext;
                    if (context.Request.Headers.ContainsKey("Origin") && !ReviewerSessionAntiforgery.HasSameOrigin(context))
                        return Results.Json(AuthRegistration.Problem(403, "forbidden"), statusCode: 403,
                            contentType: "application/problem+json");
                    try { return await next(invocation); }
                    catch (Exception error) when (!context.RequestAborted.IsCancellationRequested &&
                        error is NpgsqlException or TimeoutException)
                    {
                        return Results.Json(AuthRegistration.Problem(503, "case_store_unavailable"), statusCode: 503,
                            contentType: "application/problem+json");
                    }
                });
    }

    internal static bool IsAllowed(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ActivityRoute>() is not { } route)
            return false;
        var expected = route.HasId ? $"{route.Path}/{context.Request.RouteValues["id"]}" : route.Path;
        if (context.Request.Path != expected) return false;
        context.Response.Headers.CacheControl = "no-store";
        return true;
    }
}
