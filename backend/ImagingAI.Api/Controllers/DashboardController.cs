using ImagingAI.Api.Models;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using System.Globalization;

namespace ImagingAI.Api.Controllers;

[ApiController]
[Route("api/dashboard")]
[Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
public sealed class DashboardController(DashboardService dashboardService) : ControllerBase
{
    [HttpGet("stats")]
    public Task<IActionResult> GetStats(CancellationToken token) =>
        ReadAsync(async (scope, actor) => Ok(await dashboardService.GetReviewerStatsAsync(scope, actor, token)));

    [HttpGet("cases")]
    public Task<IActionResult> GetCases(string? search, string? filter, string? cursor, CancellationToken token)
    {
        if (search?.Length > 64 || !TryReadCursor(cursor, out var before) ||
            filter is not (null or "All" or "PendingReview" or "Exception" or "Processing" or "Completed"))
            return Task.FromResult<IActionResult>(BadRequest(AuthRegistration.Problem(400, "invalid_request")));
        return ReadAsync(async (scope, actor) => Ok(await dashboardService.GetReviewerCasesAsync(
            scope, actor, search, filter, before, null, token)));
    }

    [HttpGet("cases/{caseId:long:min(1)}")]
    public Task<IActionResult> GetCase(long caseId, CancellationToken token) =>
        ReadAsync(async (scope, actor) =>
        {
            var page = await dashboardService.GetReviewerCasesAsync(scope, actor, null, null, null, caseId, token);
            return page.Items.SingleOrDefault() is { } item ? Ok(item) :
                NotFound(AuthRegistration.Problem(404, "not_found"));
        });

    private async Task<IActionResult> ReadAsync(
        Func<ReviewerCaseScope, MedicalReviewerAuthorization.Actor, Task<IActionResult>> read)
    {
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor)
            return Forbid(AuthRegistration.Scheme);
        try
        {
            return await read(HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(), actor);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return StatusCode(503, AuthRegistration.Problem(503, "case_store_unavailable"));
        }
    }

    private static bool TryReadCursor(string? value, out (DateTime At, long Id)? cursor)
    {
        cursor = null;
        if (value is null) return true;
        var parts = value.Split(':');
        if (parts.Length != 2 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks > DateTime.MaxValue.Ticks ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;
        cursor = (new DateTime(ticks, DateTimeKind.Unspecified), id);
        return true;
    }
}
