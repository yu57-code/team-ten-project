using System.Globalization;
using System.Text;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Mvc;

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
    public async Task<ActionResult<IReadOnlyList<string>>> GetPendingIds(CancellationToken token)
    {
        var ids = await reviewService.GetPendingReviewIdsAsync(token);
        return Ok(ids);
    }

    /// <summary>取得所有待覆核病例摘要清單（供側邊抽屜搜尋與切換）。</summary>
    [HttpGet("pending-summaries")]
    public async Task<ActionResult<IReadOnlyList<PendingReviewSummaryDto>>> GetPendingSummaries(CancellationToken token)
    {
        var items = await reviewService.GetPendingReviewSummariesAsync(token);
        return Ok(items);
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
    [HttpPut("{caseId}/draft")]
    public async Task<ActionResult<ReviewOperationResponse>> SaveDraft(
        string caseId,
        [FromBody] SaveReviewRequest request,
        CancellationToken token)
    {
        var result = await reviewService.SaveDraftAsync(caseId, request, token);
        return result.Succeeded ? Ok(result) : BadRequest(result);
    }

    /// <summary>送出審核並轉換 TW Core FHIR Bundle。</summary>
    [HttpPost("{caseId}/submit")]
    public async Task<ActionResult<ReviewOperationResponse>> SubmitReview(
        string caseId,
        [FromBody] SaveReviewRequest request,
        CancellationToken token)
    {
        var result = await reviewService.SubmitReviewAsync(caseId, request, token);
        return result.Succeeded ? Ok(result) : BadRequest(result);
    }

    /// <summary>退回異常佇列。</summary>
    [HttpPost("{caseId}/return")]
    public async Task<ActionResult<ReviewOperationResponse>> ReturnToException(
        string caseId,
        [FromBody] ReturnReviewRequest request,
        CancellationToken token)
    {
        var result = await reviewService.ReturnToExceptionAsync(caseId, request, token);
        return result.Succeeded ? Ok(result) : BadRequest(result);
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
