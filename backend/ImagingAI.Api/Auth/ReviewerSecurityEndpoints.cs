using ImagingAI.Api.Data;
using ImagingAI.Api.Controllers;
using ImagingAI.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace ImagingAI.Api.Auth;

internal static class ReviewerSecurityEndpoints
{
    private const string CsrfPath = "/api/reviewer/csrf";

    internal static void MapReviewerSecurity(this IEndpointRouteBuilder endpoints)
    {
        MapRead(CsrfPath, (HttpContext context, ReviewerSessionAntiforgery csrf) =>
            {
                return context.Response.WriteAsJsonAsync(new { requestToken = csrf.Issue(context) },
                    cancellationToken: context.RequestAborted);
            });
        MapRead("/api/reviewer/uploads/report-types", async ([FromServices] ImagingAiDbContext db, CancellationToken token) =>
        {
            var catalog = await db.ReportTypes.AsNoTracking().Where(type => type.IsActive)
                .OrderBy(type => type.TypeCode).Select(type => type.TypeCode).ToListAsync(token);
            return UploadController.ProvisionalReportTypes.Concat(catalog).Distinct(StringComparer.Ordinal).ToArray();
        });
        MapRead("/api/reviewer/uploads/{reportId:long:min(1)}/status", ReadStatusAsync);

        void MapRead(string path, Delegate handler) => endpoints.MapGet(path, handler)
            .RequireAuthorization(MedicalReviewerAuthorization.PolicyName)
            .AddEndpointFilter(async (invocation, next) =>
            {
                var context = invocation.HttpContext;
                if (context.Request.Headers.ContainsKey("Origin") && !ReviewerSessionAntiforgery.HasSameOrigin(context))
                    return Results.Json(AuthRegistration.Problem(403, "forbidden"), statusCode: 403,
                        contentType: "application/problem+json");
                try
                {
                    return await next(invocation);
                }
                catch (Exception error) when (error is NpgsqlException or TimeoutException)
                {
                    return Results.Json(AuthRegistration.Problem(503, "case_store_unavailable"), statusCode: 503,
                        contentType: "application/problem+json");
                }
            })
            .WithMetadata(new ReviewerReadEndpoint(path));
    }

    private static async Task<IResult> ReadStatusAsync(long reportId, HttpContext context,
        [FromServices] ImagingAiDbContext db, [FromServices] ReviewerCaseScope scope, CancellationToken token)
    {
        if (MedicalReviewerAuthorization.GetActor(context.User) is not { } actor)
            return Results.Forbid();

        var row = await scope.Reports(db.ClinicalReports.AsNoTracking(), actor)
            .Where(report => report.ReportId == reportId)
            .Select(report => new { report.ProcessingStatus })
            .SingleOrDefaultAsync(token);
        if (row is null)
            return Results.NotFound(AuthRegistration.Problem(404, "not_found"));

        var (status, label, stageIndex, stageState) = DashboardService.MapPipelineProgress(row.ProcessingStatus);
        var progress = await context.RequestServices.GetRequiredService<ReviewerAiProgress>()
            .ReadAsync(reportId, actor.UserId, row.ProcessingStatus, token);
        return Results.Ok(new { status, statusLabel = label, stageIndex, stageState,
            stageNotes = progress.Notes, stageStates = progress.States });
    }

    internal static bool IsAllowed(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ReviewerReadEndpoint>() is not { } endpoint)
            return false;

        var expectedPath = context.Request.RouteValues.TryGetValue("reportId", out var id)
            ? $"/api/reviewer/uploads/{id}/status"
            : endpoint.Path;
        if (context.Request.Path != expectedPath)
            return false;

        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private sealed record ReviewerReadEndpoint(string Path);
}
