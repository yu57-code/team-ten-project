using System.Globalization;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

public sealed class DashboardService(ImagingAiDbContext db)
{
    public async Task<DashboardStatsDto> GetDashboardStatsAsync(string? currentUserName, CancellationToken token)
    {
        var todayStart = DateTime.Today;

        var reports = await db.ClinicalReports
            .AsNoTracking()
            .Where(r => !r.IsDeleted)
            .Select(r => new { r.ReportId, r.ProcessingStatus })
            .ToListAsync(token);

        var openExceptions = await db.ExceptionQueues
            .AsNoTracking()
            .Include(e => e.AssignedUser)
            .Where(e => e.Status != "RESOLVED" && e.Status != "UNRESOLVABLE" && e.Status != "CLOSED")
            .Select(e => new
            {
                e.ExceptionCategory,
                AssigneeName = e.AssignedUser != null ? e.AssignedUser.Username : null
            })
            .ToListAsync(token);

        var writtenToday = await db.StructuredOutputs
            .AsNoTracking()
            .Where(o => o.FhirJson != null && o.FhirJson != "" && o.CreatedAt >= todayStart)
            .Select(o => o.ReportId)
            .Distinct()
            .CountAsync(token);

        var pendingReviewCount = reports.Count(r => r.ProcessingStatus == "PENDING_REVIEW");

        var processingStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "UPLOADED", "OCR_PROCESSING", "OCR_COMPLETED", "FIELD_EXTRACTION_COMPLETED", "MRN_REVALIDATED",
            "DEIDENTIFYING", "DEID_PROCESSING", "MRN_DEID_PROCESSING", "AI_PARSING", "VALIDATING", "PROCESSING"
        };
        var processingReports = reports.Where(r => processingStatuses.Contains(r.ProcessingStatus ?? "")).ToList();
        var processingCloud = processingReports.Count(r => r.ProcessingStatus is "AI_PARSING" or "VALIDATING");
        var processingLocal = processingReports.Count - processingCloud;

        var openExCount = openExceptions.Count > 0
            ? openExceptions.Count
            : reports.Count(r => r.ProcessingStatus is "EXCEPTION" or "FAILED" or "MRN_REVIEW_REQUIRED" or "DEID_FAILED" or "FIELD_EXTRACTION_FAILED");

        var categoryCount = openExceptions
            .Select(e => e.ExceptionCategory)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var assignedToMe = string.IsNullOrWhiteSpace(currentUserName)
            ? 0
            : openExceptions.Count(e => string.Equals(e.AssigneeName, currentUserName.Trim(), StringComparison.OrdinalIgnoreCase));

