using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace ImagingAI.Api.Controllers;

[ApiController]
[Route("api/dashboard")]
public sealed class DashboardController(DashboardService dashboardService) : ControllerBase
{
    [HttpGet("stats")]
    public async Task<ActionResult<DashboardStatsDto>> GetStats(
        [FromQuery] string? userName,
        CancellationToken token)
    {
        var stats = await dashboardService.GetDashboardStatsAsync(userName, token);
        return Ok(stats);
    }

    [HttpGet("cases")]
    public async Task<ActionResult<IReadOnlyList<CaseOverviewItemDto>>> GetCases(CancellationToken token)
    {
        var cases = await dashboardService.GetCasesAsync(token);
        return Ok(cases);
    }

    [HttpGet("cases/{caseId:long}")]
    public async Task<ActionResult<CaseOverviewItemDto>> GetCase(long caseId, CancellationToken token)
    {
        var cases = await dashboardService.GetCasesAsync(token, caseId);
        var item = cases.SingleOrDefault();
        return item is null ? NotFound() : Ok(item);
    }
}
