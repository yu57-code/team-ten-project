using System.Globalization;
using System.Text.Json;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

public sealed class AuditService(ImagingAiDbContext db, IConfiguration configuration)
{
    private static readonly HashSet<string> CaseRelatedKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Upload", "AiParse", "Edit", "Review", "FhirWrite"
    };

    public async Task<IReadOnlyList<AuditEntryApiDto>> GetEntriesAsync(
        bool caseRelatedOnly,
        DateTime? since,
        string? actorFilter,
        string? currentUserName,
        string? kindFilter,
        string? caseIdKeyword,
        CancellationToken token)
    {
        var query = db.AuditTrails
            .AsNoTracking()
            .Include(a => a.Actor)
            .Include(a => a.Report)
            .AsQueryable();

        if (since.HasValue)
        {
            query = query.Where(a => a.ActionAt >= since.Value);
        }

        if (!string.IsNullOrWhiteSpace(caseIdKeyword))
        {
            var trimmed = caseIdKeyword.Trim();
            if (long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var rid))
            {
                query = query.Where(a => a.ReportId == rid);
            }
            else
            {
                return [];
            }
        }

        var rawList = await query
            .OrderByDescending(a => a.ActionAt)
            .ThenByDescending(a => a.AuditId)
            .Take(300)
            .ToListAsync(token);

        var mapped = rawList.Select(a =>
        {
            var actorName = !string.IsNullOrWhiteSpace(a.Actor?.Username)
                ? a.Actor.Username
                : "系統";
            var kind = MapAuditKind(a.Action);
            var versionLabel = a.DataVersion.HasValue ? $"v{a.DataVersion.Value}" : "v1";
            var note = BuildAuditNote(a.Action, a.ReportId, a.Report?.ReportType, a.DataVersion);

            return new AuditEntryApiDto(
                Id: a.AuditId.ToString(CultureInfo.InvariantCulture),
                Time: a.ActionAt,
                Actor: actorName,
                Kind: kind,
                ActionCode: a.Action,
                CaseId: a.ReportId?.ToString(CultureInfo.InvariantCulture),
                Version: versionLabel,
                Note: note,
                BeforeJson: a.BeforeJson ?? "{}",
                AfterJson: a.AfterJson ?? "{}");
        });

        if (caseRelatedOnly)
        {
            mapped = mapped.Where(e => CaseRelatedKinds.Contains(e.Kind));
        }

        if (!string.IsNullOrWhiteSpace(actorFilter))
        {
            mapped = actorFilter.ToUpperInvariant() switch
            {
                "ME" when !string.IsNullOrWhiteSpace(currentUserName) =>
                    mapped.Where(e => string.Equals(e.Actor, currentUserName.Trim(), StringComparison.OrdinalIgnoreCase)),
                "USERS" => mapped.Where(e => e.Actor != "系統"),
                "SYSTEM" => mapped.Where(e => e.Actor == "系統"),
                _ => mapped
            };
        }

        if (!string.IsNullOrWhiteSpace(kindFilter))
        {
            mapped = mapped.Where(e => string.Equals(e.Kind, kindFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        return mapped.ToList();
    }

    public async Task<IReadOnlyList<HistoryRecordApiDto>> GetHistoryAsync(string? userName, CancellationToken token)
    {
        var userId = await ResolveActorUserIdAsync(userName, token);

        var audits = await db.AuditTrails
            .AsNoTracking()
            .Include(a => a.Report)
            .Where(a => a.ReportId != null && (userId <= 0 || a.ActorId == userId))
            .OrderByDescending(a => a.ActionAt)
            .ThenByDescending(a => a.AuditId)
            .ToListAsync(token);

        var records = new List<HistoryRecordApiDto>();
        var coveredReportActions = new HashSet<string>(StringComparer.Ordinal);

        foreach (var a in audits)
        {
            if (a.ReportId is not { } reportId) continue;
            var action = MapHistoryAction(a.Action);
            if (action is null) continue;

            var caseIdStr = reportId.ToString(CultureInfo.InvariantCulture);
            coveredReportActions.Add($"{reportId}:{action}");

            records.Add(new HistoryRecordApiDto(
                Time: a.ActionAt,
                Action: action,
                CaseId: caseIdStr,
                Description: BuildHistoryDescription(a.Action, a.Report?.ReportType, a.AfterJson, a.DataVersion),
                CaseState: MapHistoryCaseState(a.Report?.ProcessingStatus)));
        }

        var uploadedReports = await db.ClinicalReports
            .AsNoTracking()
            .Where(r => !r.IsDeleted && (userId <= 0 || r.UploadedBy == userId))
            .OrderByDescending(r => r.UploadedAt)
            .ToListAsync(token);

        foreach (var r in uploadedReports)
        {
            if (coveredReportActions.Contains($"{r.ReportId}:Upload")) continue;
            var typeLabel = string.IsNullOrWhiteSpace(r.ReportType) ? "醫療檢查報告" : r.ReportType;
            records.Add(new HistoryRecordApiDto(
                Time: r.UploadedAt,
                Action: "Upload",
                CaseId: r.ReportId.ToString(CultureInfo.InvariantCulture),
                Description: $"上傳病例（{typeLabel}）",
                CaseState: MapHistoryCaseState(r.ProcessingStatus)));
        }

        var reviews = await db.ReviewRecords
            .AsNoTracking()
            .Include(rr => rr.Report)
            .Where(rr => userId <= 0 || rr.ReviewerId == userId)
            .OrderByDescending(rr => rr.ReviewedAt)
            .ToListAsync(token);

        foreach (var rr in reviews)
        {
            var action = rr.ReviewStatus switch
            {
                "APPROVED" => "Review",
                "DRAFT_SAVED" => "Edit",
                "RETURNED_TO_EXCEPTION" or "MRN_CORRECTION_SAVED" => "Exception",
                _ => null
            };
            if (action is null || coveredReportActions.Contains($"{rr.ReportId}:{action}")) continue;

            var typeLabel = string.IsNullOrWhiteSpace(rr.Report?.ReportType) ? "檢查報告" : rr.Report.ReportType;
            var desc = rr.ReviewStatus switch
            {
                "APPROVED" => $"完成人工覆核並轉換 TW Core FHIR（{typeLabel}）",
                "DRAFT_SAVED" => $"暫存審核欄位修正（版本 v{rr.DataVersion}）",
                "MRN_CORRECTION_SAVED" => $"儲存異常佇列病歷號修正（版本 v{rr.DataVersion}）",
                _ => $"退回異常佇列：{rr.ReviewComment}"
            };

            records.Add(new HistoryRecordApiDto(
                Time: rr.ReviewedAt ?? DateTime.Now,
                Action: action,
                CaseId: rr.ReportId.ToString(CultureInfo.InvariantCulture),
                Description: desc,
                CaseState: MapHistoryCaseState(rr.Report?.ProcessingStatus)));
        }

        return records
            .OrderByDescending(r => r.Time)
            .ToList();
    }

    public async Task<HistoryStatsApiDto> GetHistoryStatsAsync(string? userName, string? range, CancellationToken token)
    {
        var today = DateTime.Today;
        var since = range?.Trim() switch
        {
            "ThisMonth" => new DateTime(today.Year, today.Month, 1),
            "Last90Days" => today.AddDays(-90),
            _ => today.AddDays(-(((int)today.DayOfWeek + 6) % 7))
        };

        var allRecords = await GetHistoryAsync(userName, token);
        var filtered = allRecords.Where(r => r.Time >= since).ToList();

        return new HistoryStatsApiDto(
            Uploads: filtered.Count(r => r.Action == "Upload"),
            Reviews: filtered.Count(r => r.Action == "Review"),
            Exceptions: filtered.Count(r => r.Action is "Exception" or "Unresolvable"),
            Edits: filtered.Count(r => r.Action == "Edit"));
    }

    private async Task<long> ResolveActorUserIdAsync(string? userName, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(userName))
        {
            var trimmed = userName.Trim();
            var matchedId = await db.UserAccounts
                .AsNoTracking()
                .Where(u => u.IsActive && u.Username == trimmed)
                .Select(u => u.UserId)
                .FirstOrDefaultAsync(token);
            if (matchedId > 0) return matchedId;
        }

        var configuredId = configuration.GetValue<long>("MrnReview:ReviewerId");
        return configuredId > 0 ? configuredId : 1;
    }

    /// <summary>僅對應臨床作業產出動作；資安機密檢視（VIEW_UNREDACTED_ORIGINAL）等純稽核動作不納入個人處理紀錄。</summary>
    private static string? MapHistoryAction(string? auditAction) => auditAction?.ToUpperInvariant() switch
    {
        "REPORT_UPLOADED" or "UPLOAD_REPORT" => "Upload",
        "REVIEW_APPROVED_FHIR_GENERATED" or "REVIEW_APPROVED" => "Review",
        "REVIEW_DRAFT_SAVED" or "FIELD_EDITED" => "Edit",
        "REVIEW_RETURNED_TO_EXCEPTION"
            or "MRN_CORRECTION_SAVED"
            or "MRN_CORRECTED"
            or "MRN_REVALIDATED"
            or "MRN_REVALIDATION_PASSED"
            or "MRN_RESUMED"
            or "EXCEPTION_RESOLVED" => "Exception",
        "EXCEPTION_UNRESOLVABLE" or "MRN_UNRESOLVABLE" => "Unresolvable",
        _ => null
    };

    private static string MapHistoryCaseState(string? processingStatus) => processingStatus switch
    {
        "COMPLETED" => "WrittenToFhir",
        "PENDING_REVIEW" => "PendingReview",
        "EXCEPTION" or "MRN_REVIEW_REQUIRED" or "DEID_FAILED" or "FIELD_EXTRACTION_FAILED" => "ExceptionInProgress",
        "DUPLICATE" => "Duplicate",
        "CLOSED" => "Closed",
        _ => "Processing"
    };

    private static string BuildHistoryDescription(string action, string? reportType, string? afterJson, int? version)
    {
        var typeText = string.IsNullOrWhiteSpace(reportType) ? "檢查報告" : reportType;
        return action.ToUpperInvariant() switch
        {
            "REPORT_UPLOADED" or "UPLOAD_REPORT" => $"上傳病例（{typeText}）",
            "REVIEW_APPROVED_FHIR_GENERATED" or "REVIEW_APPROVED" => $"送出覆核並寫入 TW Core FHIR Bundle（{typeText}）",
            "REVIEW_DRAFT_SAVED" => $"儲存覆核欄位修正草稿（版本 v{version ?? 1}）",
            "REVIEW_RETURNED_TO_EXCEPTION" => ExtractJsonText(afterJson, "Reason", "退回異常佇列處理"),
            "MRN_CORRECTION_SAVED" => $"保存異常佇列病歷號修正（版本 v{version ?? 1}，{typeText}）",
            "MRN_CORRECTED" or "MRN_REVALIDATED" or "MRN_REVALIDATION_PASSED" or "MRN_RESUMED" or "EXCEPTION_RESOLVED"
                => $"完成異常佇列重新驗證與恢復處理（{typeText}）",
            "EXCEPTION_UNRESOLVABLE" or "MRN_UNRESOLVABLE" => $"標記異常案件為無法處理（{typeText}）",
            _ => $"{action}（{typeText}）"
        };
    }

    private static string MapAuditKind(string? action) => action?.ToUpperInvariant() switch
    {
        "REPORT_UPLOADED" or "UPLOAD_REPORT" => "Upload",
        "OCR_PARSED" or "AI_PARSED" or "DEID_COMPLETED" => "AiParse",
        "REVIEW_APPROVED_FHIR_GENERATED" => "FhirWrite",
        "REVIEW_APPROVED" => "Review",
        "REVIEW_DRAFT_SAVED"
            or "FIELD_EDITED"
            or "REVIEW_RETURNED_TO_EXCEPTION"
            or "MRN_CORRECTION_SAVED"
            or "MRN_CORRECTED"
            or "MRN_REVALIDATED"
            or "MRN_REVALIDATION_PASSED"
            or "MRN_RESUMED"
            or "EXCEPTION_RESOLVED"
            or "EXCEPTION_UNRESOLVABLE"
            or "MRN_UNRESOLVABLE" => "Edit",
        "ROLE_CHANGED" => "RoleChange",
        "USER_LOGIN" or "VIEW_UNREDACTED_ORIGINAL" => "Login",
        "SETTINGS_CHANGED" => "SettingsChange",
        _ => "Maintenance"
    };

    private static string BuildAuditNote(string action, long? reportId, string? reportType, int? version)
    {
        var caseLabel = reportId.HasValue ? $"病例 #{reportId}" : "系統操作";
        return action.ToUpperInvariant() switch
        {
            "REVIEW_APPROVED_FHIR_GENERATED" => $"{caseLabel} 覆核通過並產生 FHIR Bundle（v{version ?? 1}）",
            "REVIEW_DRAFT_SAVED" => $"{caseLabel} 儲存人工覆核草稿（v{version ?? 1}）",
            "REVIEW_RETURNED_TO_EXCEPTION" => $"{caseLabel} 退回異常佇列",
            "VIEW_UNREDACTED_ORIGINAL" => $"{caseLabel} 機密檢視未去識別化原檔",
            "MRN_CORRECTION_SAVED" => $"{caseLabel} 異常佇列保存病歷號人工修正（v{version ?? 1}）",
            "MRN_CORRECTED" or "MRN_REVALIDATED" or "MRN_REVALIDATION_PASSED" or "MRN_RESUMED" or "EXCEPTION_RESOLVED"
                => $"{caseLabel} 異常佇列重新驗證通過並恢復處理",
            "EXCEPTION_UNRESOLVABLE" or "MRN_UNRESOLVABLE" => $"{caseLabel} 標記異常案件無法處理",
            _ => $"{caseLabel}：{action}{(string.IsNullOrWhiteSpace(reportType) ? "" : $"（{reportType}）")}"
        };
    }

    private static string ExtractJsonText(string? json, string propertyName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(json)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var val = prop.GetString();
                if (!string.IsNullOrWhiteSpace(val)) return $"退回異常佇列：{val}";
            }
        }
        catch
        {
            // ignore malformed json
        }
        return fallback;
    }
}