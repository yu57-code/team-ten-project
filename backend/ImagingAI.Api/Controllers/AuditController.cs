using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace ImagingAI.Api.Controllers;

[ApiController]
[Route("api/audit")]
public sealed class AuditController(AuditService auditService) : ControllerBase
{
    [HttpGet("entries")]
    public async Task<IActionResult> GetEntries(
        [FromQuery] bool caseRelatedOnly = false,
        [FromQuery] DateTime? since = null,
        [FromQuery] string? actor = null,
        [FromQuery] string? currentUserName = null,
        [FromQuery] string? kind = null,
        [FromQuery] string? caseIdKeyword = null,
        CancellationToken token = default)
    {
        var items = await auditService.GetEntriesAsync(
            caseRelatedOnly, since, actor, currentUserName, kind, caseIdKeyword, token);
        return Ok(items);
    }

    [HttpGet("history")]
    public async Task<IActionResult> GetHistory(
        [FromQuery] string? userName = null,
        CancellationToken token = default)
    {
        var items = await auditService.GetHistoryAsync(userName, token);
        return Ok(items);
    }

    [HttpGet("history/stats")]
    public async Task<IActionResult> GetHistoryStats(
        [FromQuery] string? userName = null,
        [FromQuery] string? range = "ThisWeek",
        CancellationToken token = default)
    {
        var stats = await auditService.GetHistoryStatsAsync(userName, range, token);
        return Ok(stats);
    }
}