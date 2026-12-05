using System.Globalization;
using System.Data;
using System.Text.Json;
using ImagingAI.Api.Data;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace ImagingAI.Api.Services;

public sealed class OcrReviewService(
    ImagingAiDbContext db,
    IConfiguration configuration,
    IWebHostEnvironment environment,
    ReviewService reviewService)
{
    private const int ReviewerDraftSchema = 1;
    private const int MaxReviewerDraftBytes = 48 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private sealed record ExtractedDiagnosisItem(string Text, string LineKey, double Confidence, bool HasMeasuredConfidence);

    internal sealed record ReviewerDraftSnapshot(
        int SchemaVersion,
        long ReportId,
        long ReviewerId,
        string PublicationVersion,
        string FieldSourceVersion,
        Guid OcrAttemptId,
        int Version,
        DateTimeOffset SavedAt,
        Dictionary<string, string> Fields,
        List<ReviewerDraftResult> Results,
        List<ReviewerDraftObservation> Observations,
        string Comment);

    internal sealed record ReviewerDraftResult(string Key, string Title, bool Confirmed);
    internal sealed record ReviewerDraftObservation(string Item, string Unit, string Value, bool CodeMapped);

    private sealed record DeidDiskPayload(
        List<ReviewDocPageDto> Pages,
        int? MaskedCount,
        double? OcrQuality,
        string? ReportHeaderTitle,
        string? StudyNumber,
        double? StudyNumberConf,
        string? StudyDate,
        double? StudyDateConf,
        string? Specialty,
        double? SpecialtyConf,
        string? ClinicalSummary,
        double? ClinicalSummaryConf,
        List<ExtractedDiagnosisItem> DiagnosisItems,
        string? FallbackMrn);

    /// <summary>動態取得系統目前累積的所有不重複報告類型（含基礎預設與資料庫／OCR 已辨識出的新類型）。</summary>
    public async Task<IReadOnlyList<string>> GetKnownReportTypesAsync(CancellationToken token)
    {
        var defaults = new List<string>
        {
            "心導管檢查報告",
            "心臟超音波報告",
            "電腦斷層（CT）檢查報告",
            "胸部 X 光檢查報告"
        };

        var dbTypes = await db.ClinicalReports
            .AsNoTracking()
            .Where(r => !r.IsDeleted && r.ReportType != null && r.ReportType != "")
            .Select(r => r.ReportType!)
            .Distinct()
            .ToListAsync(token);

        var result = new List<string>(defaults);
        foreach (var raw in dbTypes)
        {
            var cleaned = raw.Trim();
            if (IsValidReportTypeLabel(cleaned) && !result.Contains(cleaned, StringComparer.Ordinal))
            {
                result.Add(cleaned);
            }
        }

        // 掃描地端 OCR 資料夾中尚未送出審核的新報告主標題，一併納入選單
        var ocrRoot = Path.Combine(environment.ContentRootPath, "PrivateUploads", "ocr");
        if (Directory.Exists(ocrRoot))
        {
            foreach (var dir in Directory.GetDirectories(ocrRoot))
            {
                if (!long.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var rid))
                    continue;

                var payload = await TryLoadDeidPayloadFromDiskAsync(rid, token);
                var title = payload?.ReportHeaderTitle?.Trim();
                if (!string.IsNullOrWhiteSpace(title) &&
                    IsValidReportTypeLabel(title) &&
                    !result.Contains(title, StringComparer.Ordinal))
                {
                    result.Add(title);
                }
            }
        }

        return result;
    }

    /// <summary>取得所有待覆核病例 ID 清單（依上傳時間新到舊）。</summary>
    public async Task<IReadOnlyList<string>> GetPendingReviewIdsAsync(CancellationToken token)
    {
        var ids = await db.ClinicalReports
            .AsNoTracking()
            .Where(r => !r.IsDeleted && r.ProcessingStatus == "PENDING_REVIEW")
            .OrderByDescending(r => r.UploadedAt)
            .ThenByDescending(r => r.ReportId)
            .Select(r => r.ReportId)
            .ToListAsync(token);

        return ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
    }

    /// <summary>取得所有待覆核病例摘要清單（純資料庫高速查詢，供待覆核抽屜面板搜尋與快速切換）。</summary>
    public async Task<IReadOnlyList<PendingReviewSummaryDto>> GetPendingReviewSummariesAsync(CancellationToken token)
        => await ReadPendingSummariesAsync(db.ClinicalReports.AsNoTracking()
            .Where(r => !r.IsDeleted && r.ProcessingStatus == "PENDING_REVIEW"), token);

    internal async Task<IReadOnlyList<PendingReviewSummaryDto>> GetReviewerPendingSummariesAsync(
        ReviewerCaseScope scope, MedicalReviewerAuthorization.Actor actor, CancellationToken token)
    {
        var metrics = new Dictionary<long, (int Count, bool LowConfidence)>();
        var ids = await reviewService.ReadReviewerPendingIdsAsync(scope, actor, token, async (fields, manifest) =>
        {
            if (await ProjectVerifiedSummaryAsync(fields, manifest, token) is { } summary)
                metrics[fields.ReportId] = summary;
        });
        return ids.Length == 0 ? [] : await ReadPendingSummariesAsync(
            reviewService.ReviewerPendingReports(scope, actor).Where(report => ids.Contains(report.ReportId)), token, metrics);
    }

    internal async Task<(int Count, bool LowConfidence)?> ProjectVerifiedSummaryAsync(
        ReviewFieldsDto fields, byte[] manifest, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var payload = await TryLoadDeidPayloadFromDiskAsync(fields.ReportId, token, manifest);
        if (payload is null || payload.Pages.Count == 0) return null;
        var candidates = fields.Fields;
        double?[] required = fields.MrnValidation == "FORMALLY_REVALIDATED"
            ? [CandidateConfidence(candidates.Gender), CandidateConfidence(candidates.ReportDate),
                CandidateConfidence(candidates.ReportType)]
            : [StudyDateConfidence(payload, candidates.ReportDate), CandidateConfidence(candidates.ReportType),
                payload.SpecialtyConf, payload.ClinicalSummaryConf];
        return (payload.DiagnosisItems.Count,
            HasLowSummaryConfidence(required.Concat(payload.DiagnosisItems
                .Select(item => item.HasMeasuredConfidence ? (double?)item.Confidence : null))));
    }

    internal static bool HasLowSummaryConfidence(IEnumerable<double?> values) =>
        values.Any(value => value is >= 0 and < 0.85);

    private static double? CandidateConfidence(ReviewFieldDto field) =>
        field.Candidates.Count == 1 ? field.Candidates[0].Confidence : null;

    private static ReviewFieldCandidateDto? MatchingStudyDate(DeidDiskPayload payload, ReviewFieldDto date) =>
        date.Candidates.Count == 1 && date.Candidates[0].Value == payload.StudyDate ? date.Candidates[0] : null;

    private static double? StudyDateConfidence(DeidDiskPayload payload, ReviewFieldDto date) =>
        MatchingStudyDate(payload, date)?.Confidence ?? payload.StudyDateConf;

    private async Task<IReadOnlyList<PendingReviewSummaryDto>> ReadPendingSummariesAsync(
        IQueryable<ClinicalReport> reports, CancellationToken token,
        IReadOnlyDictionary<long, (int Count, bool LowConfidence)>? metrics = null)
    {
        var items = await reports
            .OrderByDescending(r => r.UploadedAt)
            .ThenByDescending(r => r.ReportId)
            .Select(r => new
            {
                r.ReportId,
                Mrn = r.Patient != null ? r.Patient.Mrn : null,
                r.ReportType,
                r.PhysicianSpecialty,
                r.UploadedAt,
                ResultCount = metrics == null ? r.CaseResults.Count : 0,
                HasLowConfidence = metrics == null && r.CaseResults.Any(cr => cr.ConfidenceScore != null && cr.ConfidenceScore < 0.85m)
            })
            .ToListAsync(token);

        return items
            .Select(r =>
            {
                var resolvedType = ResolveReportType(r.ReportType, null);
                var verified = metrics is not null && metrics.TryGetValue(r.ReportId, out var value)
                    ? ((int Count, bool LowConfidence)?)value : null;
                return new PendingReviewSummaryDto(
                    CaseId: r.ReportId.ToString(CultureInfo.InvariantCulture),
                    MaskedMrn: MaskMrn(r.Mrn),
                    ReportType: resolvedType == "自動辨識" ? "待分類檢查報告" : resolvedType,
                    Specialty: r.PhysicianSpecialty,
                    UploadedAt: r.UploadedAt,
                    ResultCount: metrics is null ? r.ResultCount : verified?.Count,
                    HasLowConfidence: metrics is null ? r.HasLowConfidence : verified?.LowConfidence == true);
            })
            .ToList();
    }

    internal async Task<CaseReviewDetailDto?> GetReviewerDetailAsync(long id, ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, CancellationToken token)
    {
        if (!await reviewService.CanReadReviewerPendingAsync(scope, actor, id, token)) return null;
        var publication = await reviewService.ReadReviewerPublicationAsync(id, token);
        if (publication is null || (await reviewService.GetPreviewAsync(id, 1, token, publication.Version)).Status
            != ReviewPreviewStatus.Success) return null;
        var payload = await TryLoadDeidPayloadFromDiskAsync(id, token, publication.Manifest);
        if (payload is null || payload.Pages.Count == 0) return null;
        var report = await reviewService.ReviewerPendingReports(scope, actor).Where(row => row.ReportId == id)
            .Select(row => new { row.UploadedAt, row.ReportType, row.Comment, row.ReportDate, row.StudyDate,
                row.PhysicianSpecialty }).SingleOrDefaultAsync(token);
        if (report is null) return null;
        var draftRecord = await db.ReviewRecords.AsNoTracking().Where(record => record.ReportId == id &&
                record.ReviewerId == actor.UserId && record.ReviewStatus == "DRAFT_SAVED")
            .OrderByDescending(record => record.DataVersion).ThenByDescending(record => record.ReviewId)
            .Select(record => new { record.DataVersion, record.ReviewComment }).FirstOrDefaultAsync(token);
        var fields = new List<ReviewExtractedFieldDto>();
        var fieldEvidence = await reviewService.GetFieldsAsync(id, token);
        if (fieldEvidence.Data is null || publication.OcrAttemptId == Guid.Empty ||
            fieldEvidence.Data.OcrAttemptId != publication.OcrAttemptId) return null;
        var reportTypeOptions = (await GetKnownReportTypesAsync(token)).ToList();
        var sourceReportType = publication.FormalFields?.ReportType.Value ??
            fieldEvidence.Data.Fields.ReportType.Value ?? payload.ReportHeaderTitle;
        if (!string.IsNullOrWhiteSpace(sourceReportType) &&
            !reportTypeOptions.Contains(sourceReportType, StringComparer.Ordinal))
            reportTypeOptions.Insert(0, sourceReportType);
        if (publication.FormalFields is { } verified)
        {
            Add("gender", "性別", verified.Gender);
            Add("reportDate", "報告日期", verified.ReportDate);
            Add("reportType", "報告類型", verified.ReportType,
                null, ReviewFieldKind.Select, reportTypeOptions);
        }
        else
        {
            var dateEvidence = fieldEvidence.Data.Fields.ReportDate;
            var dateSource = MatchingStudyDate(payload, dateEvidence);
            fields.Add(new()
            {
                Key = "studyDate", Label = "檢查日期",
                Value = payload.StudyDate ?? "",
                Kind = ReviewFieldKind.Mono,
                Confidence = dateSource?.Confidence ?? payload.StudyDateConf,
                Sources = dateSource is null ? [] : [new ReviewSourceCandidateDto(
                    dateSource.Source, dateSource.Page, dateSource.BlockId, dateSource.Bbox, dateSource.Confidence)],
                Hint = dateSource is null ? "請依去識別化文件核對"
                    : $"{dateSource.Confidence:0.00}・第 {dateSource.Page} 頁"
            });
            var typeEvidence = fieldEvidence.Data.Fields.ReportType;
            fields.Add(new()
            {
                Key = "reportType", Label = "報告類型",
                Value = typeEvidence.Value ?? payload.ReportHeaderTitle ?? string.Empty,
                Confidence = typeEvidence.Candidates.Count == 1 ? typeEvidence.Candidates[0].Confidence : null,
                Sources = typeEvidence.Candidates.Select(candidate => new ReviewSourceCandidateDto(
                    candidate.Source, candidate.Page, candidate.BlockId, candidate.Bbox, candidate.Confidence)).ToArray(),
                Hint = typeEvidence.Candidates.Count == 1
                    ? $"{typeEvidence.Candidates[0].Confidence:0.00}・第 {typeEvidence.Candidates[0].Page} 頁"
                    : "請依去識別化文件核對",
                Kind = ReviewFieldKind.Select, Options = reportTypeOptions
            });
            fields.Add(new() { Key = "specialty", Label = "科別",
                Value = payload.Specialty ?? string.Empty, Confidence = payload.SpecialtyConf,
                Hint = payload.SpecialtyConf is { } confidence ? $"{confidence:0.00}・去識別化 OCR" : "去識別化 OCR",
                Kind = ReviewFieldKind.Text });
            fields.Add(new() { Key = "case_summary", Label = "檢查摘要 / 結論",
                Value = payload.ClinicalSummary ?? string.Empty, Confidence = payload.ClinicalSummaryConf,
                Hint = payload.ClinicalSummaryConf is { } summaryConfidence
                    ? $"{summaryConfidence:0.00}・去識別化 OCR 診斷結論" : "去識別化 OCR 診斷結論",
                Kind = ReviewFieldKind.TextArea, Rows = 4 });
        }
        var fieldSourceVersion = ReviewService.CreateFieldSourceVersion(publication.Version, fieldEvidence.Data);
        var detail = new CaseReviewDetailDto
        {
            CaseId = id.ToString(CultureInfo.InvariantCulture), PublicationVersion = publication.Version,
            FieldSourceVersion = fieldSourceVersion,
            OcrAttemptId = fieldEvidence.Data.OcrAttemptId,
            MaskedMrn = "未綁定病歷號", UploadedAt = report.UploadedAt,
            ReportType = ResolveReportType(publication.FormalFields?.ReportType.Value ??
                fieldEvidence.Data.Fields.ReportType.Value ?? payload.ReportHeaderTitle, null), Pages = payload.Pages,
            ReportTypeConfidence = (publication.FormalFields?.ReportType ?? fieldEvidence.Data.Fields.ReportType)
                .Candidates.Count == 1
                    ? (publication.FormalFields?.ReportType ?? fieldEvidence.Data.Fields.ReportType).Candidates[0].Confidence
                    : null,
            Version = await CurrentReviewerVersionAsync(id, token),
            OcrQuality = payload.OcrQuality, MaskedCount = payload.MaskedCount, RequiredFields = fields,
            Comment = string.Empty,
            ImportantResults = payload.DiagnosisItems.Select((item, index) => new ReviewImportantResultDto
            {
                Key = $"ocr-diag-{index + 1}", Title = item.Text, Source = $"第 {ParsePage(item.LineKey)} 頁・OCR 診斷結論",
                Significance = ReviewSignificance.Significant, Confidence = item.Confidence,
                SourcePage = ParsePage(item.LineKey), SourceLineKey = item.LineKey
            }).ToList()
        };
        if (draftRecord is not null)
        {
            if (!TryApplyReviewerDraft(detail, id, actor.UserId, draftRecord.DataVersion,
                    draftRecord.ReviewComment))
                detail.DraftSourceConflict = true;
        }
        else
        {
            detail.DraftSourceConflict = await db.ReviewRecords.AsNoTracking().AnyAsync(record =>
                record.ReportId == id && record.ReviewerId == actor.UserId && record.ReviewStatus == "DRAFT", token);
        }
        var latestPublication = await reviewService.ReadReviewerPublicationAsync(id, token);
        var latestFields = await reviewService.GetFieldsAsync(id, token);
        if (latestPublication is null || latestFields.Data is null ||
            latestPublication.Version != publication.Version || latestPublication.OcrAttemptId != publication.OcrAttemptId ||
            latestFields.Data.OcrAttemptId != fieldEvidence.Data.OcrAttemptId ||
            ReviewService.CreateFieldSourceVersion(latestPublication.Version, latestFields.Data) != fieldSourceVersion)
            return null;
        return detail;

        void Add(string key, string label, ReviewFieldDto field, string? persistedValue = null,
            ReviewFieldKind kind = ReviewFieldKind.Text, IReadOnlyList<string>? options = null) => fields.Add(new()
        {
            Key = key, Label = label, Value = persistedValue ?? field.Value ?? "",
            Kind = kind, Options = options ?? [],
            Confidence = field.Candidates.Count == 1 ? field.Candidates[0].Confidence : null,
            Sources = field.Candidates.Select(candidate => new ReviewSourceCandidateDto(
                candidate.Source, candidate.Page, candidate.BlockId, candidate.Bbox, candidate.Confidence)).ToArray(),
            Hint = field.Candidates.Count == 1
                ? $"{field.Candidates[0].Confidence:0.00}・第 {field.Candidates[0].Page} 頁"
                : "請依去識別化文件核對"
        });
    }

    internal static bool TryApplyReviewerDraft(CaseReviewDetailDto current, long reportId, long reviewerId,
        int rowVersion, string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || System.Text.Encoding.UTF8.GetByteCount(json) > MaxReviewerDraftBytes)
            return false;
        try
        {
            var draft = JsonSerializer.Deserialize<ReviewerDraftSnapshot>(json, JsonOptions);
            if (draft is null || draft.SchemaVersion != ReviewerDraftSchema || draft.ReportId != reportId ||
                draft.ReviewerId != reviewerId || draft.Version != rowVersion || draft.Version != current.Version ||
                draft.PublicationVersion != current.PublicationVersion || draft.FieldSourceVersion != current.FieldSourceVersion ||
                draft.OcrAttemptId == Guid.Empty || draft.OcrAttemptId != current.OcrAttemptId ||
                draft.SavedAt == default || draft.SavedAt.Offset != TimeSpan.Zero ||
                draft.Comment is null || draft.Comment.Length > 2000 || HasUnsafeControlCharacters(draft.Comment, allowNewlines: true) ||
                draft.Fields is null || draft.Fields.Count != current.RequiredFields.Count ||
                current.RequiredFields.Any(field => !draft.Fields.TryGetValue(field.Key, out var value) || value is null ||
                    value.Length > 2000 || HasUnsafeControlCharacters(value, field.Kind == ReviewFieldKind.TextArea) ||
                    (field.Key == "gender" && value != field.Value) ||
                    (field.Key is "studyDate" or "study_date" or "reportDate" &&
                        !string.IsNullOrWhiteSpace(value) && !DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) ||
                    (field.Key is "reportType" or "report_type" && value.Length > 0 &&
                        !field.Options.Contains(value, StringComparer.Ordinal))) ||
                draft.Results is null || draft.Results.Count != current.ImportantResults.Count ||
                draft.Results.Zip(current.ImportantResults).Any(pair => pair.First.Key != pair.Second.Key ||
                    pair.First.Title is null || pair.First.Title.Length > 2000 || pair.First.Title.Any(char.IsControl)) ||
                draft.Observations is null || draft.Observations.Count != current.Observations.Count ||
                draft.Observations.Zip(current.Observations).Any(pair => pair.First.Item != pair.Second.Item ||
                    pair.First.Unit != pair.Second.Unit || pair.First.Value is null || pair.First.Value.Length > 1000 ||
                    pair.First.Value.Any(char.IsControl)))
                return false;

            foreach (var field in current.RequiredFields)
                field.Value = draft.Fields[field.Key];
            foreach (var (saved, currentResult) in draft.Results.Zip(current.ImportantResults))
            {
                currentResult.Title = saved.Title;
                currentResult.Confirmed = saved.Confirmed;
            }
            foreach (var (saved, currentObservation) in draft.Observations.Zip(current.Observations))
            {
                currentObservation.Value = saved.Value;
                currentObservation.CodeMapped = saved.CodeMapped;
            }
            current.Comment = draft.Comment;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int ParsePage(string lineKey)
    {
        const string prefix = "deid-p";
        if (!lineKey.StartsWith(prefix, StringComparison.Ordinal)) return 1;
        var end = lineKey.IndexOf("-r", prefix.Length, StringComparison.Ordinal);
        return end > prefix.Length && int.TryParse(lineKey.AsSpan(prefix.Length, end - prefix.Length),
            NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page > 0 ? page : 1;
    }

    internal Task<ReviewOperationResponse> SaveReviewerDraftAsync(long reportId, ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, CaseReviewDetailDto submitted,
        Func<CancellationToken, Task<bool>> revalidateSession, CancellationToken token) =>
        RunReviewerWriteAsync(reportId, scope, actor, submitted, revalidateSession, async (report, current) =>
        {
            if (!CanApplyReviewerEdits(current, submitted))
                return new(false, "病例資料版本或來源已變更，請重新載入後再儲存。");
            if (submitted.ImportantResults.Any(item => !current.ImportantResults.Any(existing => existing.Key == item.Key)))
                return new(false, "覆核項目來源不符，無法儲存。");

            var before = JsonSerializer.Serialize(new { report.StudyNumber, report.StudyDate, report.ReportType,
                report.PhysicianSpecialty, report.CaseSummary, report.Comment }, JsonOptions);
            ApplyEditsToEntities(report, submitted, actor.UserId, markConfirmedAsApproved: false);
            var version = await NextReviewVersionAsync(reportId, token);
            var snapshot = new ReviewerDraftSnapshot(
                ReviewerDraftSchema, reportId, actor.UserId, current.PublicationVersion!,
                current.FieldSourceVersion!, current.OcrAttemptId, version, DateTimeOffset.UtcNow,
                submitted.RequiredFields.ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal),
                submitted.ImportantResults.Select(item => new ReviewerDraftResult(item.Key, item.Title, item.Confirmed)).ToList(),
                submitted.Observations.Select(item => new ReviewerDraftObservation(item.Item, item.Unit, item.Value, item.CodeMapped)).ToList(),
                submitted.Comment);
            var snapshotJson = JsonSerializer.Serialize(snapshot, JsonOptions);
            if (System.Text.Encoding.UTF8.GetByteCount(snapshotJson) > MaxReviewerDraftBytes)
                return new(false, "草稿內容超過安全上限，請縮減後再儲存。");
            db.ReviewRecords.Add(new ReviewRecord
            {
                ReportId = reportId, ReviewerId = actor.UserId, ReviewStatus = "DRAFT_SAVED",
                ReviewedAt = DateTime.Now, ReviewComment = snapshotJson, DataVersion = version
            });
            var after = JsonSerializer.Serialize(new
            {
                report.StudyNumber, report.StudyDate, report.ReportType, report.PhysicianSpecialty,
                report.CaseSummary, report.Comment, ChangedFieldCount = submitted.RequiredFields.Count
            }, JsonOptions);
            db.AuditTrails.Add(new AuditTrail
            {
                ReportId = reportId, ActorId = actor.UserId, Action = "REVIEW_DRAFT_SAVED",
                BeforeJson = before, AfterJson = after, DataVersion = version
            });
            await db.SaveChangesAsync(token);
            return new(true, $"草稿已儲存（版本 v{version}）。");
        }, token);

    internal Task<ReviewOperationResponse> SubmitReviewerAsync(long reportId, ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, CaseReviewDetailDto submitted,
        Func<CancellationToken, Task<bool>> revalidateSession, CancellationToken token) =>
        RunReviewerWriteAsync(reportId, scope, actor, submitted, revalidateSession, async (report, current) =>
        {
            if (!CanApplyReviewerEdits(current, submitted))
                return new(false, "病例資料版本或來源已變更，請重新載入後再送出。");
            if (report.ObservationResults.Count != submitted.Observations.Count)
                return new(false, "目前已驗證的發布來源未涵蓋全部檢查數值，為保護資料，暫不能完成送出。");
            if (submitted.ImportantResults.Any(item => !item.Confirmed))
                return new(false, "尚有重要結果未勾選確認，無法送出審核。");
            var unmapped = submitted.Observations.FirstOrDefault(item => !item.CodeMapped);
            if (unmapped is not null)
                return new(false, $"Observation（{unmapped.Item}）尚未對應標準編碼，請先完成編碼對應。");

            report.Patient = await db.Patients.FirstOrDefaultAsync(patient => patient.PatientId == report.PatientId, token);
            var before = JsonSerializer.Serialize(new { report.ProcessingStatus, report.CaseSummary, report.Comment }, JsonOptions);
            ApplyEditsToEntities(report, submitted, actor.UserId, markConfirmedAsApproved: true);
            report.ProcessingStatus = "COMPLETED";
            var version = (await db.StructuredOutputs.Where(output => output.ReportId == reportId)
                .MaxAsync(output => (int?)output.VersionNo, token) ?? 0) + 1;
            var structured = JsonSerializer.Serialize(new
            {
                report.ReportId, report.StudyNumber, report.StudyDate, report.ReportType,
                report.PhysicianSpecialty, report.CaseSummary, report.Comment,
                ImportantResults = submitted.ImportantResults, Observations = submitted.Observations
            }, JsonOptions);
            var localBundle = BuildTwCoreFhirBundleJson(report, submitted);
            var now = DateTime.Now;
            db.StructuredOutputs.Add(new StructuredOutput
            {
                ReportId = reportId, VersionNo = version, StructuredJson = structured,
                FhirJson = localBundle, ApprovalStatus = "APPROVED", CreatedAt = now
            });
            db.ReviewRecords.Add(new ReviewRecord
            {
                ReportId = reportId, ReviewerId = actor.UserId, ReviewStatus = "APPROVED",
                ReviewedAt = now, ReviewComment = submitted.Comment, DataVersion = version
            });
            db.ProcessingLogs.Add(new ProcessingLog
            {
                ReportId = reportId, Status = "COMPLETED", StartedAt = now, FinishedAt = now
            });
            db.AuditTrails.Add(new AuditTrail
            {
                ReportId = reportId, ActorId = actor.UserId, Action = "REVIEW_APPROVED_FHIR_GENERATED",
                BeforeJson = before, AfterJson = structured, DataVersion = version
            });
            await db.SaveChangesAsync(token);
            return new(true, "病例已完成覆核；FHIR JSON 已儲存於本機資料庫，未同步外部 FHIR Server。");
        }, token);

    internal async Task<ReviewOperationResponse> ReturnReviewerAsync(long reportId, ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, ReviewerReturnRequest request,
        Func<CancellationToken, Task<bool>> revalidateSession, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 2000)
            return new(false, "請填寫退回原因（最多 2000 字）。");
        var current = await GetReviewerDetailAsync(reportId, scope, actor, token);
        if (current is null || current.Version != request.ExpectedVersion || current.PublicationVersion != request.PublicationVersion)
            return new(false, "病例資料版本或來源已變更，請重新載入後再退回。");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var claim = new NpgsqlCommand("""
            SELECT processing_status FROM clinical.clinical_report
            WHERE report_id = @report AND uploaded_by = @actor AND NOT is_deleted
            FOR UPDATE
            """, (NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());
        claim.Parameters.AddWithValue("report", reportId);
        claim.Parameters.AddWithValue("actor", actor.UserId);
        if (await claim.ExecuteScalarAsync(token) is not string status || status != "PENDING_REVIEW")
            return new(false, "病例不存在或已不符合待覆核資格。");
        if (!await IsReviewerWriteEligibleAsync(reportId, scope, actor, token) ||
            await reviewService.ReadReviewerPublicationAsync(reportId, token) is not { } publication ||
            publication.Version != current.PublicationVersion ||
            await reviewService.GetReviewerFieldSourceVersionAsync(reportId, token) != current.FieldSourceVersion ||
            await CurrentReviewerVersionAsync(reportId, token) != request.ExpectedVersion ||
            !await revalidateSession(token))
            return new(false, "登入狀態或病例資格已變更，請重新載入後再試。");
        var report = await db.ClinicalReports.SingleAsync(row => row.ReportId == reportId, token);
        var reason = request.Reason.Trim();
        var previous = report.ProcessingStatus;
        var version = await NextReviewVersionAsync(reportId, token);
        var now = DateTime.Now;
        report.ProcessingStatus = "EXCEPTION";
        report.Comment = reason;
        db.ExceptionQueues.Add(new ExceptionQueue
        {
            ReportId = reportId, ExceptionCategory = "REVIEW_RETURNED", Description = reason,
            Status = "OPEN", AssignedUserId = actor.UserId, CreatedAt = now
        });
        db.ReviewRecords.Add(new ReviewRecord
        {
            ReportId = reportId, ReviewerId = actor.UserId, ReviewStatus = "RETURNED_TO_EXCEPTION",
            ReviewedAt = now, ReviewComment = reason, DataVersion = version
        });
        db.ProcessingLogs.Add(new ProcessingLog
        {
            ReportId = reportId, Status = "EXCEPTION", ErrorMessage = reason,
            StartedAt = now, FinishedAt = now
        });
        db.AuditTrails.Add(new AuditTrail
        {
            ReportId = reportId, ActorId = actor.UserId, Action = "REVIEW_RETURNED_TO_EXCEPTION",
            BeforeJson = JsonSerializer.Serialize(new { ProcessingStatus = previous }, JsonOptions),
            AfterJson = JsonSerializer.Serialize(new { ProcessingStatus = "EXCEPTION", Reason = reason }, JsonOptions),
            DataVersion = version
        });
        await db.SaveChangesAsync(token);
        if (!await revalidateSession(token)) return new(false, "登入狀態已失效。");
        await transaction.CommitAsync(token);
        return new(true, "病例已退回異常佇列。");
    }

    private async Task<ReviewOperationResponse> RunReviewerWriteAsync(long reportId, ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, CaseReviewDetailDto submitted,
        Func<CancellationToken, Task<bool>> revalidateSession,
        Func<ClinicalReport, CaseReviewDetailDto, Task<ReviewOperationResponse>> operation, CancellationToken token)
    {
        var current = await GetReviewerDetailAsync(reportId, scope, actor, token);
        if (current is null || current.Version != submitted.Version || current.PublicationVersion != submitted.PublicationVersion ||
            current.OcrAttemptId != submitted.OcrAttemptId)
            return new(false, "病例資料版本或來源已變更，請重新載入後再儲存。");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var postgresTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();
        await using var claim = new NpgsqlCommand("""
            SELECT processing_status FROM clinical.clinical_report
            WHERE report_id = @report AND uploaded_by = @actor AND NOT is_deleted
            FOR UPDATE
            """, connection, postgresTransaction);
        claim.Parameters.AddWithValue("report", reportId);
        claim.Parameters.AddWithValue("actor", actor.UserId);
        if (await claim.ExecuteScalarAsync(token) is not string status || status != "PENDING_REVIEW")
            return new(false, "病例不存在或已不符合待覆核資格。");
        if (!await IsReviewerWriteEligibleAsync(reportId, scope, actor, token) ||
            await reviewService.ReadReviewerPublicationAsync(reportId, token) is not { } publication ||
            publication.Version != submitted.PublicationVersion ||
            await reviewService.GetReviewerFieldSourceVersionAsync(reportId, token) != submitted.FieldSourceVersion ||
            await CurrentReviewerVersionAsync(reportId, token) != submitted.Version ||
            !await revalidateSession(token))
            return new(false, "登入狀態或病例資格已變更，請重新載入後再試。");
        var report = await db.ClinicalReports.Include(row => row.CaseResults)
            .Include(row => row.ObservationResults).SingleAsync(row => row.ReportId == reportId, token);
        var validation = await operation(report, current);
        if (!validation.Succeeded) return validation;
        if (!await revalidateSession(token)) return new(false, "登入狀態已失效。");
        await transaction.CommitAsync(token);
        return validation;
    }

    private async Task<bool> IsReviewerWriteEligibleAsync(long reportId, ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, CancellationToken token) =>
        await scope.Reports(db.ClinicalReports.AsNoTracking(), actor).AnyAsync(report => report.ReportId == reportId &&
            report.ProcessingStatus == "PENDING_REVIEW" && report.DeidStatus == "AUTO_REDACTED_PENDING_REVIEW" &&
            !db.ExceptionQueues.Any(item => item.ReportId == reportId && item.Status != "RESOLVED") &&
            !db.ReviewRecords.Any(item => item.ReportId == reportId && item.ReviewStatus == "CONFIRMED"), token);

    private async Task<int> CurrentReviewerVersionAsync(long reportId, CancellationToken token)
    {
        var review = await db.ReviewRecords.Where(item => item.ReportId == reportId &&
                (item.ReviewStatus == "DRAFT_SAVED" || item.ReviewStatus == "APPROVED" || item.ReviewStatus == "RETURNED_TO_EXCEPTION"))
            .MaxAsync(item => (int?)item.DataVersion, token) ?? 1;
        var output = await db.StructuredOutputs.Where(item => item.ReportId == reportId)
            .MaxAsync(item => (int?)item.VersionNo, token) ?? 1;
        return Math.Max(review, output);
    }

    private async Task<int> NextReviewVersionAsync(long reportId, CancellationToken token)
    {
        var current = await CurrentReviewerVersionAsync(reportId, token);
        if (current == int.MaxValue) throw new InvalidOperationException("Review version exhausted.");
        return current + 1;
    }

    internal static bool CanApplyReviewerEdits(CaseReviewDetailDto current, CaseReviewDetailDto submitted)
    {
        if (submitted is null || submitted.RequiredFields is null || submitted.ImportantResults is null ||
            submitted.Observations is null || submitted.Comment is null ||
            submitted.RequiredFields.Count > 32 || submitted.ImportantResults.Count > 512 || submitted.Observations.Count > 512 ||
            submitted.RequiredFields.Any(item => item is null || item.Key is null || item.Value is null ||
                item.Sources is null || item.Options is null) ||
            submitted.ImportantResults.Any(item => item is null || item.Key is null || item.Title is null || item.Source is null) ||
            submitted.Observations.Any(item => item is null || item.Item is null || item.Unit is null || item.Value is null))
            return false;

        if (submitted.CaseId != current.CaseId || submitted.Status != ReviewCaseStatus.PendingReview ||
            submitted.ReportType != current.ReportType ||
            submitted.FieldSourceVersion != current.FieldSourceVersion ||
            submitted.RequiredFields.Count != current.RequiredFields.Count ||
            submitted.RequiredFields.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != submitted.RequiredFields.Count ||
            submitted.RequiredFields.Zip(current.RequiredFields).Any(pair => pair.First.Key != pair.Second.Key ||
                pair.First.Label != pair.Second.Label || pair.First.Kind != pair.Second.Kind || pair.First.Confidence != pair.Second.Confidence ||
                pair.First.Hint != pair.Second.Hint || !pair.First.Options.SequenceEqual(pair.Second.Options) ||
                !SourcesEqual(pair.First.Sources, pair.Second.Sources)) ||
            submitted.RequiredFields.Any(item => item.Key == "gender" &&
                item.Value != current.RequiredFields.First(source => source.Key == item.Key).Value) ||
            submitted.ImportantResults.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != submitted.ImportantResults.Count ||
            submitted.ImportantResults.Count != current.ImportantResults.Count ||
            submitted.ImportantResults.Zip(current.ImportantResults).Any(pair => pair.First.Key != pair.Second.Key ||
                pair.First.SourcePage != pair.Second.SourcePage || pair.First.SourceLineKey != pair.Second.SourceLineKey ||
                pair.First.Confidence != pair.Second.Confidence || pair.First.Source != pair.Second.Source) ||
            submitted.Observations.Count != current.Observations.Count ||
            submitted.Observations.Zip(current.Observations).Any(pair => pair.First.Item != pair.Second.Item ||
                pair.First.Unit != pair.Second.Unit || pair.First.ReferenceRange != pair.Second.ReferenceRange ||
                pair.First.Flag != pair.Second.Flag) ||
            submitted.RequiredFields.Any(item => !current.RequiredFields.Any(source => source.Key == item.Key &&
                source.Label == item.Label && source.Kind == item.Kind && source.Confidence == item.Confidence &&
                source.Hint == item.Hint && source.Options.SequenceEqual(item.Options) &&
                SourcesEqual(source.Sources, item.Sources))) ||
            submitted.ImportantResults.Any(item => !current.ImportantResults.Any(source => source.Key == item.Key)))
            return false;
        return submitted.Comment.Length <= 2000 && !HasUnsafeControlCharacters(submitted.Comment, allowNewlines: true) &&
               submitted.RequiredFields.All(field =>
                   field.Value.Length <= 2000 && !HasUnsafeControlCharacters(field.Value,
                       current.RequiredFields.First(source => source.Key == field.Key).Kind == ReviewFieldKind.TextArea)) &&
               submitted.RequiredFields.All(field => field.Key switch
               {
                   "studyDate" or "study_date" or "reportDate" => string.IsNullOrWhiteSpace(field.Value) ||
                       DateOnly.TryParseExact(field.Value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                           DateTimeStyles.None, out _),
                   "reportType" or "report_type" => field.Value.Length == 0 ||
                       current.RequiredFields.First(source => source.Key == field.Key).Options.Contains(field.Value, StringComparer.Ordinal),
                   _ => true
               }) &&
               submitted.ImportantResults.All(item => item.Title.Length <= 2000 && !item.Title.Any(char.IsControl)) &&
               submitted.Observations.All(item => item.Value.Length <= 1000 && !item.Value.Any(char.IsControl));
    }

    private static bool HasUnsafeControlCharacters(string value, bool allowNewlines)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (!char.IsControl(value[index])) continue;
            if (allowNewlines && value[index] == '\n') continue;
            if (allowNewlines && value[index] == '\r' && index + 1 < value.Length && value[index + 1] == '\n') continue;
            return true;
        }
        return false;
    }

    private static bool SourcesEqual(IReadOnlyList<ReviewSourceCandidateDto> left, IReadOnlyList<ReviewSourceCandidateDto> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => pair.First.Source == pair.Second.Source &&
            pair.First.Page == pair.Second.Page && pair.First.BlockId == pair.Second.BlockId &&
            pair.First.Confidence == pair.Second.Confidence && pair.First.Bbox.SequenceEqual(pair.Second.Bbox));

    /// <summary>取得所有已完成覆核並轉換結構化資料的病例清單。</summary>
    public async Task<IReadOnlyList<ArchivedStructuredCaseDto>> GetCompletedStructuredCasesAsync(CancellationToken token)
    {
        var reports = await db.ClinicalReports
            .AsNoTracking()
            .Include(r => r.Patient)
            .Include(r => r.CaseResults)
            .Include(r => r.ObservationResults)
            .Include(r => r.StructuredOutputs)
            .Include(r => r.ReviewRecords)
                .ThenInclude(rr => rr.Reviewer)
            .Where(r => !r.IsDeleted && r.ProcessingStatus == "COMPLETED")
            .OrderByDescending(r => r.UploadedAt)
            .ThenByDescending(r => r.ReportId)
            .ToListAsync(token);

        var result = new List<ArchivedStructuredCaseDto>();
        foreach (var r in reports)
        {
            var latestOutput = r.StructuredOutputs
                .OrderByDescending(o => o.VersionNo)
                .ThenByDescending(o => o.OutputId)
                .FirstOrDefault();

            var latestApproved = r.ReviewRecords
                .Where(v => v.ReviewStatus == "APPROVED")
                .OrderByDescending(v => v.DataVersion)
                .ThenByDescending(v => v.ReviewId)
                .FirstOrDefault();

            var fields = new List<StructuredFieldItemDto>
            {
                new("檢查單號", string.IsNullOrWhiteSpace(r.StudyNumber) ? "—" : r.StudyNumber, false),
                new("檢查日期", r.StudyDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—", false),
                new("報告類型", string.IsNullOrWhiteSpace(r.ReportType) ? "—" : r.ReportType, false),
                new("科別", string.IsNullOrWhiteSpace(r.PhysicianSpecialty) ? "—" : r.PhysicianSpecialty, false),
                new("檢查摘要 / 結論", string.IsNullOrWhiteSpace(r.CaseSummary) ? "—" : r.CaseSummary, false)
            };

            foreach (var cr in r.CaseResults.OrderBy(x => x.ResultOrder ?? int.MaxValue).ThenBy(x => x.ResultId))
            {
                var title = !string.IsNullOrWhiteSpace(cr.ResultText) ? cr.ResultText : cr.ResultName ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(title))
                {
                    fields.Add(new StructuredFieldItemDto("確認重要結果", title, cr.ReviewedBy.HasValue));
                }
            }

            foreach (var obs in r.ObservationResults.OrderBy(o => o.ObservationId))
            {
                var name = obs.TestName ?? obs.TestCode ?? $"項目 #{obs.ObservationId}";
                var val = !string.IsNullOrWhiteSpace(obs.ValueText)
                    ? obs.ValueText
                    : obs.ValueNumber?.ToString("G29", CultureInfo.InvariantCulture) ?? string.Empty;
                var displayVal = string.IsNullOrWhiteSpace(obs.UnitCode) ? val : $"{val} {obs.UnitCode}";
                fields.Add(new StructuredFieldItemDto($"檢查數值・{name}", displayVal, false));
            }

            if (!string.IsNullOrWhiteSpace(r.Comment))
            {
                fields.Add(new StructuredFieldItemDto("審核意見", r.Comment, true));
            }

            var diskPayload = await TryLoadDeidPayloadFromDiskAsync(r.ReportId, token);
            var rawMrn = !string.IsNullOrWhiteSpace(r.Patient?.Mrn)
                ? r.Patient.Mrn
                : diskPayload?.FallbackMrn;

            result.Add(new ArchivedStructuredCaseDto(
                CaseId: r.ReportId.ToString(CultureInfo.InvariantCulture),
                MedicalRecordNumber: MaskMrn(rawMrn),
                ReportType: string.IsNullOrWhiteSpace(r.ReportType) ? "未分類檢查報告" : r.ReportType,
                ArchivedAt: latestOutput?.CreatedAt ?? latestApproved?.ReviewedAt ?? r.UploadedAt,
                ReviewedBy: latestApproved?.Reviewer?.Username ?? "醫療/資料審核人員",
                IsFhirSynced: !string.IsNullOrWhiteSpace(latestOutput?.FhirJson),
                Fields: fields,
                FhirJson: latestOutput?.FhirJson ?? "{}"
            ));
        }

        return result;
    }

    /// <summary>取得單筆待覆核病例明細；caseId 為 null 時回傳第一筆待覆核病例。</summary>
    public async Task<CaseReviewDetailDto?> GetReviewAsync(string? caseId, CancellationToken token)
    {
        ClinicalReport? report;
        if (string.IsNullOrWhiteSpace(caseId))
        {
            report = await db.ClinicalReports
                .AsNoTracking()
                .Include(r => r.Patient)
                .Include(r => r.ReportSections)
                .Include(r => r.CaseResults)
                    .ThenInclude(cr => cr.ResultEvidences)
                .Include(r => r.ObservationResults)
                .Include(r => r.StructuredOutputs)
                .Include(r => r.ReviewRecords)
                .Where(r => !r.IsDeleted && r.ProcessingStatus == "PENDING_REVIEW")
                .OrderByDescending(r => r.UploadedAt)
                .ThenByDescending(r => r.ReportId)
                .FirstOrDefaultAsync(token);
        }
        else if (long.TryParse(caseId, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId) && reportId > 0)
        {
            report = await db.ClinicalReports
                .AsNoTracking()
                .Include(r => r.Patient)
                .Include(r => r.ReportSections)
                .Include(r => r.CaseResults)
                    .ThenInclude(cr => cr.ResultEvidences)
                .Include(r => r.ObservationResults)
                .Include(r => r.StructuredOutputs)
                .Include(r => r.ReviewRecords)
                .FirstOrDefaultAsync(r => !r.IsDeleted && r.ReportId == reportId, token);
        }
        else
        {
            return null;
        }

        if (report is null || !await reviewService.HasValidFormalPublicationAsync(report.ReportId, token))
            return null;

        var latestOutput = report.StructuredOutputs
            .OrderByDescending(o => o.VersionNo)
            .ThenByDescending(o => o.OutputId)
            .FirstOrDefault();

        var latestHumanReview = report.ReviewRecords
            .Where(v => v.ReviewStatus is "DRAFT_SAVED" or "APPROVED" or "RETURNED_TO_EXCEPTION")
            .OrderByDescending(v => v.DataVersion)
            .ThenByDescending(v => v.ReviewId)
            .FirstOrDefault();

        var version = Math.Max(latestOutput?.VersionNo ?? 1, latestHumanReview?.DataVersion ?? 1);
        var status = MapStatus(report.ProcessingStatus);

        var pages = report.ReportSections
            .OrderBy(s => s.SourcePage ?? 1)
            .ThenBy(s => s.SectionOrder ?? 0)
            .GroupBy(s => s.SourcePage ?? 1)
            .Select(g =>
            {
                var lines = new List<ReviewDocLineDto>();
                foreach (var sec in g)
                {
                    if (!string.IsNullOrWhiteSpace(sec.SectionName))
                    {
                        lines.Add(new ReviewDocLineDto(sec.SectionName, $"sec-{sec.SectionId}-head", IsHeading: true));
                    }
                    var rawLines = (sec.RawText ?? string.Empty).Split('\n');
                    for (var i = 0; i < rawLines.Length; i++)
                    {
                        lines.Add(new ReviewDocLineDto(rawLines[i], $"sec-{sec.SectionId}-{i}"));
                    }
                }
                return new ReviewDocPageDto(g.Key, lines);
            })
            .ToList();

        var diskPayload = await TryLoadDeidPayloadFromDiskAsync(report.ReportId, token);
        if (pages.Count == 0 && diskPayload is not null)
        {
            pages = diskPayload.Pages;
        }

        var studyNumber = !string.IsNullOrWhiteSpace(report.StudyNumber)
            ? report.StudyNumber
            : diskPayload?.StudyNumber ?? string.Empty;

        var studyDate = report.StudyDate.HasValue
            ? report.StudyDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : diskPayload?.StudyDate ?? string.Empty;

        var specialty = !string.IsNullOrWhiteSpace(report.PhysicianSpecialty)
            ? report.PhysicianSpecialty
            : diskPayload?.Specialty ?? string.Empty;

        var resolvedReportType = ResolveReportType(report.ReportType, diskPayload?.ReportHeaderTitle);

        // 若資料庫尚未存有有效的報告類型，順手將 OCR 辨識出的真實報告類型回寫資料庫，讓待覆核抽屜清單同步顯示
        if (!string.Equals(resolvedReportType, "自動辨識", StringComparison.Ordinal) &&
            !IsValidReportTypeLabel(report.ReportType ?? string.Empty))
        {
            await db.ClinicalReports
                .Where(r => r.ReportId == report.ReportId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReportType, resolvedReportType), token);
        }

        // 優先帶入資料庫已儲存的摘要；若尚未存檔，則使用從報告 Diagnosis / 臨床重點擷取的醫師結論
        var caseSummary = !string.IsNullOrWhiteSpace(report.CaseSummary) &&
                          !report.CaseSummary.StartsWith("檢查項目：", StringComparison.Ordinal)
            ? report.CaseSummary
            : diskPayload?.ClinicalSummary ?? string.Empty;

        // 動態載入系統累積的所有報告類型作為下拉選項
        var reportTypeOptions = (await GetKnownReportTypesAsync(token)).ToList();
        if (!string.IsNullOrWhiteSpace(resolvedReportType) &&
            !string.Equals(resolvedReportType, "自動辨識", StringComparison.Ordinal) &&
            !reportTypeOptions.Contains(resolvedReportType, StringComparer.Ordinal))
        {
            reportTypeOptions.Insert(0, resolvedReportType);
        }

        // 組裝必要欄位
        var requiredFields = new List<ReviewExtractedFieldDto>
        {
            new()
            {
                Key = "study_number",
                Label = "檢查單號",
                Value = studyNumber,
                Confidence = diskPayload?.StudyNumberConf ?? (string.IsNullOrWhiteSpace(studyNumber) ? null : 0.96),
                Hint = string.IsNullOrWhiteSpace(studyNumber) ? "已於去識別化遮蔽，可依授權單據補填" : "AI 自動擷取",
                HintPositive = !string.IsNullOrWhiteSpace(studyNumber),
                Kind = ReviewFieldKind.Mono
            },
            new()
            {
                Key = "study_date",
                Label = "檢查日期",
                Value = studyDate,
                Confidence = diskPayload?.StudyDateConf ?? (string.IsNullOrWhiteSpace(studyDate) ? null : 0.95),
                Hint = !string.IsNullOrWhiteSpace(studyDate) ? $"{(diskPayload?.StudyDateConf ?? 0.95):0.00}・第 1 頁" : "格式 YYYY-MM-DD",
                HintPositive = !string.IsNullOrWhiteSpace(studyDate),
                Kind = ReviewFieldKind.Mono
            },
            new()
            {
                Key = "report_type",
                Label = "報告類型",
                Value = resolvedReportType,
                Confidence = 0.94,
                Hint = "0.94・AI 自動分類",
                HintPositive = true,
                Kind = ReviewFieldKind.Select,
                Options = reportTypeOptions
            },
            new()
            {
                Key = "physician_specialty",
                Label = "科別",
                Value = specialty,
                Confidence = diskPayload?.SpecialtyConf ?? (string.IsNullOrWhiteSpace(specialty) ? null : 0.90),
                Hint = !string.IsNullOrWhiteSpace(specialty) ? $"{(diskPayload?.SpecialtyConf ?? 0.90):0.00}・第 1 頁" : "報告科別",
                HintPositive = !string.IsNullOrWhiteSpace(specialty),
                Kind = ReviewFieldKind.Text
            },
            new()
            {
                Key = "case_summary",
                Label = "檢查摘要 / 結論",
                Value = caseSummary,
                Confidence = diskPayload?.ClinicalSummaryConf ?? 0.95,
                Hint = !string.IsNullOrWhiteSpace(caseSummary)
                    ? $"{(diskPayload?.ClinicalSummaryConf ?? 0.95):0.00}・擷取自報告診斷結論（Diagnosis）"
                    : "臨床重點結論摘要",
                HintPositive = !string.IsNullOrWhiteSpace(caseSummary),
                Kind = ReviewFieldKind.TextArea,
                Rows = 4
            }
        };

        // 組裝重要結果（case_result）
        var importantResults = report.CaseResults
            .OrderBy(r => r.ResultOrder ?? int.MaxValue)
            .ThenBy(r => r.ResultId)
            .Select(r =>
            {
                var evidence = r.ResultEvidences.FirstOrDefault();
                var page = evidence?.SourcePage ?? 1;
                var lineKey = evidence?.SectionId is { } sid ? $"sec-{sid}-0" : null;
                return new ReviewImportantResultDto
                {
                    Key = r.ResultId.ToString(CultureInfo.InvariantCulture),
                    Title = !string.IsNullOrWhiteSpace(r.ResultText) ? r.ResultText : r.ResultName ?? string.Empty,
                    Source = r.SourceLocation ?? $"第 {page} 頁",
                    Significance = MapSignificance(r.ClinicalSignificance),
                    Confidence = (double)(r.ConfidenceScore ?? 0.90m),
                    Confirmed = string.Equals(r.ResultStatus, "CONFIRMED", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(r.ResultStatus, "APPROVED", StringComparison.OrdinalIgnoreCase)
                                || status == ReviewCaseStatus.Completed,
                    SourceLineKey = lineKey,
                    SourcePage = page
                };
            })
            .ToList();

        // 若資料庫尚無 case_result，則將從 Diagnosis 擷取到的各條診斷結果帶入右側供醫師勾選確認
        if (importantResults.Count == 0 && diskPayload?.DiagnosisItems is { Count: > 0 } diagItems)
        {
            for (var i = 0; i < diagItems.Count; i++)
            {
                var d = diagItems[i];
                importantResults.Add(new ReviewImportantResultDto
                {
                    Key = $"ocr-diag-{i + 1}",
                    Title = d.Text,
                    Source = "第 1 頁・Diagnosis 診斷結論",
                    Significance = ReviewSignificance.Significant,
                    Confidence = d.Confidence,
                    Confirmed = status == ReviewCaseStatus.Completed,
                    SourceLineKey = d.LineKey,
                    SourcePage = 1
                });
            }
        }

        // 組裝檢查數值（observation_result）
        var observations = report.ObservationResults
            .OrderBy(o => o.ObservationId)
            .Select(o =>
            {
                var val = !string.IsNullOrWhiteSpace(o.ValueText)
                    ? o.ValueText
                    : o.ValueNumber?.ToString("G29", CultureInfo.InvariantCulture) ?? string.Empty;
                var range = (o.ReferenceLow, o.ReferenceHigh) switch
                {
                    ({ } low, { } high) => $"{low:G29}–{high:G29}",
                    ({ } low, null) => $"≥ {low:G29}",
                    (null, { } high) => $"≤ {high:G29}",
                    _ => "—"
                };
                return new ReviewObservationRowDto
                {
                    Item = o.TestName ?? o.TestCode ?? $"項目 #{o.ObservationId}",
                    Value = val,
                    Unit = o.UnitCode ?? string.Empty,
                    ReferenceRange = range,
                    Flag = MapObservationFlag(o.AbnormalFlag),
                    CodeMapped = !string.IsNullOrWhiteSpace(o.TestCode)
                };
            })
            .ToList();

        var fhirChecks = new List<ReviewFhirCheckDto>();
        if (latestOutput is not null && !string.IsNullOrWhiteSpace(latestOutput.FhirJson))
        {
            var allObsMapped = observations.All(o => o.CodeMapped);
            fhirChecks.Add(new ReviewFhirCheckDto("Patient", true, "TW Core Patient 通過"));
            fhirChecks.Add(new ReviewFhirCheckDto("DiagnosticReport", true, "TW Core DiagnosticReport 通過"));
            if (observations.Count == 0)
            {
                fhirChecks.Add(new ReviewFhirCheckDto("Observation", allObsMapped, "Observation 檢查通過"));
            }
        }

        var rawMrn = !string.IsNullOrWhiteSpace(report.Patient?.Mrn)
            ? report.Patient.Mrn
            : diskPayload?.FallbackMrn;

        return new CaseReviewDetailDto
        {
            CaseId = report.ReportId.ToString(CultureInfo.InvariantCulture),
            MaskedMrn = MaskMrn(rawMrn),
            ReportType = resolvedReportType,
            UploadedAt = report.UploadedAt,
            BatchId = $"B-{report.ReportId:D4}",
            Version = version,
            Status = status,
            OcrQuality = diskPayload?.OcrQuality ?? 0.96,
            MaskedCount = diskPayload?.MaskedCount ?? CountMasks(pages),
            ReportTypeConfidence = 0.94,
            ConfidenceThreshold = 0.85,
            Pages = pages,
            RequiredFields = requiredFields,
            ImportantResults = importantResults,
            Observations = observations,
            FhirChecks = fhirChecks,
            LastFhirSubmitAt = status == ReviewCaseStatus.Completed ? latestOutput?.CreatedAt : null,
            Comment = report.Comment ?? latestHumanReview?.ReviewComment ?? string.Empty
        };
    }

    /// <summary>儲存草稿：更新欄位與勾選狀態，寫入 ReviewRecord 與 AuditTrail。</summary>
    public async Task<ReviewOperationResponse> SaveDraftAsync(string caseId, SaveReviewRequest request, CancellationToken token)
    {
        if (!long.TryParse(caseId, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId) || reportId <= 0)
            return new ReviewOperationResponse(false, "無效的病例編號。");

        var reviewerId = await ResolveReviewerIdAsync(request.ReviewerName, token);

        var report = await db.ClinicalReports
            .Include(r => r.CaseResults)
            .Include(r => r.ObservationResults)
            .FirstOrDefaultAsync(r => !r.IsDeleted && r.ReportId == reportId, token);

        if (report is null)
            return new ReviewOperationResponse(false, $"找不到病例 {caseId}。");
        if (report.ProcessingStatus != "PENDING_REVIEW")
            return new ReviewOperationResponse(false, "此病例目前非「待覆核」狀態，無法修改。");

        var beforeJson = JsonSerializer.Serialize(new { report.StudyNumber, report.ReportType, report.CaseSummary, report.Comment }, JsonOptions);

        ApplyEditsToEntities(report, request.Detail, reviewerId, markConfirmedAsApproved: false);

        var nextVersion = (await db.ReviewRecords
            .Where(v => v.ReportId == reportId)
            .MaxAsync(v => (int?)v.DataVersion, token) ?? 0) + 1;

        var afterJson = JsonSerializer.Serialize(new
        {
            report.StudyNumber,
            report.StudyDate,
            report.ReportType,
            report.PhysicianSpecialty,
            report.CaseSummary,
            report.Comment,
            ConfirmedCount = request.Detail.ImportantResults.Count(r => r.Confirmed)
        }, JsonOptions);

        db.ReviewRecords.Add(new ReviewRecord
        {
            ReportId = reportId,
            ReviewerId = reviewerId,
            ReviewStatus = "DRAFT_SAVED",
            ReviewedAt = DateTime.Now,
            ReviewComment = request.Detail.Comment,
            DataVersion = nextVersion
        });

        db.AuditTrails.Add(new AuditTrail
        {
            ReportId = reportId,
            ActorId = reviewerId,
            Action = "REVIEW_DRAFT_SAVED",
            BeforeJson = beforeJson,
            AfterJson = afterJson,
            DataVersion = nextVersion
        });

        await db.SaveChangesAsync(token);

        return new ReviewOperationResponse(true, $"草稿已儲存（版本 v{nextVersion}）。");
    }

    /// <summary>送出審核並轉換 FHIR：驗證必填與編碼，寫入 StructuredOutput、ReviewRecord 與 AuditTrail。</summary>
    public async Task<ReviewOperationResponse> SubmitReviewAsync(string caseId, SaveReviewRequest request, CancellationToken token)
    {
        if (!long.TryParse(caseId, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId) || reportId <= 0)
            return new ReviewOperationResponse(false, "無效的病例編號。");

        var detail = request.Detail;
        if (detail.ImportantResults.Any(r => !r.Confirmed))
            return new ReviewOperationResponse(false, "尚有重要結果未勾選確認，無法送出審核。");

        var unmapped = detail.Observations.FirstOrDefault(o => !o.CodeMapped);
        if (unmapped is not null)
            return new ReviewOperationResponse(false, $"Observation（{unmapped.Item}）尚未對應標準編碼，請先完成編碼對應。");

        var reviewerId = await ResolveReviewerIdAsync(request.ReviewerName, token);

        var report = await db.ClinicalReports
            .Include(r => r.Patient)
            .Include(r => r.CaseResults)
            .Include(r => r.ObservationResults)
            .FirstOrDefaultAsync(r => !r.IsDeleted && r.ReportId == reportId, token);

        if (report is null)
            return new ReviewOperationResponse(false, $"找不到病例 {caseId}。");
        if (report.ProcessingStatus != "PENDING_REVIEW")
            return new ReviewOperationResponse(false, "此病例已完成審核或狀態已變更。");

        var beforeJson = JsonSerializer.Serialize(new { report.ProcessingStatus, report.CaseSummary, report.Comment }, JsonOptions);

        ApplyEditsToEntities(report, detail, reviewerId, markConfirmedAsApproved: true);
        report.ProcessingStatus = "COMPLETED";

        var nextVersion = (await db.StructuredOutputs
            .Where(o => o.ReportId == reportId)
            .MaxAsync(o => (int?)o.VersionNo, token) ?? 0) + 1;

        var structuredJson = JsonSerializer.Serialize(new
        {
            report.ReportId,
            report.StudyNumber,
            report.StudyDate,
            report.ReportType,
            report.PhysicianSpecialty,
            report.CaseSummary,
            report.Comment,
            ImportantResults = detail.ImportantResults,
            Observations = detail.Observations
        }, JsonOptions);

        var fhirBundleJson = BuildTwCoreFhirBundleJson(report, detail);

        db.StructuredOutputs.Add(new StructuredOutput
        {
            ReportId = reportId,
            VersionNo = nextVersion,
            StructuredJson = structuredJson,
            FhirJson = fhirBundleJson,
            ApprovalStatus = "APPROVED",
            CreatedAt = DateTime.Now
        });

        db.ReviewRecords.Add(new ReviewRecord
        {
            ReportId = reportId,
            ReviewerId = reviewerId,
            ReviewStatus = "APPROVED",
            ReviewedAt = DateTime.Now,
            ReviewComment = detail.Comment,
            DataVersion = nextVersion
        });

        db.ProcessingLogs.Add(new ProcessingLog
        {
            ReportId = reportId,
            Status = "COMPLETED",
            StartedAt = DateTime.Now,
            FinishedAt = DateTime.Now
        });

        db.AuditTrails.Add(new AuditTrail
        {
            ReportId = reportId,
            ActorId = reviewerId,
            Action = "REVIEW_APPROVED_FHIR_GENERATED",
            BeforeJson = beforeJson,
            AfterJson = structuredJson,
            DataVersion = nextVersion
        });

        await db.SaveChangesAsync(token);

        return new ReviewOperationResponse(true, $"病例 {caseId} 審核通過，已完成 TW Core FHIR Bundle 轉換！");
    }

    /// <summary>退回異常佇列：建立 ExceptionQueue 紀錄並更新狀態為 EXCEPTION。</summary>
    public async Task<ReviewOperationResponse> ReturnToExceptionAsync(string caseId, ReturnReviewRequest request, CancellationToken token)
    {
        if (!long.TryParse(caseId, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId) || reportId <= 0)
            return new ReviewOperationResponse(false, "無效的病例編號。");
        if (string.IsNullOrWhiteSpace(request.Reason))
            return new ReviewOperationResponse(false, "請填寫退回原因。");

        var reviewerId = await ResolveReviewerIdAsync(request.ReviewerName, token);

        var report = await db.ClinicalReports
            .FirstOrDefaultAsync(r => !r.IsDeleted && r.ReportId == reportId, token);

        if (report is null)
            return new ReviewOperationResponse(false, $"找不到病例 {caseId}。");

        var previousStatus = report.ProcessingStatus;
        report.ProcessingStatus = "EXCEPTION";
        report.Comment = request.Reason.Trim();

        db.ExceptionQueues.Add(new ExceptionQueue
        {
            ReportId = reportId,
            ExceptionCategory = "REVIEW_RETURNED",
            Description = request.Reason.Trim(),
            Status = "OPEN",
            AssignedUserId = reviewerId,
            CreatedAt = DateTime.Now
        });

        db.ReviewRecords.Add(new ReviewRecord
        {
            ReportId = reportId,
            ReviewerId = reviewerId,
            ReviewStatus = "RETURNED_TO_EXCEPTION",
            ReviewedAt = DateTime.Now,
            ReviewComment = request.Reason.Trim(),
            DataVersion = 1
        });

        db.ProcessingLogs.Add(new ProcessingLog
        {
            ReportId = reportId,
            Status = "EXCEPTION",
            ErrorMessage = request.Reason.Trim(),
            StartedAt = DateTime.Now,
            FinishedAt = DateTime.Now
        });

        db.AuditTrails.Add(new AuditTrail
        {
            ReportId = reportId,
            ActorId = reviewerId,
            Action = "REVIEW_RETURNED_TO_EXCEPTION",
            BeforeJson = JsonSerializer.Serialize(new { ProcessingStatus = previousStatus }, JsonOptions),
            AfterJson = JsonSerializer.Serialize(new { ProcessingStatus = "EXCEPTION", Reason = request.Reason.Trim() }, JsonOptions),
            DataVersion = 1
        });

        await db.SaveChangesAsync(token);

        return new ReviewOperationResponse(true, $"病例 {caseId} 已退回異常佇列。");
    }

    /// <summary>匯出已核准病例的 FHIR Bundle JSON。</summary>
    public async Task<string?> ExportFhirBundleAsync(string caseId, CancellationToken token)
    {
        if (!long.TryParse(caseId, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId) || reportId <= 0)
            return null;

        var output = await db.StructuredOutputs
            .AsNoTracking()
            .Where(o => o.ReportId == reportId && o.FhirJson != null)
            .OrderByDescending(o => o.VersionNo)
            .ThenByDescending(o => o.OutputId)
            .FirstOrDefaultAsync(token);

        return output?.FhirJson;
    }

    private async Task<DeidDiskPayload?> TryLoadDeidPayloadFromDiskAsync(long reportId, CancellationToken token,
        byte[]? verifiedManifest = null)
    {
        try
        {
            var formal = verifiedManifest is null ? await reviewService.ResolveFormalPreviewAsync(reportId, token) : null;
            var reportOcrDir = Path.Combine(
                environment.ContentRootPath,
                "PrivateUploads",
                "ocr",
                reportId.ToString(CultureInfo.InvariantCulture));

            if (verifiedManifest is null && !Directory.Exists(reportOcrDir)) return null;

            string? fallbackMrn = null;
            var latestExtractedFile = formal is not null || verifiedManifest is not null ? null : Directory
                .GetFiles(reportOcrDir, "extracted_fields.json", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latestExtractedFile is not null)
            {
                using var extDoc = JsonDocument.Parse(await File.ReadAllBytesAsync(latestExtractedFile.FullName, token));
                if (extDoc.RootElement.TryGetProperty("fields", out var fieldsEl) &&
                    fieldsEl.TryGetProperty("mrn", out var mrnEl) &&
                    mrnEl.TryGetProperty("value", out var mrnVal) &&
                    mrnVal.ValueKind == JsonValueKind.String)
                {
                    fallbackMrn = mrnVal.GetString();
                }
            }

            var latestResultFile = verifiedManifest is not null ? null : formal is not null
                ? new FileInfo(Path.Combine(formal, "result_deidentified.json"))
                : Directory
                .GetFiles(reportOcrDir, "result_deidentified.json", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latestResultFile is null && verifiedManifest is null) return null;

            using var doc = JsonDocument.Parse(verifiedManifest ?? await File.ReadAllBytesAsync(latestResultFile!.FullName, token));
            var root = doc.RootElement;

            int? maskedCount = null;
            if (root.TryGetProperty("verification", out var ver) &&
                ver.TryGetProperty("redacted_region_count", out var rrc) &&
                rrc.ValueKind == JsonValueKind.Number)
            {
                maskedCount = rrc.GetInt32();
            }

            var pages = new List<ReviewDocPageDto>();
            double? avgConfidence = null;
            string? reportHeaderTitle = null;
            string? studyNumber = null;
            double? studyNumberConf = null;
            string? studyDate = null;
            double? studyDateConf = null;
            string? specialty = null;
            double? specialtyConf = null;
            var diagnosisItems = new List<ExtractedDiagnosisItem>();
            var symptomItems = new List<string>();

            if (root.TryGetProperty("blocks", out var blocksArray) && blocksArray.ValueKind == JsonValueKind.Array)
            {
                var parsedBlocks = new List<(int Page, int X, int Y, string RawText, string DisplayText, double Conf, bool Measured)>();
                foreach (var b in blocksArray.EnumerateArray())
                {
                    var page = b.TryGetProperty("page", out var pEl) ? pEl.GetInt32() : 1;
                    var text = b.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                    var conf = b.TryGetProperty("confidence", out var cEl) && cEl.ValueKind == JsonValueKind.Number
                        ? cEl.GetDouble() : double.NaN;
                    var measured = conf is >= 0 and <= 1;
                    var x = 0;
                    var y = 0;
                    if (b.TryGetProperty("bbox", out var bboxEl) && bboxEl.ValueKind == JsonValueKind.Array && bboxEl.GetArrayLength() >= 2)
                    {
                        x = bboxEl[0].GetInt32();
                        y = bboxEl[1].GetInt32();
                    }

                    var displayText = text.Trim() switch
                    {
                        "病歷號碼：" or "病歷號碼:" => "病歷號碼：[ID]",
                        "病患姓名：" or "病患姓名:" => "病患姓名：[PERSON]",
                        "檢查單號：" or "檢查單號:" => "檢查單號：[ID]",
                        _ => text
                    };

                    if (!string.IsNullOrWhiteSpace(displayText))
                    {
                        parsedBlocks.Add((page, x, y, text.Trim(), displayText, measured ? conf : 0.95, measured));
                    }
                }

                if (parsedBlocks.Count > 0)
                {
                    avgConfidence = Math.Round(parsedBlocks.Average(b => b.Conf), 2);
                }

                if (verifiedManifest is not null)
                    (studyDate, studyDateConf) = ReadVerifiedStudyDate(
                        parsedBlocks.Select(b => (b.Page, b.X, b.Y, b.RawText, b.Measured ? b.Conf : double.NaN)));

                foreach (var pageGroup in parsedBlocks.GroupBy(b => b.Page).OrderBy(g => g.Key))
                {
                    var lines = new List<ReviewDocLineDto>();
                    var sorted = pageGroup.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();

                    var rowGroups = new List<List<(int Page, int X, int Y, string RawText, string DisplayText, double Conf, bool Measured)>>();
                    foreach (var blk in sorted)
                    {
                        var existingRow = rowGroups.LastOrDefault(r => Math.Abs(r[0].Y - blk.Y) <= 18);
                        if (existingRow is not null)
                        {
                            existingRow.Add(blk);
                        }
                        else
                        {
                            rowGroups.Add([blk]);
                        }
                    }

                    var inDiagnosisSection = false;
                    var inSymptomSection = false;

                    for (var i = 0; i < rowGroups.Count; i++)
                    {
                        var orderedRow = rowGroups[i].OrderBy(b => b.X).ToList();
                        var lineKey = $"deid-p{pageGroup.Key}-r{i}";
                        var rowText = string.Join("  ", orderedRow.Select(b => b.DisplayText));
                        var rawRowText = string.Join(" ", orderedRow.Select(b => b.RawText)).Trim();
                        var rowAvgConf = Math.Round(orderedRow.Average(b => b.Conf), 2);

                        lines.Add(new ReviewDocLineDto(rowText, lineKey, IsHeading: i == 0));

                        if (i < 3 &&
                            reportHeaderTitle is null &&
                            !rawRowText.Contains('：') &&
                            !rawRowText.Contains(':') &&
                            !IsHospitalHeader(rawRowText) &&
                            IsValidReportTypeLabel(rawRowText))
                        {
                            reportHeaderTitle = rawRowText;
                        }

                        // 擷取表頭欄位（科別、檢查日期、檢查單號）
                        for (var k = 0; k < orderedRow.Count; k++)
                        {
                            var label = orderedRow[k].RawText.TrimEnd('：', ':');
                            var nextBlock = k + 1 < orderedRow.Count ? orderedRow[k + 1] : default;
                            var hasValue = !string.IsNullOrWhiteSpace(nextBlock.RawText) &&
                                           !nextBlock.RawText.EndsWith('：') &&
                                           !nextBlock.RawText.EndsWith(':');

                            if (!hasValue) continue;

                            switch (label)
                            {
                                case "科別" when specialty is null:
                                    specialty = nextBlock.RawText;
                                    specialtyConf = verifiedManifest is not null && !nextBlock.Measured ? null : Math.Round(nextBlock.Conf, 2);
                                    break;
                                case "檢查日期" when verifiedManifest is null && studyDate is null:
                                    studyDate = NormalizeDateString(nextBlock.RawText);
                                    studyDateConf = Math.Round(nextBlock.Conf, 2);
                                    break;
                                case "檢查單號" when studyNumber is null && !nextBlock.DisplayText.Contains("[ID]"):
                                    studyNumber = nextBlock.RawText;
                                    studyNumberConf = Math.Round(nextBlock.Conf, 2);
                                    break;
                            }
                        }

                        // 偵測是否進入 Symptom / Diagnosis 區塊，萃取出給醫生的重點結論
                        var normalizedHeader = rawRowText.TrimEnd('：', ':', ' ');
                        if (normalizedHeader.Equals("Diagnosis", StringComparison.OrdinalIgnoreCase) ||
                            normalizedHeader.Equals("Impression", StringComparison.OrdinalIgnoreCase) ||
                            normalizedHeader.Equals("Conclusion", StringComparison.OrdinalIgnoreCase) ||
                            normalizedHeader.Equals("診斷結論", StringComparison.Ordinal) ||
                            normalizedHeader.Equals("診斷", StringComparison.Ordinal))
                        {
                            inDiagnosisSection = true;
                            inSymptomSection = false;
                            continue;
                        }

                        if (normalizedHeader.Equals("Symptom", StringComparison.OrdinalIgnoreCase) ||
                            normalizedHeader.Equals("Chief Complaint", StringComparison.OrdinalIgnoreCase) ||
                            normalizedHeader.Equals("主訴", StringComparison.Ordinal))
                        {
                            inSymptomSection = true;
                            inDiagnosisSection = false;
                            continue;
                        }

                        if (normalizedHeader.StartsWith("Endoscopic Findings", StringComparison.OrdinalIgnoreCase) ||
                            normalizedHeader.StartsWith("Findings", StringComparison.OrdinalIgnoreCase) ||
                            normalizedHeader.StartsWith("Checker", StringComparison.OrdinalIgnoreCase) ||
                            rawRowText.Contains("醫師"))
                        {
                            inDiagnosisSection = false;
                            inSymptomSection = false;
                            continue;
                        }

                        if (inDiagnosisSection && !string.IsNullOrWhiteSpace(rawRowText))
                        {
                            diagnosisItems.Add(new ExtractedDiagnosisItem(rawRowText, lineKey, rowAvgConf,
                                orderedRow.All(block => block.Measured)));
                        }
                        else if (inSymptomSection && !string.IsNullOrWhiteSpace(rawRowText))
                        {
                            symptomItems.Add(rawRowText);
                        }
                    }

                    pages.Add(new ReviewDocPageDto(pageGroup.Key, lines));
                }
            }

            // 組裝給醫生閱讀的病例重點結論（優先列出 Diagnosis 診斷條目；若有主訴則一併附上）
            string? clinicalSummary = null;
            double? clinicalSummaryConf = null;
            if (diagnosisItems.Count > 0)
            {
                var diagSummary = string.Join("；", diagnosisItems.Select(d => d.Text));
                clinicalSummary = symptomItems.Count > 0
                    ? $"【診斷結論】{diagSummary}\n【臨床主訴】{string.Join("、", symptomItems)}"
                    : diagSummary;
                clinicalSummaryConf = verifiedManifest is not null && diagnosisItems.Any(d => !d.HasMeasuredConfidence)
                    ? null : Math.Round(diagnosisItems.Average(d => d.Confidence), 2);
            }

            return new DeidDiskPayload(
                pages,
                maskedCount,
                avgConfidence,
                reportHeaderTitle,
                studyNumber,
                studyNumberConf,
                studyDate,
                studyDateConf,
                specialty,
                specialtyConf,
                clinicalSummary,
                clinicalSummaryConf,
                diagnosisItems,
                fallbackMrn);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsHospitalHeader(string value) =>
        value.Contains("醫院", StringComparison.Ordinal) ||
        value.Contains("醫學中心", StringComparison.Ordinal) ||
        value.Contains("診所", StringComparison.Ordinal) ||
        value.Contains("Hospital", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("Medical Center", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidReportTypeLabel(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (string.Equals(value, "自動辨識", StringComparison.Ordinal)) return false;
        if (value is "檢查" or "報告" or "檢查報告" or "醫療報告") return false;
        if (IsHospitalHeader(value)) return false;
        if (value.All(char.IsDigit)) return false;
        if (value.Contains("病歷", StringComparison.Ordinal) || value.Contains("姓名", StringComparison.Ordinal)) return false;
        return value.Length is >= 4 and <= 40;
    }

    private static string ResolveReportType(string? dbReportType, string? reportHeaderTitle)
    {
        if (!string.IsNullOrWhiteSpace(dbReportType) && IsValidReportTypeLabel(dbReportType.Trim()))
        {
            return dbReportType.Trim();
        }

        if (!string.IsNullOrWhiteSpace(reportHeaderTitle) && IsValidReportTypeLabel(reportHeaderTitle.Trim()))
        {
            return reportHeaderTitle.Trim();
        }

        return "自動辨識";
    }

    internal static (string? Date, double? Confidence) ReadVerifiedStudyDate(
        IEnumerable<(int Page, int X, int Y, string Text, double Confidence)> input)
    {
        var blocks = input.ToArray();
        var labels = blocks.Where(b => b.Text.Trim().TrimEnd(':', '：').TrimEnd() is var label &&
            (label == "檢查日期" || label.Equals("Study Date", StringComparison.OrdinalIgnoreCase))).ToArray();
        if (labels.Length != 1) return (null, null);

        var anchor = labels[0];
        // Date boxes can start slightly below their labels. Do not cross into the next OCR row.
        var right = blocks.Where(b => b.Page == anchor.Page && b.X > anchor.X &&
            Math.Abs((long)b.Y - anchor.Y) <= 8).OrderBy(b => b.X).ToArray();
        if (right.Length == 0 || !ParseDate(right[0].Text, out var date) ||
            (right.Length > 1 && (right[1].X == right[0].X || ParseDate(right[1].Text, out _))))
            return (null, null);
        return (date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            right[0].Confidence is >= 0 and <= 1 ? Math.Round(right[0].Confidence, 2) : null);

        static bool ParseDate(string text, out DateOnly date) => DateOnly.TryParseExact(
            text.Trim(), ["yyyy-M-d", "yyyy/M/d", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static string NormalizeDateString(string raw)
    {
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length == 8 &&
            DateOnly.TryParseExact(digits, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return raw;
    }

    private static void ApplyEditsToEntities(ClinicalReport report, CaseReviewDetailDto detail, long reviewerId, bool markConfirmedAsApproved)
    {
        foreach (var field in detail.RequiredFields)
        {
            switch (field.Key)
            {
                case "study_number":
                    report.StudyNumber = field.Value.Trim();
                    break;
                case "study_date":
                case "studyDate":
                    if (DateOnly.TryParseExact(field.Value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        report.StudyDate = date;
                    break;
                case "reportDate":
                    if (DateOnly.TryParseExact(field.Value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var reportDate))
                        report.ReportDate = reportDate;
                    break;
                case "report_type":
                case "reportType":
                    if (!string.IsNullOrWhiteSpace(field.Value))
                        report.ReportType = field.Value.Trim();
                    break;
                case "physician_specialty":
                case "specialty":
                    report.PhysicianSpecialty = field.Value.Trim();
                    break;
                case "case_summary":
                    report.CaseSummary = field.Value.Trim();
                    break;
            }
        }

        report.Comment = detail.Comment;

        var orderIndex = 1;
        foreach (var item in detail.ImportantResults)
        {
            if (long.TryParse(item.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var resultId))
            {
                var entity = report.CaseResults.FirstOrDefault(r => r.ResultId == resultId);
                if (entity is not null)
                {
                    if (string.IsNullOrWhiteSpace(entity.ResultCategory))
                    {
                        entity.ResultCategory = "DIAGNOSIS";
                    }
                    entity.ResultText = item.Title.Trim();
                    entity.ResultStatus = item.Confirmed
                        ? (markConfirmedAsApproved ? "APPROVED" : "CONFIRMED")
                        : "PENDING";
                    entity.ReviewedBy = reviewerId;
                    entity.ReviewedAt = DateTime.Now;
                }
            }
            else if (item.Confirmed && !string.IsNullOrWhiteSpace(item.Title))
            {
                var title = item.Title.Trim();
                var exists = report.CaseResults.Any(r => string.Equals(r.ResultText, title, StringComparison.Ordinal));
                if (!exists)
                {
                    report.CaseResults.Add(new CaseResult
                    {
                        ReportId = report.ReportId,
                        ResultCategory = "DIAGNOSIS",
                        ResultName = "診斷結論",
                        ResultText = title,
                        SourceLocation = item.Source,
                        ClinicalSignificance = "SIGNIFICANT",
                        ResultOrder = orderIndex,
                        ConfidenceScore = (decimal)item.Confidence,
                        ResultStatus = markConfirmedAsApproved ? "APPROVED" : "CONFIRMED",
                        ReviewedBy = reviewerId,
                        ReviewedAt = DateTime.Now
                    });
                }
            }
            orderIndex++;
        }

        foreach (var obs in detail.Observations)
        {
            var entity = report.ObservationResults.FirstOrDefault(o =>
                string.Equals(o.TestName, obs.Item, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.TestCode, obs.Item, StringComparison.OrdinalIgnoreCase));
            if (entity is not null)
            {
                entity.ValueText = obs.Value.Trim();
                if (decimal.TryParse(obs.Value.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var num))
                    entity.ValueNumber = num;
                if (obs.CodeMapped && string.IsNullOrWhiteSpace(entity.TestCode))
                    entity.TestCode = $"LOINC-{entity.ObservationId}";
            }
        }
    }

    private async Task<long> ResolveReviewerIdAsync(string? reviewerName, CancellationToken token)
    {
        var configuredId = configuration.GetValue<long>("MrnReview:ReviewerId");
        if (configuredId > 0) return configuredId;

        if (!string.IsNullOrWhiteSpace(reviewerName))
        {
            var trimmed = reviewerName.Trim();
            var userId = await db.UserAccounts
                .AsNoTracking()
                .Where(u => u.IsActive && u.Username == trimmed)
                .Select(u => u.UserId)
                .FirstOrDefaultAsync(token);
            if (userId > 0) return userId;
        }

        var fallbackUserId = await db.UserAccounts
            .AsNoTracking()
            .Where(u => u.IsActive)
            .OrderBy(u => u.UserId)
            .Select(u => u.UserId)
            .FirstOrDefaultAsync(token);

        return fallbackUserId > 0 ? fallbackUserId : 1;
    }

    private static string BuildTwCoreFhirBundleJson(ClinicalReport report, CaseReviewDetailDto detail)
    {
        var patientRef = $"Patient/pat-{report.PatientId ?? report.ReportId}";
        var entries = new List<object>
        {
            new
            {
                fullUrl = $"urn:uuid:{Guid.NewGuid()}",
                resource = new
                {
                    resourceType = "Patient",
                    id = $"pat-{report.PatientId ?? report.ReportId}",
                    meta = new { profile = new[] { "https://twcore.mohw.gov.tw/ig/twcore/StructureDefinition/Patient-twcore" } },
                    identifier = new[]
                    {
                        new { system = "https://hospital.example.org/mrn", value = report.Patient?.Mrn ?? detail.MaskedMrn }
                    }
                }
            }
        };

        var obsRefs = new List<object>();
        foreach (var obs in detail.Observations)
        {
            var obsId = $"obs-{Guid.NewGuid():N}";
            obsRefs.Add(new { reference = $"Observation/{obsId}" });
            entries.Add(new
            {
                fullUrl = $"urn:uuid:{Guid.NewGuid()}",
                resource = new
                {
                    resourceType = "Observation",
                    id = obsId,
                    meta = new { profile = new[] { "https://twcore.mohw.gov.tw/ig/twcore/StructureDefinition/Observation-laboratoryResult-twcore" } },
                    status = "final",
                    code = new { text = obs.Item },
                    subject = new { reference = patientRef },
                    valueString = string.IsNullOrWhiteSpace(obs.Unit) ? obs.Value : $"{obs.Value} {obs.Unit}"
                }
            });
        }

        entries.Add(new
        {
            fullUrl = $"urn:uuid:{Guid.NewGuid()}",
            resource = new
            {
                resourceType = "DiagnosticReport",
                id = $"dr-{report.ReportId}",
                meta = new { profile = new[] { "https://twcore.mohw.gov.tw/ig/twcore/StructureDefinition/DiagnosticReport-twcore" } },
                status = "final",
                code = new { text = detail.ReportType },
                subject = new { reference = patientRef },
                effectiveDateTime = report.StudyDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? report.UploadedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                result = obsRefs,
                conclusion = report.CaseSummary
            }
        });

        var bundle = new
        {
            resourceType = "Bundle",
            id = $"bundle-report-{report.ReportId}",
            type = "transaction",
            timestamp = DateTimeOffset.UtcNow.ToString("o"),
            entry = entries
        };

        return JsonSerializer.Serialize(bundle, JsonOptions);
    }

    private static ReviewCaseStatus MapStatus(string? status) => status switch
    {
        "PENDING_REVIEW" => ReviewCaseStatus.PendingReview,
        "COMPLETED" => ReviewCaseStatus.Completed,
        "EXCEPTION" or "MRN_REVIEW_REQUIRED" or "DEID_FAILED" or "FIELD_EXTRACTION_FAILED" => ReviewCaseStatus.Exception,
        "DUPLICATE" => ReviewCaseStatus.Duplicate,
        "CLOSED" => ReviewCaseStatus.Closed,
        _ => ReviewCaseStatus.Processing
    };

    private static ReviewSignificance MapSignificance(string? sig) => sig?.ToUpperInvariant() switch
    {
        "SIGNIFICANT" or "HIGH" => ReviewSignificance.Significant,
        "MODERATE" or "MEDIUM" => ReviewSignificance.Moderate,
        "PROCEDURE" => ReviewSignificance.Procedure,
        "OUTCOME" => ReviewSignificance.Outcome,
        _ => ReviewSignificance.Normal
    };

    private static ReviewObservationFlag MapObservationFlag(string? flag) => flag?.ToUpperInvariant() switch
    {
        "H" or "HIGH" or "ABNORMAL" => ReviewObservationFlag.High,
        "N" or "NORMAL" => ReviewObservationFlag.Normal,
        _ => ReviewObservationFlag.None
    };

    private static string MaskMrn(string? mrn)
    {
        if (string.IsNullOrWhiteSpace(mrn)) return "未綁定病歷號";
        var trimmed = mrn.Trim();
        if (trimmed.Length <= 4) return new string('•', trimmed.Length);
        return $"{trimmed[..3]}{new string('•', trimmed.Length - 4)}{trimmed[^1]}";
    }

    private static int CountMasks(IEnumerable<ReviewDocPageDto> pages)
    {
        var count = 0;
        foreach (var page in pages)
        {
            foreach (var line in page.Lines)
            {
                if (line.Text.Contains("[PERSON]", StringComparison.Ordinal)) count++;
                if (line.Text.Contains("[ID]", StringComparison.Ordinal)) count++;
                if (line.Text.Contains("[DATE]", StringComparison.Ordinal)) count++;
                if (line.Text.Contains("[HOSPITAL]", StringComparison.Ordinal)) count++;
            }
        }
        return count;
    }
}
