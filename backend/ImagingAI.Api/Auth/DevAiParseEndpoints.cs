using System.Text.Json.Serialization;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace ImagingAI.Api.Auth;

internal static class DevAiParseEndpoints
{
    private const string Route = "/api/dev/ai-parse/{caseId:long:min(1)}";

    internal static void MapDevAiParse(this IEndpointRouteBuilder endpoints, IWebHostEnvironment environment)
    {
        if (!environment.IsDevelopment()) return;

        endpoints.MapPost(Route, ParseAsync)
            .RequireAuthorization(MedicalReviewerAuthorization.PolicyName)
            .WithMetadata(new DevAiParseEndpoint());
    }

    internal static bool IsAllowed(HttpContext context) =>
        HttpMethods.IsPost(context.Request.Method) &&
        context.GetEndpoint()?.Metadata.GetMetadata<DevAiParseEndpoint>() is not null &&
        context.Request.RouteValues.TryGetValue("caseId", out var id) &&
        context.Request.Path == $"/api/dev/ai-parse/{id}";

    private static async Task<IResult> ParseAsync(long caseId, DevAiParseRequest request, HttpContext context,
        [FromServices] ReviewerSessionAntiforgery csrf, [FromServices] DevAiParseService service, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!await csrf.ValidateAsync(context))
            return Results.Json(new { succeeded = false, code = "forbidden" }, statusCode: 403);

        var (status, code, parsed) = await service.ParseAsync(caseId, context.User, request.ConfirmSyntheticCase,
            () => AuthRegistration.RevalidateCurrentSessionAsync(context, context.User), token);
        if (status == 401 && AuthRegistration.IsAccountStoreUnavailable(context))
            return Results.Json(new { succeeded = false, code = "account_store_unavailable" }, statusCode: 503);
        return parsed is null
            ? Results.Json(new { succeeded = false, code }, statusCode: status)
            : Results.Ok(new { succeeded = true, result = parsed.Report, candidate = parsed.Candidate });
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record DevAiParseRequest(bool ConfirmSyntheticCase);

    private sealed record DevAiParseEndpoint;
}
