using ImagingAI.Api.Services;
using Npgsql;

namespace ImagingAI.Api.Auth;

internal static class ReviewerStructuredOutputEndpoints
{
    private const string Root = "/api/reviewer/structured-outputs";
    private sealed record StructuredRoute(Func<HttpContext, string> ExpectedPath);

    internal static void MapReviewerStructuredOutputs(this IEndpointRouteBuilder endpoints)
    {
        Map(Root, _ => Root,
            async (HttpContext context, ReviewerStructuredOutputService service, CancellationToken token) =>
                Results.Ok(await service.ListAsync(MedicalReviewerAuthorization.GetActor(context.User)!, token)));

        Map(Root + "/{reportId:long:min(1)}", context => $"{Root}/{context.Request.RouteValues["reportId"]}",
            async (long reportId, HttpContext context, ReviewerStructuredOutputService service, CancellationToken token) =>
                await service.DetailAsync(MedicalReviewerAuthorization.GetActor(context.User)!, reportId, token) is { } result
                    ? Results.Ok(result) : NotFound());

        Map(Root + "/{reportId:long:min(1)}/versions/{version:int:min(1)}/fhir",
            context => $"{Root}/{context.Request.RouteValues["reportId"]}/versions/{context.Request.RouteValues["version"]}/fhir",
            async (long reportId, int version, HttpContext context, ReviewerStructuredOutputService service, CancellationToken token) =>
                await service.FhirAsync(MedicalReviewerAuthorization.GetActor(context.User)!, reportId, version, token) is { } json
                    ? Results.Text(json, "application/fhir+json") : NotFound());

        void Map(string route, Func<HttpContext, string> expectedPath, Delegate handler) =>
            endpoints.MapGet(route, handler)
                .WithMetadata(new StructuredRoute(expectedPath))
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
            context.GetEndpoint()?.Metadata.GetMetadata<StructuredRoute>() is not { } route ||
            context.Request.Path != route.ExpectedPath(context))
            return false;
        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private static IResult NotFound() => Results.NotFound(AuthRegistration.Problem(404, "not_found"));
}
