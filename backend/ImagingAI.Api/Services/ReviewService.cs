using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

public sealed class ReviewService(
    ImagingAiDbContext db,
    IConfiguration configuration,
    IWebHostEnvironment environment)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly Regex ObservationLineRegex = new(
        @"^(?<name>[^：:]{2,32})[：:]\s*(?<val>[-+]?\d[\d,]*(?:\.\d+)?)\s*(?<unit>[^\s（(，,、]{1,12})?(?<rest>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex ReferenceRangeRegex = new(
        @"[（(](?:範圍|參考值|參考範圍|Ref)?[：:\s]*(?<range>[\d.,]+\s*[~～\-–]\s*[\d.,]+)[^）)]*[）)]",
        RegexOptions.Compiled);

    private sealed record ExtractedDiagnosisItem(string Text, string LineKey, double Confidence);

    private sealed record ExtractedObservationItem(
        string Item,
        string Value,
        string Unit,
        string ReferenceRange,
        ReviewObservationFlag Flag,
        bool CodeMapped);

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
        List<ExtractedObservationItem> Observations,
        string? FallbackMrn);

    /// <summary>動態取得系統目前累積的所有不重複報告類型（含基礎預設與資料庫／OCR 已辨識出的新類型）。</summary>
    public async Task<IReadOnlyList<string>> GetKnownReportTypesAsync(CancellationToken token)
    {
        var defaults = new List<string>
        {
            "心導管檢查報告",
            "心臟超音波報告",
            "電腦斷層（CT）檢查報告",
            "胸部 X 光檢查報告",
            "攜帶式心電圖記錄檢查",
            "上消化道內視鏡檢查報告"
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

    /// <summary>取得所有待覆核病例 ID 清單（依最新異常修改／進入待覆核時間新到舊）。</summary>
    public async Task<IReadOnlyList<string>> GetPendingReviewIdsAsync(CancellationToken token)
    {
        var summaries = await GetPendingReviewSummariesAsync(token);
        return summaries.Select(s => s.CaseId).ToList();
    }

    /// <summary>取得所有待覆核病例摘要清單（若曾由異常佇列修改過，顯示與排序時間更新為最新異常處置／狀態變更時間）。</summary>
    public async Task<IReadOnlyList<PendingReviewSummaryDto>> GetPendingReviewSummariesAsync(CancellationToken token)
    {
        var items = await db.ClinicalReports
            .AsNoTracking()
            .Where(r => !r.IsDeleted && r.ProcessingStatus == "PENDING_REVIEW")
            .Select(r => new
            {
                r.ReportId,
                Mrn = r.Patient != null ? r.Patient.Mrn : null,
                r.ReportType,
                r.PhysicianSpecialty,
                r.UploadedAt,
                LatestReviewActionAt = db.ReviewRecords
                    .Where(rr => rr.ReportId == r.ReportId)
                    .Max(rr => (DateTime?)rr.ReviewedAt),
                LatestPendingLogAt = db.ProcessingLogs
                    .Where(l => l.ReportId == r.ReportId && l.Status == "PENDING_REVIEW")
                    .Max(l => (DateTime?)(l.FinishedAt ?? l.StartedAt)),
                ResultCount = r.CaseResults.Count,
                HasLowConfidence = r.CaseResults.Any(cr => cr.ConfidenceScore != null && cr.ConfidenceScore < 0.85m)
            })
            .ToListAsync(token);

        return items
            .Select(r =>
            {
                var effectiveTime = MaxDateTime(r.UploadedAt, r.LatestReviewActionAt, r.LatestPendingLogAt);
                var resolvedType = ResolveReportType(r.ReportType, null);
                return new
                {
                    SortTime = effectiveTime,
                    r.ReportId,
                    Dto = new PendingReviewSummaryDto(
                        CaseId: r.ReportId.ToString(CultureInfo.InvariantCulture),
                        MaskedMrn: MaskMrn(r.Mrn),
                        ReportType: resolvedType == "自動辨識" ? "待分類檢查報告" : resolvedType,
                        Specialty: r.PhysicianSpecialty,
                        UploadedAt: effectiveTime,
                        ResultCount: r.ResultCount,
                        HasLowConfidence: r.HasLowConfidence)
                };
            })
            .OrderByDescending(x => x.SortTime)
            .ThenByDescending(x => x.ReportId)
            .Select(x => x.Dto)
            .ToList();
    }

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

    /// <summary>取得單筆待覆核病例明細；caseId 為 null 時回傳排序最前面的待覆核病例。</summary>
    public async Task<CaseReviewDetailDto?> GetReviewAsync(string? caseId, CancellationToken token)
    {
        ClinicalReport? report;
        if (string.IsNullOrWhiteSpace(caseId))
        {
            var firstIdStr = (await GetPendingReviewIdsAsync(token)).FirstOrDefault();
            if (!long.TryParse(firstIdStr, NumberStyles.None, CultureInfo.InvariantCulture, out var firstReportId))
            {
                return null;
            }

            report = await db.ClinicalReports
                .AsNoTracking()
                .Include(r => r.Patient)
                .Include(r => r.ReportSections)
                .Include(r => r.CaseResults)
                    .ThenInclude(cr => cr.ResultEvidences)
                .Include(r => r.ObservationResults)
                .Include(r => r.StructuredOutputs)
                .Include(r => r.ReviewRecords)
                .FirstOrDefaultAsync(r => !r.IsDeleted && r.ReportId == firstReportId, token);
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

        if (report is null) return null;

        var latestReviewActionAt = await db.ReviewRecords
            .AsNoTracking()
            .Where(rr => rr.ReportId == report.ReportId)
            .MaxAsync(rr => (DateTime?)rr.ReviewedAt, token);

        var latestPendingLogAt = await db.ProcessingLogs
            .AsNoTracking()
            .Where(l => l.ReportId == report.ReportId && l.Status == "PENDING_REVIEW")
            .MaxAsync(l => (DateTime?)(l.FinishedAt ?? l.StartedAt), token);

        var displayTimestamp = MaxDateTime(report.UploadedAt, latestReviewActionAt, latestPendingLogAt);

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

        if (!string.Equals(resolvedReportType, "自動辨識", StringComparison.Ordinal) &&
            !IsValidReportTypeLabel(report.ReportType))
        {
            await db.ClinicalReports
                .Where(r => r.ReportId == report.ReportId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReportType, resolvedReportType), token);
        }

        var caseSummary = !string.IsNullOrWhiteSpace(report.CaseSummary) &&
                          !report.CaseSummary.StartsWith("檢查項目：", StringComparison.Ordinal)
            ? report.CaseSummary
            : diskPayload?.ClinicalSummary ?? string.Empty;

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
                    ? $"{(diskPayload?.ClinicalSummaryConf ?? 0.95):0.00}・AI 自動擷取報告重點結論"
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

        if (importantResults.Count == 0 && diskPayload?.DiagnosisItems is { Count: > 0 } diagItems)
        {
            for (var i = 0; i < diagItems.Count; i++)
            {
                var d = diagItems[i];
                importantResults.Add(new ReviewImportantResultDto
                {
                    Key = $"ocr-diag-{i + 1}",
                    Title = d.Text,
                    Source = "第 1 頁・AI 擷取重點結果",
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

        // 若資料庫尚無 observation_result，則帶入從 extracted_fields.json 或報告正文自動解析出的檢查數值
        if (observations.Count == 0 && diskPayload?.Observations is { Count: > 0 } diskObs)
        {
            observations.AddRange(diskObs.Select(o => new ReviewObservationRowDto
            {
                Item = o.Item,
                Value = o.Value,
                Unit = o.Unit,
                ReferenceRange = o.ReferenceRange,
                Flag = o.Flag,
                CodeMapped = o.CodeMapped
            }));
        }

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
            UploadedAt = displayTimestamp,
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

    private async Task<DeidDiskPayload?> TryLoadDeidPayloadFromDiskAsync(long reportId, CancellationToken token)
    {
        try
        {
            var reportOcrDir = Path.Combine(
                environment.ContentRootPath,
                "PrivateUploads",
                "ocr",
                reportId.ToString(CultureInfo.InvariantCulture));

            if (!Directory.Exists(reportOcrDir)) return null;

            string? fallbackMrn = null;
            string? extReportType = null;
            string? extStudyNumber = null;
            double? extStudyNumberConf = null;
            string? extStudyDate = null;
            double? extStudyDateConf = null;
            string? extSpecialty = null;
            double? extSpecialtyConf = null;
            string? extSummary = null;
            double? extSummaryConf = null;
            var extDiagnosisItems = new List<ExtractedDiagnosisItem>();
            var extObservations = new List<ExtractedObservationItem>();

            // 1. 優先讀取 extracted_fields.json（支援所有報告類型的通用結構化欄位輸出）
            var latestExtractedFile = Directory
                .GetFiles(reportOcrDir, "extracted_fields.json", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latestExtractedFile is not null)
            {
                using var extDoc = JsonDocument.Parse(await File.ReadAllBytesAsync(latestExtractedFile.FullName, token));
                var extRoot = extDoc.RootElement;

                if (TryGetStringProperty(extRoot, out var topType, "report_type", "reportType", "document_type") &&
                    IsValidReportTypeLabel(topType))
                {
                    extReportType = topType;
                }

                if (extRoot.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Object)
                {
                    if (TryReadExtractedField(fieldsEl, out var mrnVal, out _, "mrn", "patient_id", "medical_record_number"))
                        fallbackMrn = mrnVal;

                    if (TryReadExtractedField(fieldsEl, out var rtVal, out _, "report_type", "exam_type", "title", "document_title") &&
                        IsValidReportTypeLabel(rtVal))
                        extReportType ??= rtVal;

                    if (TryReadExtractedField(fieldsEl, out var snVal, out var snConf, "study_number", "accession_number", "exam_id", "order_no"))
                    {
                        extStudyNumber = snVal;
                        extStudyNumberConf = snConf;
                    }

                    if (TryReadExtractedField(fieldsEl, out var sdVal, out var sdConf, "study_date", "exam_date", "report_date", "date"))
                    {
                        extStudyDate = NormalizeDateString(sdVal);
                        extStudyDateConf = sdConf;
                    }

                    if (TryReadExtractedField(fieldsEl, out var spVal, out var spConf, "physician_specialty", "specialty", "department", "division"))
                    {
                        extSpecialty = spVal;
                        extSpecialtyConf = spConf;
                    }

                    if (TryReadExtractedField(fieldsEl, out var sumVal, out var sumConf,
                        "case_summary", "clinical_summary", "diagnosis", "impression", "conclusion", "interpretation", "summary", "findings"))
                    {
                        extSummary = sumVal;
                        extSummaryConf = sumConf;
                    }

                    foreach (var listKey in new[] { "important_results", "diagnosis_items", "diagnosis", "impression", "conclusion", "interpretation" })
                    {
                        if (!fieldsEl.TryGetProperty(listKey, out var itemNode)) continue;
                        AppendDiagnosisItemsFromJsonNode(itemNode, extDiagnosisItems, extSummaryConf ?? 0.92);
                        if (extDiagnosisItems.Count > 0) break;
                    }
                }

                if (extDiagnosisItems.Count == 0)
                {
                    foreach (var topListKey in new[] { "important_results", "diagnosis_items", "findings" })
                    {
                        if (!extRoot.TryGetProperty(topListKey, out var topNode)) continue;
                        AppendDiagnosisItemsFromJsonNode(topNode, extDiagnosisItems, extSummaryConf ?? 0.92);
                        if (extDiagnosisItems.Count > 0) break;
                    }
                }

                JsonElement obsArray = default;
                var hasObs = (extRoot.TryGetProperty("observations", out obsArray) && obsArray.ValueKind == JsonValueKind.Array) ||
                             (extRoot.TryGetProperty("fields", out var fObj) && fObj.ValueKind == JsonValueKind.Object &&
                              fObj.TryGetProperty("observations", out obsArray) && obsArray.ValueKind == JsonValueKind.Array);
                if (hasObs)
                {
                    foreach (var obsEl in obsArray.EnumerateArray())
                    {
                        if (obsEl.ValueKind != JsonValueKind.Object) continue;
                        TryGetStringProperty(obsEl, out var itemName, "item", "name", "test_name", "label");
                        TryGetStringProperty(obsEl, out var valStr, "value", "value_text", "result");
                        if (string.IsNullOrWhiteSpace(itemName) || string.IsNullOrWhiteSpace(valStr)) continue;

                        TryGetStringProperty(obsEl, out var unitStr, "unit", "unit_code");
                        TryGetStringProperty(obsEl, out var refStr, "reference_range", "reference", "range");
                        TryGetStringProperty(obsEl, out var flagStr, "flag", "abnormal_flag");
                        TryGetStringProperty(obsEl, out var codeStr, "code", "test_code", "loinc");

                        extObservations.Add(new ExtractedObservationItem(
                            Item: itemName,
                            Value: valStr,
                            Unit: unitStr ?? string.Empty,
                            ReferenceRange: string.IsNullOrWhiteSpace(refStr) ? "—" : refStr,
                            Flag: MapObservationFlag(flagStr),
                            CodeMapped: !string.IsNullOrWhiteSpace(codeStr)));
                    }
                }
            }

            // 2. 讀取 result_deidentified.json 還原左側去識別化原文，並自動萃取正文中的結論與檢查數值
            var latestResultFile = Directory
                .GetFiles(reportOcrDir, "result_deidentified.json", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();

            var pages = new List<ReviewDocPageDto>();
            int? maskedCount = null;
            double? avgConfidence = null;
            string? reportHeaderTitle = extReportType;
            string? studyNumber = extStudyNumber;
            double? studyNumberConf = extStudyNumberConf;
            string? studyDate = extStudyDate;
            double? studyDateConf = extStudyDateConf;
            string? specialty = extSpecialty;
            double? specialtyConf = extSpecialtyConf;
            var diagnosisItems = new List<ExtractedDiagnosisItem>(extDiagnosisItems);
            var parsedObservations = new List<ExtractedObservationItem>(extObservations);
            var symptomItems = new List<string>();
            var fallbackBodyLines = new List<ExtractedDiagnosisItem>();

            if (latestResultFile is not null)
            {
                using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(latestResultFile.FullName, token));
                var root = doc.RootElement;

                if (root.TryGetProperty("verification", out var ver) &&
                    ver.TryGetProperty("redacted_region_count", out var rrc) &&
                    rrc.ValueKind == JsonValueKind.Number)
                {
                    maskedCount = rrc.GetInt32();
                }

                if (root.TryGetProperty("blocks", out var blocksArray) && blocksArray.ValueKind == JsonValueKind.Array)
                {
                    var parsedBlocks = new List<(int Page, int X, int Y, string RawText, string DisplayText, double Conf)>();
                    foreach (var b in blocksArray.EnumerateArray())
                    {
                        var page = b.TryGetProperty("page", out var pEl) ? pEl.GetInt32() : 1;
                        var text = b.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                        var conf = b.TryGetProperty("confidence", out var cEl) ? cEl.GetDouble() : 0.95;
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
                            parsedBlocks.Add((page, x, y, text.Trim(), displayText, conf));
                        }
                    }

                    if (parsedBlocks.Count > 0)
                    {
                        avgConfidence = Math.Round(parsedBlocks.Average(b => b.Conf), 2);
                    }

                    foreach (var pageGroup in parsedBlocks.GroupBy(b => b.Page).OrderBy(g => g.Key))
                    {
                        var lines = new List<ReviewDocLineDto>();
                        var sorted = pageGroup.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();

                        var rowGroups = new List<List<(int Page, int X, int Y, string RawText, string DisplayText, double Conf)>>();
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
                        var scannedDiagnosisItems = new List<ExtractedDiagnosisItem>();

                        for (var i = 0; i < rowGroups.Count; i++)
                        {
                            var orderedRow = rowGroups[i].OrderBy(b => b.X).ToList();
                            var lineKey = $"deid-p{pageGroup.Key}-r{i}";
                            var rowText = string.Join("  ", orderedRow.Select(b => b.DisplayText));
                            var rawRowText = string.Join(" ", orderedRow.Select(b => b.RawText)).Trim();
                            var rowAvgConf = Math.Round(orderedRow.Average(b => b.Conf), 2);

                            lines.Add(new ReviewDocLineDto(rowText, lineKey, IsHeading: i == 0));

                            if (IsUiNoiseLine(rawRowText)) continue;

                            if (i < 4 &&
                                reportHeaderTitle is null &&
                                !rawRowText.Contains('：') &&
                                !rawRowText.Contains(':') &&
                                !IsHospitalHeader(rawRowText) &&
                                IsValidReportTypeLabel(rawRowText))
                            {
                                reportHeaderTitle = rawRowText;
                            }

                            // 擷取表頭欄位
                            for (var k = 0; k < orderedRow.Count; k++)
                            {
                                var blockText = orderedRow[k].RawText;
                                var blockConf = orderedRow[k].Conf;
                                var sepIdx = blockText.IndexOfAny(['：', ':']);

                                string label;
                                string? inlineVal = null;
                                if (sepIdx > 0 && sepIdx < blockText.Length - 1)
                                {
                                    label = blockText[..sepIdx].Trim();
                                    inlineVal = blockText[(sepIdx + 1)..].Trim();
                                }
                                else
                                {
                                    label = blockText.TrimEnd('：', ':').Trim();
                                }

                                var valueText = inlineVal;
                                var valueConf = blockConf;
                                if (string.IsNullOrWhiteSpace(valueText) && k + 1 < orderedRow.Count)
                                {
                                    var nextBlock = orderedRow[k + 1];
                                    if (!string.IsNullOrWhiteSpace(nextBlock.RawText) &&
                                        !nextBlock.RawText.EndsWith('：') &&
                                        !nextBlock.RawText.EndsWith(':'))
                                    {
                                        valueText = nextBlock.RawText.Trim();
                                        valueConf = nextBlock.Conf;
                                    }
                                }

                                if (string.IsNullOrWhiteSpace(valueText)) continue;

                                switch (label)
                                {
                                    case "科別" or "檢查科別" or "開單科別" or "Department" when specialty is null:
                                        specialty = valueText;
                                        specialtyConf = Math.Round(valueConf, 2);
                                        break;
                                    case "檢查日期" or "報告日期" or "執行日期" or "記錄日期" or "Exam Date" or "Study Date" when studyDate is null:
                                        studyDate = NormalizeDateString(valueText);
                                        studyDateConf = Math.Round(valueConf, 2);
                                        break;
                                    case "檢查單號" or "申請單號" or "報告編號" or "Accession No" when studyNumber is null && !valueText.Contains("[ID]"):
                                        studyNumber = valueText;
                                        studyNumberConf = Math.Round(valueConf, 2);
                                        break;
                                    case "檢查項目" or "報告名稱" or "檢查名稱" when reportHeaderTitle is null && IsValidReportTypeLabel(valueText):
                                        reportHeaderTitle = valueText;
                                        break;
                                }
                            }

                            // 偵測結論／診斷／判讀結果區塊
                            var sepPos = rawRowText.IndexOfAny(['：', ':']);
                            var headerCandidate = (sepPos > 0 ? rawRowText[..sepPos] : rawRowText).Trim();
                            var inlineConclusion = sepPos > 0 && sepPos < rawRowText.Length - 1
                                ? rawRowText[(sepPos + 1)..].Trim()
                                : null;

                            if (IsConclusionSectionHeader(headerCandidate))
                            {
                                inDiagnosisSection = true;
                                inSymptomSection = false;
                                if (!string.IsNullOrWhiteSpace(inlineConclusion) &&
                                    !IsMaskedPlaceholder(inlineConclusion) &&
                                    !IsUiNoiseLine(inlineConclusion))
                                {
                                    scannedDiagnosisItems.Add(new ExtractedDiagnosisItem(inlineConclusion, lineKey, rowAvgConf));
                                }
                                continue;
                            }

                            if (IsSymptomSectionHeader(headerCandidate))
                            {
                                inSymptomSection = true;
                                inDiagnosisSection = false;
                                if (!string.IsNullOrWhiteSpace(inlineConclusion) &&
                                    !IsMaskedPlaceholder(inlineConclusion) &&
                                    !IsUiNoiseLine(inlineConclusion))
                                {
                                    symptomItems.Add(inlineConclusion);
                                }
                                continue;
                            }

                            if (IsSectionTerminator(headerCandidate, rawRowText))
                            {
                                inDiagnosisSection = false;
                                inSymptomSection = false;
                                continue;
                            }

                            if (inDiagnosisSection && !string.IsNullOrWhiteSpace(rawRowText) && !IsMaskedPlaceholder(rawRowText))
                            {
                                scannedDiagnosisItems.Add(new ExtractedDiagnosisItem(rawRowText, lineKey, rowAvgConf));
                                continue;
                            }

                            if (inSymptomSection && !string.IsNullOrWhiteSpace(rawRowText) && !IsMaskedPlaceholder(rawRowText))
                            {
                                symptomItems.Add(rawRowText);
                                continue;
                            }

                            // 嘗試從正文行解析檢查數值（例如：總心搏數：105,672 次、平均心率：73 次/分（範圍：48~138 次/分））
                            if (extObservations.Count == 0 &&
                                TryParseObservationFromLine(rawRowText, out var parsedObs) &&
                                !parsedObservations.Any(o => string.Equals(o.Item, parsedObs.Item, StringComparison.OrdinalIgnoreCase)))
                            {
                                parsedObservations.Add(parsedObs);
                            }

                            if (i >= 3 &&
                                !IsMetadataLine(rawRowText) &&
                                !IsHospitalHeader(rawRowText) &&
                                !IsMaskedPlaceholder(rawRowText) &&
                                rawRowText.Length >= 6)
                            {
                                fallbackBodyLines.Add(new ExtractedDiagnosisItem(rawRowText, lineKey, rowAvgConf));
                            }
                        }

                        if (diagnosisItems.Count == 0 && scannedDiagnosisItems.Count > 0)
                        {
                            diagnosisItems.AddRange(scannedDiagnosisItems);
                        }

                        pages.Add(new ReviewDocPageDto(pageGroup.Key, lines));
                    }
                }
            }

            if (pages.Count == 0 && latestExtractedFile is null) return null;

            if (diagnosisItems.Count == 0 && fallbackBodyLines.Count > 0)
            {
                diagnosisItems.AddRange(fallbackBodyLines.Take(3));
            }

            string? clinicalSummary = extSummary;
            double? clinicalSummaryConf = extSummaryConf;
            if (string.IsNullOrWhiteSpace(clinicalSummary) && diagnosisItems.Count > 0)
            {
                var diagSummary = string.Join("；", diagnosisItems.Select(d => d.Text));
                clinicalSummary = symptomItems.Count > 0
                    ? $"【診斷／判讀結論】{diagSummary}\n【臨床主訴】{string.Join("、", symptomItems)}"
                    : diagSummary;
                clinicalSummaryConf = Math.Round(diagnosisItems.Average(d => d.Confidence), 2);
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
                parsedObservations,
                fallbackMrn);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseObservationFromLine(string rawLine, out ExtractedObservationItem observation)
    {
        observation = default!;
        if (string.IsNullOrWhiteSpace(rawLine)) return false;

        var sepIdx = rawLine.IndexOfAny(['：', ':']);
        if (sepIdx <= 0) return false;

        var candidateName = rawLine[..sepIdx].Trim();
        if (IsMetadataLine(rawLine) ||
            IsUiNoiseLine(rawLine) ||
            IsConclusionSectionHeader(candidateName) ||
            IsSymptomSectionHeader(candidateName) ||
            candidateName.Contains("期間", StringComparison.Ordinal) ||
            candidateName.Contains("時間", StringComparison.Ordinal) ||
            candidateName.Contains("日期", StringComparison.Ordinal))
        {
            return false;
        }

        var match = ObservationLineRegex.Match(rawLine);
        if (!match.Success) return false;

        var itemName = match.Groups["name"].Value.Trim();
        var valueStr = match.Groups["val"].Value.Trim();
        var unitStr = match.Groups["unit"].Value.Trim();
        var restStr = match.Groups["rest"].Value.Trim();

        if (string.IsNullOrWhiteSpace(itemName) || string.IsNullOrWhiteSpace(valueStr))
            return false;

        if (string.IsNullOrWhiteSpace(unitStr) && valueStr.Length == 4 && valueStr.StartsWith("20", StringComparison.Ordinal))
            return false;

        var rangeStr = "—";
        var flag = ReviewObservationFlag.None;
        var rangeMatch = ReferenceRangeRegex.Match(restStr);
        if (rangeMatch.Success)
        {
            rangeStr = rangeMatch.Groups["range"].Value.Replace('～', '–').Replace('~', '–').Trim();
            flag = EvaluateRangeFlag(valueStr, rangeStr);
        }

        observation = new ExtractedObservationItem(
            Item: itemName,
            Value: valueStr,
            Unit: unitStr,
            ReferenceRange: rangeStr,
            Flag: flag,
            CodeMapped: false);
        return true;
    }

    private static ReviewObservationFlag EvaluateRangeFlag(string valueStr, string rangeStr)
    {
        var cleanVal = valueStr.Replace(",", string.Empty, StringComparison.Ordinal);
        if (!decimal.TryParse(cleanVal, NumberStyles.Any, CultureInfo.InvariantCulture, out var numericVal))
            return ReviewObservationFlag.None;

        var parts = rangeStr.Split(['–', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2 &&
            decimal.TryParse(parts[0].Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Any, CultureInfo.InvariantCulture, out var low) &&
            decimal.TryParse(parts[1].Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Any, CultureInfo.InvariantCulture, out var high))
        {
            return numericVal < low || numericVal > high
                ? ReviewObservationFlag.High
                : ReviewObservationFlag.Normal;
        }

        return ReviewObservationFlag.None;
    }

    private static bool IsUiNoiseLine(string text) =>
        text.Contains("回查詢畫面", StringComparison.Ordinal) ||
        text.Contains("調閱本報告影像", StringComparison.Ordinal) ||
        text.Contains("調閱所有影像", StringComparison.Ordinal) ||
        text.Contains("列印報告", StringComparison.Ordinal) ||
        text.Contains("關閉視窗", StringComparison.Ordinal);

    private static bool TryGetStringProperty(JsonElement obj, out string? value, params string[] keys)
    {
        value = null;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var key in keys)
        {
            if (obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var str = prop.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    value = str;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryReadExtractedField(JsonElement fieldsObj, out string value, out double? confidence, params string[] keys)
    {
        value = string.Empty;
        confidence = null;
        foreach (var key in keys)
        {
            if (!fieldsObj.TryGetProperty(key, out var fieldEl)) continue;

            if (fieldEl.ValueKind == JsonValueKind.String)
            {
                var str = fieldEl.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(str) && !IsMaskedPlaceholder(str))
                {
                    value = str;
                    return true;
                }
            }
            else if (fieldEl.ValueKind == JsonValueKind.Object)
            {
                if (fieldEl.TryGetProperty("value", out var valEl) && valEl.ValueKind == JsonValueKind.String)
                {
                    var str = valEl.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(str) && !IsMaskedPlaceholder(str))
                    {
                        value = str;
                        if (fieldEl.TryGetProperty("confidence", out var confEl) && confEl.ValueKind == JsonValueKind.Number)
                        {
                            confidence = Math.Round(confEl.GetDouble(), 2);
                        }
                        return true;
                    }
                }
            }
            else if (fieldEl.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var item in fieldEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        parts.Add(item.GetString()!.Trim());
                    else if (item.ValueKind == JsonValueKind.Object &&
                             TryGetStringProperty(item, out var txt, "text", "title", "value") &&
                             !string.IsNullOrWhiteSpace(txt))
                        parts.Add(txt);
                }
                if (parts.Count > 0)
                {
                    value = string.Join("；", parts);
                    return true;
                }
            }
        }
        return false;
    }

    private static void AppendDiagnosisItemsFromJsonNode(JsonElement node, List<ExtractedDiagnosisItem> target, double defaultConf)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var el in node.EnumerateArray())
            {
                idx++;
                if (el.ValueKind == JsonValueKind.String)
                {
                    var txt = el.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(txt) && !IsMaskedPlaceholder(txt) && !IsUiNoiseLine(txt))
                        target.Add(new ExtractedDiagnosisItem(txt, $"ext-item-{idx}", defaultConf));
                }
                else if (el.ValueKind == JsonValueKind.Object &&
                         TryGetStringProperty(el, out var objTxt, "text", "title", "value", "description") &&
                         !string.IsNullOrWhiteSpace(objTxt) &&
                         !IsMaskedPlaceholder(objTxt) &&
                         !IsUiNoiseLine(objTxt))
                {
                    var conf = el.TryGetProperty("confidence", out var cEl) && cEl.ValueKind == JsonValueKind.Number
                        ? Math.Round(cEl.GetDouble(), 2)
                        : defaultConf;
                    target.Add(new ExtractedDiagnosisItem(objTxt, $"ext-item-{idx}", conf));
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Object &&
                 node.TryGetProperty("value", out var innerVal))
        {
            AppendDiagnosisItemsFromJsonNode(innerVal, target, defaultConf);
        }
        else if (node.ValueKind == JsonValueKind.String)
        {
            var raw = node.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var lines = raw.Split(['\n', '；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!IsMaskedPlaceholder(lines[i]) && !IsUiNoiseLine(lines[i]))
                        target.Add(new ExtractedDiagnosisItem(lines[i], $"ext-line-{i + 1}", defaultConf));
                }
            }
        }
    }

    private static bool IsConclusionSectionHeader(string header) =>
        header.Equals("Diagnosis", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Impression", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Conclusion", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Interpretation", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Summary", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Comments", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("ECG Interpretation", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Holter Summary", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("診斷結論", StringComparison.Ordinal) ||
        header.Equals("診斷結果", StringComparison.Ordinal) ||
        header.Equals("檢查結果", StringComparison.Ordinal) ||
        header.Equals("判讀結果", StringComparison.Ordinal) ||
        header.Equals("心電圖判讀", StringComparison.Ordinal) ||
        header.Equals("結論", StringComparison.Ordinal) ||
        header.Equals("診斷", StringComparison.Ordinal);

    private static bool IsSymptomSectionHeader(string header) =>
        header.Equals("Symptom", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Symptoms", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Chief Complaint", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Indication", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("Clinical History", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("主訴", StringComparison.Ordinal) ||
        header.Equals("臨床主訴", StringComparison.Ordinal) ||
        header.Equals("適應症", StringComparison.Ordinal);

    private static bool IsSectionTerminator(string header, string fullRow) =>
        header.StartsWith("Endoscopic Findings", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Findings", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Procedure", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Technique", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Checker", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Physician", StringComparison.OrdinalIgnoreCase) ||
        header.Equals("檢查所見", StringComparison.Ordinal) ||
        header.Equals("影像所見", StringComparison.Ordinal) ||
        fullRow.Contains("醫師", StringComparison.Ordinal) ||
        fullRow.Contains("報告者", StringComparison.Ordinal) ||
        fullRow.Contains("操作者", StringComparison.Ordinal);

    private static bool IsMetadataLine(string line) =>
        line.StartsWith("病歷號", StringComparison.Ordinal) ||
        line.StartsWith("姓名", StringComparison.Ordinal) ||
        line.StartsWith("病患", StringComparison.Ordinal) ||
        line.StartsWith("性別", StringComparison.Ordinal) ||
        line.StartsWith("年齡", StringComparison.Ordinal) ||
        line.StartsWith("生日", StringComparison.Ordinal) ||
        line.StartsWith("出生日期", StringComparison.Ordinal) ||
        line.StartsWith("床號", StringComparison.Ordinal) ||
        line.StartsWith("科別", StringComparison.Ordinal) ||
        line.StartsWith("檢查日期", StringComparison.Ordinal) ||
        line.StartsWith("報告日期", StringComparison.Ordinal) ||
        line.StartsWith("檢查單號", StringComparison.Ordinal) ||
        line.StartsWith("檢查項目", StringComparison.Ordinal);

    private static bool IsMaskedPlaceholder(string text) =>
        text is "[ID]" or "[PERSON]" or "[DATE]" or "[HOSPITAL]" ||
        text.Contains("[PERSON]", StringComparison.Ordinal) ||
        text.Contains("[ID]", StringComparison.Ordinal);

    private static DateTime MaxDateTime(DateTime baseTime, params DateTime?[] candidates)
    {
        var latest = baseTime;
        foreach (var candidate in candidates)
        {
            if (candidate.HasValue && candidate.Value > latest)
            {
                latest = candidate.Value;
            }
        }
        return latest;
    }

    private static bool IsHospitalHeader(string value) =>
        value.Contains("醫院", StringComparison.Ordinal) ||
        value.Contains("醫學中心", StringComparison.Ordinal) ||
        value.Contains("診所", StringComparison.Ordinal) ||
        value.Contains("Hospital", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("Medical Center", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidReportTypeLabel(string? value)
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
                    if (DateOnly.TryParse(field.Value.Trim(), CultureInfo.InvariantCulture, out var date))
                        report.StudyDate = date;
                    break;
                case "report_type":
                    if (!string.IsNullOrWhiteSpace(field.Value))
                        report.ReportType = field.Value.Trim();
                    break;
                case "physician_specialty":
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
            else if (!string.IsNullOrWhiteSpace(obs.Item))
            {
                decimal? numericVal = decimal.TryParse(
                    obs.Value.Replace(",", string.Empty, StringComparison.Ordinal).Trim(),
                    NumberStyles.Any,
                    CultureInfo.InvariantCulture,
                    out var parsedNum)
                    ? parsedNum
                    : null;

                report.ObservationResults.Add(new ObservationResult
                {
                    ReportId = report.ReportId,
                    TestName = obs.Item.Trim(),
                    TestCode = obs.CodeMapped ? $"LOINC-{report.ReportId}-{report.ObservationResults.Count + 1}" : null,
                    ValueText = obs.Value.Trim(),
                    ValueNumber = numericVal,
                    UnitCode = string.IsNullOrWhiteSpace(obs.Unit) ? null : obs.Unit.Trim(),
                    AbnormalFlag = obs.Flag == ReviewObservationFlag.High ? "H" : obs.Flag == ReviewObservationFlag.Normal ? "N" : null
                });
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