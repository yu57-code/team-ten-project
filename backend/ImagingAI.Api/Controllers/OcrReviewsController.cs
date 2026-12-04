using System.Globalization;
using System.Text;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using ImagingAI.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Controllers;

[ApiController]
[Route("api/ocr/reviews")]
public sealed class OcrReviewsController(
    OcrReviewService reviewService,
    IWebHostEnvironment environment) : ControllerBase
{
    /// <summary>取得系統目前累積的所有報告類型清單（供上傳與覆核選單動態載入）。</summary>
    [HttpGet("report-types")]
    public async Task<ActionResult<IReadOnlyList<string>>> GetReportTypes(CancellationToken token)
    {
        var types = await reviewService.GetKnownReportTypesAsync(token);
        return Ok(types);
    }

    /// <summary>取得所有待覆核病例 ID 清單。</summary>
    [HttpGet("pending-ids")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public Task<IActionResult> GetPendingIds(CancellationToken token) =>
        ReviewerReadAsync(async (scope, actor) => Ok((await reviewService
            .GetReviewerPendingSummariesAsync(scope, actor, token)).Select(item => item.CaseId).ToArray()), token);

    /// <summary>取得所有待覆核病例摘要清單（供側邊抽屜搜尋與切換）。</summary>
    [HttpGet("pending-summaries")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public Task<IActionResult> GetPendingSummaries(CancellationToken token) =>
        ReviewerReadAsync(async (scope, actor) => Ok(await reviewService.GetReviewerPendingSummariesAsync(scope, actor, token)), token);

    [HttpGet("{caseId:long:min(1)}/pages/{pageNumber:int:min(1)}/image")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public Task<IActionResult> GetReviewerPageImage(long caseId, int pageNumber, string? publication,
        [FromServices] ReviewService verifiedReviews, CancellationToken token) =>
        ReviewerReadAsync(async (scope, actor) =>
        {
            if (!await verifiedReviews.CanReadReviewerPendingAsync(scope, actor, caseId, token))
                return NotFound();
            var result = await verifiedReviews.GetPreviewAsync(caseId, pageNumber, token, publication);
            if (result.Status != ReviewPreviewStatus.Success || result.Png is null ||
                !await verifiedReviews.ReviewerPendingReports(scope, actor)
                    .AnyAsync(report => report.ReportId == caseId, token))
                return NotFound();
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(result.Png, "image/png");
        }, token);

    [HttpGet("{caseId:long:min(1)}")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public Task<IActionResult> GetReviewerDetail(long caseId, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        return ReviewerReadAsync(async (scope, actor) =>
            await reviewService.GetReviewerDetailAsync(caseId, scope, actor, token) is { } detail
                ? Ok(detail) : NotFound(), token);
    }

    private async Task<IActionResult> ReviewerReadAsync(
        Func<ReviewerCaseScope, MedicalReviewerAuthorization.Actor, Task<IActionResult>> read, CancellationToken token)
    {
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor)
            return Forbid(AuthRegistration.Scheme);
        try
        {
            var result = await read(HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(), actor);
            if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User))
                return AuthRegistration.IsAccountStoreUnavailable(HttpContext)
                    ? StatusCode(503, AuthRegistration.Problem(503, "account_store_unavailable"))
                    : Challenge(AuthRegistration.Scheme);
            return result;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return StatusCode(503, AuthRegistration.Problem(503, "review_store_unavailable"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or MrnWorkflowException)
        {
            return NotFound();
        }
    }

    /// <summary>取得所有已完成覆核並轉換結構化資料的病例清單。</summary>
    [HttpGet("completed")]
    public async Task<ActionResult<IReadOnlyList<ArchivedStructuredCaseDto>>> GetCompletedStructuredCases(CancellationToken token)
    {
        var items = await reviewService.GetCompletedStructuredCasesAsync(token);
        return Ok(items);
    }

    /// <summary>取得第一筆待覆核病例明細。</summary>
    [HttpGet("next")]
    public async Task<ActionResult<CaseReviewDetailDto>> GetNextReview(CancellationToken token)
    {
        var detail = await reviewService.GetReviewAsync(null, token);
        return detail is null ? NotFound() : Ok(detail);
    }

    /// <summary>依病例編號取得覆核明細。</summary>
    [HttpGet("{caseId}")]
    public async Task<ActionResult<CaseReviewDetailDto>> GetReview(string caseId, CancellationToken token)
    {
        var detail = await reviewService.GetReviewAsync(caseId, token);
        return detail is null ? NotFound() : Ok(detail);
    }

    /// <summary>儲存待覆核草稿。</summary>
    [HttpPut("{caseId:long:min(1)}/draft")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public async Task<IActionResult> SaveDraft(long caseId, [FromBody] ReviewerSaveRequest request,
        CancellationToken token)
    {
        var diagnosticId = BeginReviewDiagnostic("Draft");
        Response.Headers.CacheControl = "no-store";
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        if (!await HttpContext.RequestServices.GetRequiredService<ReviewerSessionAntiforgery>().ValidateAsync(HttpContext))
            return StatusCode(403, AuthRegistration.Problem(403, "forbidden"));
        if (request.Detail is null || request.Detail.CaseId != caseId.ToString(CultureInfo.InvariantCulture))
            return BadRequest(AuthRegistration.Problem(400, "invalid_review_request"));
        if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User)) return Challenge(AuthRegistration.Scheme);
        try
        {
            var response = await reviewService.SaveReviewerDraftAsync(caseId,
                HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(), actor, request.Detail,
                _ => AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User), token);
            LogReviewDiagnostic("Draft", diagnosticId, response.Succeeded ? 200 : 409);
            return response.Succeeded ? Ok(response) : Conflict(response);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is Npgsql.NpgsqlException or TimeoutException or DbUpdateException or InvalidOperationException)
        {
            LogReviewDiagnostic("Draft", diagnosticId, 503,
                (error as Npgsql.PostgresException ?? error.InnerException as Npgsql.PostgresException)?.SqlState);
            return StatusCode(503, AuthRegistration.Problem(503, "review_store_unavailable"));
        }
    }

    /// <summary>送出審核並轉換 TW Core FHIR Bundle。</summary>
    [HttpPost("{caseId:long:min(1)}/submit")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public async Task<IActionResult> SubmitReview(long caseId, [FromBody] ReviewerSaveRequest request,
        CancellationToken token)
    {
        var diagnosticId = BeginReviewDiagnostic("Submit");
        Response.Headers.CacheControl = "no-store";
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        if (!await HttpContext.RequestServices.GetRequiredService<ReviewerSessionAntiforgery>().ValidateAsync(HttpContext))
            return StatusCode(403, AuthRegistration.Problem(403, "forbidden"));
        if (request.Detail is null || request.Detail.CaseId != caseId.ToString(CultureInfo.InvariantCulture))
            return BadRequest(AuthRegistration.Problem(400, "invalid_review_request"));
        if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User)) return Challenge(AuthRegistration.Scheme);
        try
        {
            var response = await reviewService.SubmitReviewerAsync(caseId,
                HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(), actor, request.Detail,
                _ => AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User), token);
            LogReviewDiagnostic("Submit", diagnosticId, response.Succeeded ? 200 : 409);
            return response.Succeeded ? Ok(response) : Conflict(response);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is Npgsql.NpgsqlException or TimeoutException or DbUpdateException or InvalidOperationException)
        {
            LogReviewDiagnostic("Submit", diagnosticId, 503,
                (error as Npgsql.PostgresException ?? error.InnerException as Npgsql.PostgresException)?.SqlState);
            return StatusCode(503, AuthRegistration.Problem(503, "review_store_unavailable"));
        }
    }

    private string BeginReviewDiagnostic(string operation)
    {
        var suppliedId = Request.Headers["X-Review-Diagnostic-Id"].ToString();
        var id = Guid.TryParseExact(suppliedId, "N", out var parsed) ? parsed.ToString("N") : "-";
        Response.Headers["X-Review-Trace-Id"] = HttpContext.TraceIdentifier;
        HttpContext.RequestServices.GetRequiredService<ILogger<OcrReviewsController>>()
            .LogInformation("ReviewDiag {Operation} {DiagnosticId} {TraceId} action received; request JSON bound",
                operation, id, HttpContext.TraceIdentifier);
        return id;
    }

    private void LogReviewDiagnostic(string operation, string diagnosticId, int status, string? sqlState = null)
    {
        HttpContext.RequestServices.GetRequiredService<ILogger<OcrReviewsController>>()
            .LogInformation("ReviewDiag {Operation} {DiagnosticId} {TraceId} HTTP {Status} SQLSTATE {SqlState}",
                operation, diagnosticId, HttpContext.TraceIdentifier, status, sqlState);
    }

    /// <summary>退回異常佇列。</summary>
    [HttpPost("{caseId:long:min(1)}/return")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public async Task<IActionResult> ReturnToException(long caseId, [FromBody] ReviewerReturnRequest request,
        CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        if (!await HttpContext.RequestServices.GetRequiredService<ReviewerSessionAntiforgery>().ValidateAsync(HttpContext))
            return StatusCode(403, AuthRegistration.Problem(403, "forbidden"));
        if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User)) return Challenge(AuthRegistration.Scheme);
        try
        {
            var response = await reviewService.ReturnReviewerAsync(caseId,
                HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(), actor, request,
                _ => AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User), token);
            return response.Succeeded ? Ok(response) : Conflict(response);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is Npgsql.NpgsqlException or TimeoutException or DbUpdateException or InvalidOperationException)
        {
            return StatusCode(503, AuthRegistration.Problem(503, "review_store_unavailable"));
        }
    }

    /// <summary>匯出已核准病例的 TW Core FHIR Bundle JSON。</summary>
    [HttpGet("{caseId}/fhir")]
    public async Task<IActionResult> ExportFhirBundle(string caseId, CancellationToken token)
    {
        var json = await reviewService.ExportFhirBundleAsync(caseId, token);
        if (string.IsNullOrWhiteSpace(json))
        {
            return NotFound();
        }

        return Content(json, "application/json", Encoding.UTF8);
    }

    /// <summary>讀取指定病例與頁碼的去識別化報告圖片。</summary>
    [HttpGet("{caseId}/pages/{pageNumber:int}/image")]
    public IActionResult GetDeidentifiedPageImage(string caseId, int pageNumber)
    {
        if (!long.TryParse(caseId, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId) ||
            reportId <= 0 ||
            pageNumber <= 0)
        {
            return BadRequest();
        }

        var reportOcrDir = Path.Combine(
            environment.ContentRootPath,
            "PrivateUploads",
            "ocr",
            reportId.ToString(CultureInfo.InvariantCulture));

        if (!Directory.Exists(reportOcrDir))
        {
            return NotFound();
        }

        var fileName = $"page_{pageNumber:D3}.png";
        var latestImage = Directory
            .GetFiles(reportOcrDir, fileName, SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .FirstOrDefault();

        if (latestImage is null || !latestImage.Exists)
        {
            return NotFound();
        }

        return PhysicalFile(latestImage.FullName, "image/png");
    }
}