        return new DashboardStatsDto(
            PendingReview: pendingReviewCount,
            OpenExceptions: openExCount,
            ExceptionCategoryCount: categoryCount,
            ExceptionsAssignedToMe: assignedToMe,
            Processing: processingReports.Count,
            ProcessingLocal: processingLocal,
            ProcessingCloud: processingCloud,
            WrittenToFhirToday: writtenToday);
    }

    public async Task<IReadOnlyList<CaseOverviewItemDto>> GetCasesAsync(CancellationToken token, long? caseId = null)
    {
        var query = db.ClinicalReports
            .AsNoTracking()
            .Include(r => r.Patient)
            .Include(r => r.ProcessingLogs)
            .Where(r => !r.IsDeleted);
        if (caseId is long reportId)
            query = query.Where(r => r.ReportId == reportId);

        var reports = await query
            .OrderByDescending(r => r.UploadedAt)
            .ThenByDescending(r => r.ReportId)
            .ToListAsync(token);

        var result = new List<CaseOverviewItemDto>(reports.Count);
        foreach (var r in reports)
        {
            var (status, statusLabel, stageIndex, stageState) = MapPipelineProgress(r.ProcessingStatus);
            var notes = new Dictionary<int, string>();

            var latestErrorLog = r.ProcessingLogs
                .Where(l => !string.IsNullOrWhiteSpace(l.ErrorMessage))
                .OrderByDescending(l => l.StartedAt)
                .FirstOrDefault();

            if (latestErrorLog is not null && stageState == "Failed")
            {
                notes[stageIndex] = latestErrorLog.ErrorMessage!;
            }

            var issue = caseId.HasValue && status == "Exception"
                ? await db.ExceptionQueues.AsNoTracking()
                    .Where(e => e.ReportId == r.ReportId && e.Status != "RESOLVED" &&
                        e.Status != "UNRESOLVABLE" && e.Status != "CLOSED")
                    .OrderByDescending(e => e.CreatedAt)
                    .ThenByDescending(e => e.ExceptionId)
                    .Select(e => new { e.ExceptionId, e.ExceptionCategory })
                    .FirstOrDefaultAsync(token)
                : null;

            result.Add(new CaseOverviewItemDto(
                CaseId: r.ReportId.ToString(CultureInfo.InvariantCulture),
                MaskedMrn: MaskMrn(r.Patient?.Mrn),
                ReportType: string.IsNullOrWhiteSpace(r.ReportType) ? "待分類檢查報告" : r.ReportType,
                UploadedAt: r.UploadedAt,
                Status: status,
                StatusLabel: statusLabel,
                StageIndex: stageIndex,
                StageState: stageState,
                StageNotes: notes,
                ExceptionId: issue?.ExceptionId.ToString(CultureInfo.InvariantCulture),
                ExceptionReason: issue is null ? null : ExceptionService.SafeDescription(issue.ExceptionCategory)));
        }

        return result;
    }

    private static (string Status, string Label, int StageIndex, string StageState) MapPipelineProgress(string? rawStatus)
    {
        return (rawStatus ?? string.Empty).ToUpperInvariant() switch
        {
            "COMPLETED" => ("Completed", "已完成", 7, "Done"),
            "PENDING_REVIEW" => ("PendingReview", "待覆核", 5, "Waiting"),
            "MRN_REVIEW_REQUIRED" => ("Exception", "病歷號待確認", 1, "Failed"),
            "FAILED" => ("Exception", "地端 OCR 異常", 1, "Failed"),
            "DEID_FAILED" => ("Exception", "去識別化異常", 1, "Failed"),
            "FIELD_EXTRACTION_FAILED" => ("Exception", "地端欄位擷取異常", 1, "Failed"),
            "EXCEPTION" => ("Exception", "異常處理中", 5, "Failed"),
            "DUPLICATE" => ("Duplicate", "重複病例", 1, "Failed"),
            "CLOSED" => ("Closed", "已結案", 7, "Done"),
            "UPLOADED" => ("Processing", "已上傳，等待處理", 1, "Todo"),
            "OCR_PROCESSING" => ("Processing", "地端 OCR 處理中", 1, "Running"),
            "OCR_COMPLETED" => ("Processing", "OCR 完成，等待欄位擷取", 1, "Todo"),
            "FIELD_EXTRACTION_COMPLETED" or "MRN_REVALIDATED" => ("Processing", "等待地端去識別化", 1, "Todo"),
            "DEIDENTIFYING" or "DEID_PROCESSING" or "MRN_DEID_PROCESSING" => ("Processing", "地端去識別化中", 1, "Running"),
            "AI_PARSING" => ("Processing", "雲端 AI 解析（尚未接入）", 3, "Todo"),
            "VALIDATING" => ("Processing", "結構化資料驗證（自動前檢未啟用）", 4, "Todo"),
            "PROCESSING" => ("Processing", "處理中，階段未確認", 0, "Todo"),
            _ => ("Processing", "處理階段未確認", 0, "Todo")
        };
    }

    private static string MaskMrn(string? mrn)
    {
        if (string.IsNullOrWhiteSpace(mrn)) return "未綁定病歷號";
        var trimmed = mrn.Trim();
        if (trimmed.Length <= 4) return new string('•', trimmed.Length);
        return $"{trimmed[..3]}{new string('•', trimmed.Length - 4)}{trimmed[^1]}";
    }
}
