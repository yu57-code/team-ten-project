using System.Globalization;
using System.Text.RegularExpressions;
using ImagingAI.Api.Data;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Text.Json;

namespace ImagingAI.Api.Services;

public sealed class ExceptionService(ImagingAiDbContext database)
{
    internal static IQueryable<ExceptionQueue> ReviewerEvents(ReviewerCaseScope scope,
        IQueryable<ClinicalReport> reports, IQueryable<ExceptionQueue> events,
        MedicalReviewerAuthorization.Actor actor, bool openOnly)
    {
        var owned = scope.Dependents(reports, events, row => row.ReportId, actor);
        return openOnly
            ? owned.Where(row => row.Status != "RESOLVED" && row.Status != "UNRESOLVABLE" && row.Status != "CLOSED")
            : owned;
    }

    internal async Task<IReadOnlyList<ExceptionItem>> GetReviewerItemsAsync(ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, long? exceptionId, CancellationToken token)
    {
        var query = ReviewerEvents(scope, database.ClinicalReports.AsNoTracking(),
            database.ExceptionQueues.AsNoTracking(), actor, openOnly: exceptionId is null);
        if (exceptionId is long id) query = query.Where(row => row.ExceptionId == id);
        var ownerId = actor.UserId;
        var rows = await query.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.ExceptionId)
            .Select(row => new
            {
                row.ExceptionId, row.ReportId, row.ExceptionCategory, row.CreatedAt, row.Status,
                ReturnReason = exceptionId.HasValue && row.ExceptionCategory == "REVIEW_RETURNED"
                    ? row.Description : null,
                IsAssigned = row.AssignedUserId != null,
                AssignedToMe = row.AssignedUserId == ownerId,
                ProcessingStatus = row.Report.ProcessingStatus
            }).ToListAsync(token);
        string? version = null;
        if (exceptionId.HasValue && rows.Count == 1)
        {
            var row = rows[0];
            if (CanClose(row.Status, row.ProcessingStatus))
                version = await database.Database.SqlQuery<string>($"""
                    SELECT concat(e.exception_id, ':', e.xmin::text, ':', r.xmin::text) AS "Value"
                    FROM system.exception_queue e JOIN clinical.clinical_report r ON r.report_id=e.report_id
                    WHERE e.exception_id={row.ExceptionId} AND r.uploaded_by={ownerId} AND NOT r.is_deleted
                      AND e.status={row.Status} AND r.processing_status={row.ProcessingStatus}
                    """).SingleOrDefaultAsync(token);
        }
        return rows.Select(row =>
        {
            var item = Map(new ExceptionQueue
            {
                ExceptionId = row.ExceptionId, ReportId = row.ReportId,
                ExceptionCategory = ReviewerCode(row.ExceptionCategory), CreatedAt = row.CreatedAt,
                Status = row.Status == "CLOSED" ? "RESOLVED" : row.Status
            }, ReviewerDescription(ReviewerCode(row.ExceptionCategory), exceptionId.HasValue, row.ReturnReason));
            item.Assignee = row.AssignedToMe ? "我" : row.IsAssigned ? "已指派" : "";
            item.ExpectedVersion = version;
            item.CaseProcessingStatus = row.ProcessingStatus is
                "UPLOADED" or "OCR_PROCESSING" or "OCR_COMPLETED" or "FIELD_EXTRACTION_COMPLETED" or
                "FIELD_EXTRACTION_FAILED" or "FIELD_STORAGE_FAILED" or "MRN_REVIEW_REQUIRED" or "MRN_REVALIDATED" or
                "DEIDENTIFYING" or "DEID_PROCESSING" or "MRN_DEID_PROCESSING" or "DEID_FAILED" or "DEID_VERIFICATION_FAILED" or
                "PENDING_REVIEW" or "FAILED" or "EXCEPTION" or "COMPLETED" or "CLOSED" or "DUPLICATE" or
                 "AI_QUEUED" or "AI_PARSING" or "VALIDATING" or "PROCESSING" ? row.ProcessingStatus : null;
            return item;
        }).ToList();
    }

    internal static bool CanClose(string exceptionStatus, string reportStatus) =>
        exceptionStatus is "OPEN" or "PENDING" or "IN_PROGRESS" or "FIXED_PENDING_REVALIDATION" &&
        reportStatus is "MRN_REVIEW_REQUIRED" or "EXCEPTION" or "FAILED" or "DEID_FAILED" or
            "DEID_VERIFICATION_FAILED" or "FIELD_EXTRACTION_FAILED" or "FIELD_STORAGE_FAILED";

    internal async Task CloseReviewerAsync(long id, MedicalReviewerAuthorization.Actor actor,
        MarkUnresolvableRequest request, Func<Task> requireSession, CancellationToken token)
    {
        var note = request.Note?.Trim();
        if (note is null or { Length: 0 or > 2000 } || note.Any(char.IsControl) ||
            request.ExpectedVersion is not { Length: > 0 and <= 45 } version ||
            !Regex.IsMatch(version, @"\A[0-9]+:[0-9]+:[0-9]+\z"))
            throw new MrnWorkflowException(400, "INVALID_REQUEST");

        await database.Database.OpenConnectionAsync(token);
        var connection = (NpgsqlConnection)database.Database.GetDbConnection();
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        await using (var limits = new NpgsqlCommand("SET LOCAL lock_timeout='5s'", connection, tx))
            await limits.ExecuteNonQueryAsync(token);
        await using var lookup = new NpgsqlCommand("""
            SELECT r.report_id FROM system.exception_queue e
            JOIN clinical.clinical_report r ON r.report_id=e.report_id
            WHERE e.exception_id=@id AND r.uploaded_by=@actor AND NOT r.is_deleted
            """, connection, tx);
        lookup.Parameters.AddWithValue("id", id);
        lookup.Parameters.AddWithValue("actor", actor.UserId);
        if (await lookup.ExecuteScalarAsync(token) is not long report)
            throw new MrnWorkflowException(404, "NOT_AVAILABLE");

        string reportStatus, reportRevision;
        await using (var claim = new NpgsqlCommand("""
            SELECT processing_status, xmin::text FROM clinical.clinical_report
            WHERE report_id=@report AND uploaded_by=@actor AND NOT is_deleted FOR UPDATE
            """, connection, tx))
        {
            claim.Parameters.AddWithValue("report", report);
            claim.Parameters.AddWithValue("actor", actor.UserId);
            await using var row = await claim.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) throw new MrnWorkflowException(404, "NOT_AVAILABLE");
            reportStatus = row.GetString(0);
            reportRevision = row.GetString(1);
        }
        string state, revision;
        await using (var claim = new NpgsqlCommand("""
            SELECT status, xmin::text FROM system.exception_queue
            WHERE exception_id=@id AND report_id=@report FOR UPDATE
            """, connection, tx))
        {
            claim.Parameters.AddWithValue("id", id);
            claim.Parameters.AddWithValue("report", report);
            await using var row = await claim.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) throw new MrnWorkflowException(404, "NOT_AVAILABLE");
            state = row.GetString(0);
            revision = row.GetString(1);
        }
        await requireSession();
        if (!CanClose(state, reportStatus) || version != FormattableString.Invariant($"{id}:{revision}:{reportRevision}"))
            throw new MrnWorkflowException(409, "STATE_CONFLICT");
        var audit = JsonSerializer.Serialize(new { exceptionId = id, expectedVersion = version, previousStatus = state });
        var review = JsonSerializer.Serialize(new { exceptionId = id, expectedVersion = version, reason = note });
        await using var save = new NpgsqlCommand("""
            INSERT INTO system.review_record (report_id,reviewer_id,review_status,reviewed_at,review_comment,data_version)
            VALUES (@report,@actor,'EXCEPTION_UNRESOLVABLE',LOCALTIMESTAMP,@review,1);
            INSERT INTO system.audit_trail (report_id,actor_id,action,after_json,data_version)
            VALUES (@report,@actor,'EXCEPTION_UNRESOLVABLE',@audit,1);
            INSERT INTO system.processing_log (report_id,status) VALUES (@report,'EXCEPTION_UNRESOLVABLE');
            UPDATE system.exception_queue SET status='UNRESOLVABLE' WHERE report_id=@report AND exception_id=@id AND status=@previous;
            """, connection, tx);
        save.Parameters.AddWithValue("report", report);
        save.Parameters.AddWithValue("actor", actor.UserId);
        save.Parameters.AddWithValue("id", id);
        save.Parameters.AddWithValue("review", review);
        save.Parameters.AddWithValue("audit", audit);
        save.Parameters.AddWithValue("previous", state);
        if (await save.ExecuteNonQueryAsync(token) != 4) throw new MrnWorkflowException(409, "STATE_CONFLICT");
        await requireSession();
        await tx.CommitAsync(token);
    }

    internal static string ReviewerCode(string code) => code switch
    {
        "REVIEW_RETURNED" or "MRN_MISSING" or "MRN_MISMATCH" or "MRN_AMBIGUOUS" or "MRN_INVALID_FORMAT" or
        "REPORT_TYPE_MISSING" or "REPORT_TYPE_UNKNOWN" or "REPORT_TYPE_AMBIGUOUS" or
        "DEID_VERIFICATION_FAILED" or "OCR_OUTPUT_INVALID" or "OCR_CANDIDATE_CONFLICT" or
        "FIELD_STORAGE_FAILED" or "UPLOAD_MRN_UNAVAILABLE" or "OCR_FAILED" or "OCR_TIMEOUT" or
        "OCR_EXECUTION_FAILED" or "OCR_PATIENT_WRITE_FAILED" or "OCR_PATIENT_LINK_CONFLICT" or
        "CLOUD_UPLOAD_BLOCKED" or "AI_REFUSAL" or "AI_API_ERROR" or "AI_TIMEOUT" or "AI_INCOMPLETE" or
        "AI_INVALID_JSON" or "AI_SOURCE_CONFLICT" or "AI_CANDIDATE_SAVE_FAILED" or "AI_REQUEST_OUTCOME_UNKNOWN" => code,
        _ => "UNKNOWN"
    };

    internal static object Summarize(IReadOnlyList<ExceptionItem> rows) => new
    {
        Total = rows.Count,
        MedicalRecordNumber = rows.Count(e => e.Category == ExceptionCategory.MedicalRecordNumber),
        ReportType = rows.Count(e => e.Category == ExceptionCategory.ReportType),
        PreParse = rows.Count(e => e.Category == ExceptionCategory.PreParse),
        AiResult = rows.Count(e => e.Category == ExceptionCategory.AiResult),
        Fhir = rows.Count(e => e.Category == ExceptionCategory.Fhir)
    };

    public async Task<IReadOnlyList<ExceptionItem>> GetOpenExceptionsAsync(CancellationToken token)
    {
        var rows = await (from exception in database.ExceptionQueues.AsNoTracking()
                          join report in database.ClinicalReports.AsNoTracking()
                              on exception.ReportId equals report.ReportId
                          where exception.Status != "RESOLVED" && exception.Status != "UNRESOLVABLE"
                          orderby exception.CreatedAt descending, exception.ExceptionId descending
                          select new { Exception = exception, report.ProcessingStatus })
            .ToListAsync(token);
        return rows.Select(row =>
        {
            var item = Map(row.Exception);
            item.CaseProcessingStatus = row.ProcessingStatus;
            return item;
        }).ToList();
    }

    public async Task<ExceptionItem?> GetByIdAsync(long id, CancellationToken token)
    {
        var result = await (from exception in database.ExceptionQueues.AsNoTracking()
                            join report in database.ClinicalReports.AsNoTracking()
                                on exception.ReportId equals report.ReportId
                            where exception.ExceptionId == id
                            select new { Exception = exception, report.ProcessingStatus })
            .SingleOrDefaultAsync(token);
        if (result is null) return null;
        var item = Map(result.Exception);
        item.CaseProcessingStatus = result.ProcessingStatus;
        return item;
    }

    public async Task<object> GetSummaryAsync(CancellationToken token)
    {
        var rows = await GetOpenExceptionsAsync(token);
        return Summarize(rows);
    }

    public static ExceptionCategory MapCategory(string code) => code switch
    {
        "MRN_MISSING" or "MRN_MISMATCH" or "MRN_AMBIGUOUS" or "MRN_INVALID_FORMAT"
            => ExceptionCategory.MedicalRecordNumber,
        "REPORT_TYPE_MISSING" or "REPORT_TYPE_UNKNOWN" or "REPORT_TYPE_AMBIGUOUS"
            => ExceptionCategory.ReportType,
        "AI_REFUSAL" or "AI_API_ERROR" or "AI_TIMEOUT" or "AI_INCOMPLETE" or "AI_INVALID_JSON" or
        "AI_SOURCE_CONFLICT" or "AI_CANDIDATE_SAVE_FAILED" or "AI_REQUEST_OUTCOME_UNKNOWN" => ExceptionCategory.AiResult,
        _ => ExceptionCategory.PreParse
    };

    internal static string ReviewerDescription(string code, bool isDetail, string? returnReason) =>
        isDetail && code == "REVIEW_RETURNED" && !string.IsNullOrWhiteSpace(returnReason)
            ? returnReason
            : SafeDescription(code);

    public static ExceptionItem Map(Models.Database.ExceptionQueue row) => Map(row, null);

    private static ExceptionItem Map(Models.Database.ExceptionQueue row, string? description)
    {
        var code = Regex.IsMatch(row.ExceptionCategory, @"\A[A-Z][A-Z0-9_]{0,79}\z")
            ? row.ExceptionCategory : "UNKNOWN";
        var category = MapCategory(code);
        return new ExceptionItem
        {
            Id = row.ExceptionId.ToString(CultureInfo.InvariantCulture),
            CaseId = row.ReportId.ToString(CultureInfo.InvariantCulture),
            Code = code,
            Category = category,
            Description = description ?? SafeDescription(code),
            // PostgreSQL stores local wall time without a time-zone offset.
            CreatedAt = DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Unspecified),
            Assignee = row.AssignedUserId?.ToString(CultureInfo.InvariantCulture) ?? "",
            Status = row.Status switch
            {
                "OPEN" => ExceptionStatus.Pending,
                "FIXED_PENDING_REVALIDATION" => ExceptionStatus.FixedPendingRevalidation,
                "IN_PROGRESS" => ExceptionStatus.InProgress,
                "RESOLVED" => ExceptionStatus.Resolved,
                "UNRESOLVABLE" => ExceptionStatus.Unresolvable,
                _ => ExceptionStatus.InProgress
            },
            FailedStep = category switch { ExceptionCategory.ReportType => 3, ExceptionCategory.AiResult => 5, _ => 4 },
            RestartFrom = category switch { ExceptionCategory.ReportType => "類型辨識",
                ExceptionCategory.AiResult => "保留地端成果，AI 重新處理暫未開放", _ => "地端資料驗證" },
            FixLabel = "唯讀異常資料",
            AllowMerge = false
        };
    }

    internal static string SafeDescription(string code) => code switch
    {
        "REVIEW_RETURNED" => "人工覆核已退回，等待確認異常原因及處理方式。",
        "MRN_MISSING" => "OCR 未辨識到病歷號碼，待確認。",
        "MRN_MISMATCH" => "上傳與 OCR 的病歷號碼不一致，待確認。",
        "MRN_AMBIGUOUS" => "OCR 辨識到多個病歷號碼，待確認。",
        "MRN_INVALID_FORMAT" => "OCR 病歷號碼格式異常，待確認。",
        "DEID_VERIFICATION_FAILED" => "去識別化流程或驗證未通過。",
        "OCR_OUTPUT_INVALID" => "OCR 結果缺失或格式異常。",
        "OCR_CANDIDATE_CONFLICT" => "同次 OCR 的候選版本不一致。",
        "FIELD_STORAGE_FAILED" => "候選資料保存未完成。",
        "UPLOAD_MRN_UNAVAILABLE" => "無法讀取上傳病歷號碼。",
        "OCR_FAILED" or "OCR_TIMEOUT" or "OCR_EXECUTION_FAILED" => "OCR 執行失敗或逾時。",
        "CLOUD_UPLOAD_BLOCKED" => "雲端安全授權或發布驗證未通過。",
        "AI_REFUSAL" => "模型拒絕解析，已保留地端成果。",
        "AI_API_ERROR" => "雲端 API 未能完成解析。",
        "AI_TIMEOUT" => "雲端請求逾時，未自動重送。",
        "AI_INCOMPLETE" => "模型回傳不完整。",
        "AI_INVALID_JSON" => "AI 回傳未通過結構驗證。",
        "AI_SOURCE_CONFLICT" => "來源或回傳內容未通過安全驗證。",
        "AI_CANDIDATE_SAVE_FAILED" => "AI 候選未能完整保存。",
        "AI_REQUEST_OUTCOME_UNKNOWN" => "上次 AI 請求結果未確認，未自動重送。",
        "REPORT_TYPE_MISSING" or "REPORT_TYPE_UNKNOWN" or "REPORT_TYPE_AMBIGUOUS"
            => "報告類型缺失或無法確認。",
        _ => "地端處理異常，請依異常代碼查核。"
    };
}
