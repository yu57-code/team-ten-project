using System.Globalization;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

public sealed class DashboardService(ImagingAiDbContext db, ReviewService reviewService, ReviewerAiProgress aiProgress,
    IServiceProvider services)
{
    internal const int ReviewerPageSize = 50;
    internal sealed record ReviewerCaseRow(long ReportId, DateTime UploadedAt, string ProcessingStatus,
        string ReportType, string? Mask, bool HasUnresolvableMrn, bool HasPendingException, long? ActionableMrnId);

    internal async Task<DashboardStatsDto> GetReviewerStatsAsync(ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, CancellationToken token)
    {
        var reports = scope.Reports(db.ClinicalReports.AsNoTracking(), actor);
        var statuses = await reports.GroupBy(r => r.ProcessingStatus)
            .Select(group => new { Status = group.Key, Count = group.Count() }).ToListAsync(token);
        var events = scope.Dependents(db.ClinicalReports, db.ExceptionQueues.AsNoTracking(),
            row => row.ReportId, actor)
            .Where(row => row.Status != "RESOLVED" && row.Status != "UNRESOLVABLE" && row.Status != "CLOSED");
        var counts = await events.GroupBy(row => row.ExceptionCategory.ToUpper())
            .Select(group => new { Category = group.Key, Count = group.Count(),
                Assigned = group.Count(row => row.AssignedUserId == actor.UserId) }).ToListAsync(token);
        var today = DateTime.Today;
        var tomorrow = today.AddDays(1);
        var writtenToday = await scope.Dependents(db.ClinicalReports, db.StructuredOutputs.AsNoTracking(),
            row => row.ReportId, actor)
            .Where(row => row.CreatedAt >= today && row.CreatedAt < tomorrow &&
                row.FhirJson != null && row.FhirJson != "")
            .Select(row => row.ReportId).Distinct().CountAsync(token);
        var pending = (await reviewService.GetReviewerPendingIdsAsync(scope, actor, token)).Length;
        var processing = statuses.Where(row => ProcessingStatuses.Contains(row.Status)).Sum(row => row.Count);
        var cloud = statuses.Where(row => row.Status is "AI_PARSING" or "VALIDATING").Sum(row => row.Count);
        return new(pending, counts.Sum(row => row.Count),
            counts.Count(row => !string.IsNullOrWhiteSpace(row.Category)), counts.Sum(row => row.Assigned),
            processing, processing - cloud, cloud, writtenToday);
    }

    internal async Task<ReviewerDashboardPageDto> GetReviewerCasesAsync(ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, string? search, string? filter, (DateTime At, long Id)? cursor,
        long? caseId, CancellationToken token)
    {
        var reports = scope.Reports(db.ClinicalReports.AsNoTracking(), actor);
        if (filter == "PendingReview")
        {
            var verified = await reviewService.GetReviewerPendingIdsAsync(scope, actor, token);
            reports = reports.Where(report => verified.Contains(report.ReportId));
        }
        var rows = await BuildReviewerCases(reports, search, filter, cursor, caseId).ToListAsync(token);
        var items = rows.Take(ReviewerPageSize).Select(r =>
        {
            var (status, label, index, state) = MapPipelineProgress(r.ProcessingStatus);
            if (r.HasUnresolvableMrn && !r.HasPendingException)
                (status, label) = ("Unresolvable", "無法處理");
            return new CaseOverviewItemDto(r.ReportId.ToString(CultureInfo.InvariantCulture),
                r.Mask ?? "未綁定病歷號", string.IsNullOrWhiteSpace(r.ReportType) ? "待分類檢查報告" : r.ReportType,
                r.UploadedAt, status, label, index, state, [],
                ExceptionId: r.ActionableMrnId?.ToString(CultureInfo.InvariantCulture),
                ExceptionViewOnly: r.HasUnresolvableMrn && r.HasPendingException && r.ActionableMrnId is null);
        }).ToArray();
        string? next = rows.Count > ReviewerPageSize
            ? FormattableString.Invariant($"{rows[ReviewerPageSize - 1].UploadedAt.Ticks}:{rows[ReviewerPageSize - 1].ReportId}")
            : null;
        if (caseId is long id && items.Length == 1)
        {
            var reportStatus = rows[0].ProcessingStatus;
            var progress = await aiProgress.ReadAsync(id, actor.UserId, reportStatus, token);
            var fhir = reportStatus == "COMPLETED"
                ? (await services.GetRequiredService<ReviewerStructuredOutputService>().DetailAsync(actor, id, token))?.Fhir
                : null;
            var (fhirState, fhirNote) = MapFhirProgress(reportStatus, fhir);
            progress.Notes[6] = fhirNote;
            progress.States[6] = fhirState;
            items[0] = items[0] with { StageNotes = progress.Notes, StageStates = progress.States };
        }
        return new(items, next);
    }

    internal static (string State, string Note) MapFhirProgress(string status, ReviewerFhirState? fhir)
    {
        if (status != "COMPLETED")
            return ("Todo", "等待人工覆核完成");
        if (fhir is not { SavedLocally: true })
            return ("Failed", "FHIR 成果無法確認");
        if (!fhir.BasicBundleFormatValid)
            return ("Failed", "FHIR 成果無法確認・Bundle 基本格式驗證未通過");

        // The current structured-output contract only verifies local persistence and Bundle shape.
        var server = fhir.ExternalSynchronization == "unconfirmed" ? "Server 尚未寫入" : "Server 寫入未確認";
        return ("Partial", $"FHIR JSON 轉換完成・已保存至本機・Bundle 基本格式驗證通過・TW Core 驗證未確認・{server}");
    }

    internal static IQueryable<ReviewerCaseRow> BuildReviewerCases(IQueryable<ClinicalReport> reports,
        string? search, string? filter, (DateTime At, long Id)? cursor, long? caseId)
    {
        var query = caseId is long id ? reports.Where(r => r.ReportId == id) : reports;
        if (cursor is { } before)
        {
            var at = before.At;
            var reportId = before.Id;
            query = query.Where(r => r.UploadedAt < at || (r.UploadedAt == at && r.ReportId < reportId));
        }

        var states = new[] { "EXCEPTION", "FAILED", "MRN_REVIEW_REQUIRED", "DEID_FAILED", "FIELD_EXTRACTION_FAILED", "FIELD_STORAGE_FAILED" };
        var done = new[] { "COMPLETED", "DUPLICATE", "CLOSED" };
        query = filter switch
        {
            "PendingReview" => query.Where(r => r.ProcessingStatus == "PENDING_REVIEW"),
            "Exception" => query.Where(r => states.Contains(r.ProcessingStatus.ToUpper())),
            "Completed" => query.Where(r => done.Contains(r.ProcessingStatus.ToUpper())),
            "Processing" => query.Where(r => !states.Contains(r.ProcessingStatus.ToUpper()) &&
                !done.Contains(r.ProcessingStatus.ToUpper()) && r.ProcessingStatus.ToUpper() != "PENDING_REVIEW"),
            _ => query
        };
        var projection = query.Select(r => new { r.ReportId, r.UploadedAt, r.ProcessingStatus, r.ReportType,
            Mrn = r.Patient == null || r.Patient.Mrn == null ? null : r.Patient.Mrn.Trim(),
            HasUnresolvableMrn = r.ProcessingStatus == "MRN_REVIEW_REQUIRED" && r.ExceptionQueues.Any(e =>
                e.ExceptionCategory == "MRN_MISMATCH" && e.Status == "UNRESOLVABLE"),
            HasPendingException = r.ExceptionQueues.Any(e =>
                e.Status != "RESOLVED" && e.Status != "UNRESOLVABLE" && e.Status != "CLOSED"),
            ActionableMrnId = r.ProcessingStatus == "MRN_REVIEW_REQUIRED" && r.ExceptionQueues.Any(e =>
                e.ExceptionCategory == "MRN_MISMATCH" && e.Status == "UNRESOLVABLE")
                ? r.ExceptionQueues.Where(e => e.ExceptionCategory == "MRN_MISMATCH" &&
                    (e.Status == "OPEN" || e.Status == "FIXED_PENDING_REVALIDATION"))
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.ExceptionId)
                    .Select(e => (long?)e.ExceptionId).FirstOrDefault()
                : null })
            .Select(r => new { r.ReportId, r.UploadedAt, r.ProcessingStatus, r.ReportType,
                r.HasUnresolvableMrn, r.HasPendingException, r.ActionableMrnId,
                Mask = r.Mrn == null || r.Mrn == "" ? null :
                    r.Mrn.Length <= 5 ? "•".PadLeft(r.Mrn.Length, '•') :
                    r.Mrn.Substring(0, 3) + "•".PadLeft(r.Mrn.Length - 5, '•') +
                    r.Mrn.Substring(r.Mrn.Length - 2, 2) });
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            projection = projection.Where(r => r.ReportId.ToString().Contains(term) ||
                (r.Mask != null && r.Mask!.ToLower().Contains(term)));
        }
        return projection.OrderByDescending(r => r.UploadedAt).ThenByDescending(r => r.ReportId)
            .Take(ReviewerPageSize + 1)
            .Select(r => new ReviewerCaseRow(r.ReportId, r.UploadedAt, r.ProcessingStatus, r.ReportType, r.Mask,
                r.HasUnresolvableMrn, r.HasPendingException, r.ActionableMrnId));
    }

    private static readonly HashSet<string> ProcessingStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "UPLOADED", "OCR_PROCESSING", "OCR_COMPLETED", "FIELD_EXTRACTION_COMPLETED", "MRN_REVALIDATED",
        "DEIDENTIFYING", "DEID_PROCESSING", "MRN_DEID_PROCESSING", "AI_QUEUED", "AI_PARSING", "VALIDATING", "PROCESSING"
    };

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

        var processingReports = reports.Where(r => ProcessingStatuses.Contains(r.ProcessingStatus ?? "")).ToList();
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

    internal static (string Status, string Label, int StageIndex, string StageState) MapPipelineProgress(string? rawStatus)
    {
        return (rawStatus ?? string.Empty).ToUpperInvariant() switch
        {
            "COMPLETED" => ("Completed", "已完成", 7, "Done"),
            "PENDING_REVIEW" => ("PendingReview", "待覆核", 5, "Waiting"),
            "MRN_REVIEW_REQUIRED" => ("Exception", "病歷號待確認", 1, "Failed"),
            "FAILED" => ("Exception", "地端 OCR 異常", 1, "Failed"),
            "DEID_FAILED" => ("Exception", "去識別化異常", 1, "Failed"),
            "FIELD_EXTRACTION_FAILED" => ("Exception", "地端欄位擷取異常", 1, "Failed"),
            "FIELD_STORAGE_FAILED" => ("Exception", "地端欄位保存異常", 1, "Failed"),
            "EXCEPTION" => ("Exception", "異常處理中", 5, "Failed"),
            "DUPLICATE" => ("Duplicate", "重複病例", 1, "Failed"),
            "CLOSED" => ("Closed", "已結案", 7, "Done"),
            "UPLOADED" => ("Processing", "已上傳，等待處理", 1, "Todo"),
            "OCR_PROCESSING" => ("Processing", "地端 OCR 處理中", 1, "Running"),
            "OCR_COMPLETED" => ("Processing", "OCR 完成，等待欄位擷取", 1, "Todo"),
            "FIELD_EXTRACTION_COMPLETED" or "MRN_REVALIDATED" => ("Processing", "等待地端去識別化", 1, "Todo"),
            "DEIDENTIFYING" or "DEID_PROCESSING" or "MRN_DEID_PROCESSING" => ("Processing", "地端去識別化中", 1, "Running"),
            "AI_QUEUED" => ("Processing", "雲端授權及發布驗證中", 2, "Running"),
            "AI_PARSING" => ("Processing", "GPT 解析中", 3, "Running"),
            "VALIDATING" => ("Processing", "結構化資料驗證中", 4, "Running"),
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
