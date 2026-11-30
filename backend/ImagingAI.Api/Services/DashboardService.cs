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
            "UPLOADED", "OCR_PROCESSING", "DEIDENTIFYING", "AI_PARSING", "VALIDATING", "PROCESSING"
        };
        var processingReports = reports.Where(r => processingStatuses.Contains(r.ProcessingStatus ?? "")).ToList();
        var processingLocal = processingReports.Count(r => r.ProcessingStatus is "UPLOADED" or "OCR_PROCESSING" or "DEIDENTIFYING");
        var processingCloud = processingReports.Count - processingLocal;

        var openExCount = openExceptions.Count > 0
            ? openExceptions.Count
            : reports.Count(r => r.ProcessingStatus is "EXCEPTION" or "MRN_REVIEW_REQUIRED" or "DEID_FAILED" or "FIELD_EXTRACTION_FAILED");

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

    public async Task<IReadOnlyList<CaseOverviewItemDto>> GetCasesAsync(CancellationToken token)
    {
        var reports = await db.ClinicalReports
            .AsNoTracking()
            .Include(r => r.Patient)
            .Include(r => r.ProcessingLogs)
            .Where(r => !r.IsDeleted)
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

            result.Add(new CaseOverviewItemDto(
                CaseId: r.ReportId.ToString(CultureInfo.InvariantCulture),
                MaskedMrn: MaskMrn(r.Patient?.Mrn),
                ReportType: string.IsNullOrWhiteSpace(r.ReportType) ? "待分類檢查報告" : r.ReportType,
                UploadedAt: r.UploadedAt,
                Status: status,
                StatusLabel: statusLabel,
                StageIndex: stageIndex,
                StageState: stageState,
                StageNotes: notes));
        }

        return result;
    }

    private static (string Status, string Label, int StageIndex, string StageState) MapPipelineProgress(string? rawStatus)
    {
        return (rawStatus ?? string.Empty).ToUpperInvariant() switch
        {
            "COMPLETED" => ("Completed", "已完成", 8, "Done"),
            "PENDING_REVIEW" => ("PendingReview", "待覆核", 5, "Active"),
            "MRN_REVIEW_REQUIRED" => ("Exception", "病歷號待確認", 2, "Failed"),
            "DEID_FAILED" => ("Exception", "去識別化異常", 2, "Failed"),
            "FIELD_EXTRACTION_FAILED" => ("Exception", "AI 解析異常", 4, "Failed"),
            "EXCEPTION" => ("Exception", "異常處理中", 5, "Failed"),
            "DUPLICATE" => ("Duplicate", "重複病例", 1, "Failed"),
            "CLOSED" => ("Closed", "已結案", 8, "Done"),
            "AI_PARSING" or "VALIDATING" => ("Processing", "雲端 AI 解析中", 4, "Active"),
            "DEIDENTIFYING" => ("Processing", "地端去識別化中", 2, "Active"),
            _ => ("Processing", "地端 OCR 處理中", 1, "Active")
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