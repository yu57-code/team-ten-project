using System.Globalization;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
    internal AutoAiStore? AiCandidates { get; init; }

    private const int ReviewerDraftSchema = 1;
    private const int ReviewerDecisionDraftSchema = 2;
    private const int MaxReviewerDraftBytes = 48 * 1024;
    private const string ObservationSourcePrefix = "ocr-observation:";
    private const string ObservationNumber = @"[-+]?(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?:\.[0-9]+)?";
    private const string ObservationUnit = @"(?:[0-9]+(?:\^[+-]?[0-9]+)?/)?[\p{L}%µμ°/][\p{L}\p{N}%µμ°/·×^.\-]*";
    private const string ObservationBounds = "(?<low>" + ObservationNumber + @")\s*[~～–—-]\s*(?<high>" + ObservationNumber + ")";
    private const string ObservationLimit = @"(?<comparison>[<>]=?|[≤≥])\s*(?<limit>" + ObservationNumber + ")";
    private const string ObservationResultText = @"陰性|陽性|未檢出|檢出|not[ \t]+detected|negative|positive|detected";
    private const RegexOptions ObservationRegexOptions = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;

    private static readonly Regex ObservationLine = new(
        @"^(?<item>[^:：\r\n]+)[:：]\s*(?<value>" + ObservationLimit + "|" + ObservationNumber + "|" +
        ObservationResultText + ")(?<tail>.*)$",
        ObservationRegexOptions);
    private static readonly Regex ObservationInlineRange = new(
        @"[（(]\s*(?:(?:範圍|參考值|參考範圍|Ref)\s*[:：]?\s*)?(?<range>" + ObservationBounds + "|" +
        ObservationLimit + @")\s*(?:" + ObservationUnit + @")?\s*[)）]", ObservationRegexOptions);
    private static readonly Regex ObservationRange = new("^" + ObservationBounds + "$", ObservationRegexOptions);
    private static readonly Regex ObservationSingleLimit = new("^" + ObservationLimit + "$", ObservationRegexOptions);
    private static readonly Regex ObservationUnitValue = new("^" + ObservationUnit + "$", ObservationRegexOptions);
    private static readonly Regex ObservationNumericValue = new("^" + ObservationNumber + "$", ObservationRegexOptions);
    private static readonly HashSet<string> ObservationMetadataLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "年齡", "歲數", "性別", "科別", "檢查科別", "開單科別", "床號", "病房", "檢查項目", "檢查名稱",
        "報告名稱", "報告編號", "申請單號", "檢查單號", "Age", "DOB", "Date of Birth", "MRN", "Patient ID",
        "Patient Name", "Accession No", "Accession No.", "Exam ID", "Order No", "Study Number", "Report Type", "Report Title",
        "Department", "Specialty", "Division", "Gender", "Sex", "Bed No", "ID", "Name", "Patient Number",
        "身分證", "身分證字號", "身份證", "身份證字號", "電話"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    internal sealed record ExtractedDiagnosisItem(string Text, string LineKey, double Confidence, bool HasMeasuredConfidence);
    private sealed record OcrBlock(int Page, int X, int Y, string RawText, string DisplayText, double? Confidence,
        string? BlockId, int[]? Bbox);
    private sealed record ObservationSourceLine(int Page, string Key, string Text);

    private static readonly HashSet<string> ConclusionHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Diagnosis", "Impression", "Conclusion", "Interpretation", "Summary", "Comments",
        "ECG Interpretation", "Holter Summary", "診斷結論", "診斷結果", "檢查結果", "判讀結果", "心電圖判讀", "結論", "診斷"
    };

    private static readonly HashSet<string> SymptomHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Symptom", "Symptoms", "Chief Complaint", "Indication", "Clinical History", "主訴", "臨床主訴", "適應症"
    };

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
        string Comment,
        string? ReviewedSummary = null);

    internal sealed record ReviewerDraftResult(string Key, string Title, bool Confirmed, bool Rejected = false,
        string? ReviewedTitle = null, bool EvidenceReviewed = false, string? SourceBinding = null, ReviewerDraftSource? Source = null);
    internal sealed record ReviewerDraftObservation(string Item, string Unit, string Value, bool CodeMapped, string? Key = null,
        bool Confirmed = false, bool Rejected = false, string? ReviewedValue = null, string? SourceBinding = null,
        ReviewerDraftSource? Source = null);
    internal sealed record ReviewerDraftSource(string? MeasurementKey, int? Page, string? LineKey, string? Original);

    internal sealed record DeidDiskPayload(
        List<ReviewDocPageDto> Pages,
        int? MaskedCount,
        double? OcrQuality,
        string? ReportHeaderTitle,
        double? ReportHeaderConfidence,
        int? ReportHeaderPage,
        string? StudyNumber,
        double? StudyNumberConf,
        int? StudyNumberPage,
        string? StudyDate,
        double? StudyDateConf,
        int? StudyDatePage,
        string? Specialty,
        double? SpecialtyConf,
        int? SpecialtyPage,
        string? ClinicalSummary,
        double? ClinicalSummaryConf,
        List<ExtractedDiagnosisItem> DiagnosisItems,
        string? FallbackMrn)
    {
        internal IReadOnlyDictionary<(int Page, string BlockId), ReviewOcrSourceDto> OcrSources { get; init; } =
            new Dictionary<(int, string), ReviewOcrSourceDto>();
    }

    /// <summary>動態取得系統目前累積的所有不重複報告類型（含基礎預設與資料庫／OCR 已辨識出的新類型）。</summary>
    public async Task<IReadOnlyList<string>> GetKnownReportTypesAsync(CancellationToken token)
    {
        var result = await ReadReportTypeCatalogAsync(token);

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

    private async Task<List<string>> ReadReportTypeCatalogAsync(CancellationToken token)
    {
        var result = new List<string>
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

        foreach (var raw in dbTypes)
        {
            var cleaned = raw.Trim();
            if (IsValidReportTypeLabel(cleaned) && !result.Contains(cleaned, StringComparer.Ordinal))
            {
                result.Add(cleaned);
            }
        }

        return result;
    }

    internal sealed class PendingReviewTime
    {
        public required ClinicalReport Report { get; init; }
        public DateTime EffectiveAt { get; init; }
    }

    internal static IQueryable<PendingReviewTime> WithPendingReviewTime(IQueryable<ClinicalReport> reports,
        IQueryable<ReviewRecord> reviews, IQueryable<ProcessingLog> logs) =>
        from report in reports
        let reviewedAt = reviews
            .Where(review => review.ReportId == report.ReportId &&
                (review.ReviewStatus == "APPROVED" || review.ReviewStatus == "CONFIRMED" ||
                 review.ReviewStatus == "RETURNED_TO_EXCEPTION" || review.ReviewStatus == "EXCEPTION_UNRESOLVABLE" ||
                 review.ReviewStatus == "MRN_CORRECTION_SAVED" || review.ReviewStatus == "MRN_REVALIDATION_PASSED" ||
                 review.ReviewStatus == "MRN_REVALIDATION_FAILED"))
            .Max(review => review.ReviewedAt) ?? report.UploadedAt
        let pendingAt = logs
            .Where(log => log.ReportId == report.ReportId && log.Status == "PENDING_REVIEW")
            .Max(log => (DateTime?)(log.FinishedAt ?? log.StartedAt)) ?? report.UploadedAt
        let lastActivity = reviewedAt > pendingAt ? reviewedAt : pendingAt
        select new PendingReviewTime
        {
            Report = report,
            EffectiveAt = report.UploadedAt > lastActivity ? report.UploadedAt : lastActivity
        };

    private IQueryable<PendingReviewTime> WithPendingReviewTime(IQueryable<ClinicalReport> reports) =>
        WithPendingReviewTime(reports, db.ReviewRecords, db.ProcessingLogs);

    private IOrderedQueryable<PendingReviewTime> OrderPendingReviews(IQueryable<ClinicalReport> reports) =>
        WithPendingReviewTime(reports).OrderByDescending(row => row.EffectiveAt)
            .ThenByDescending(row => row.Report.ReportId);

    /// <summary>取得所有待覆核病例 ID 清單（依最近處置時間新到舊）。</summary>
    public async Task<IReadOnlyList<string>> GetPendingReviewIdsAsync(CancellationToken token)
    {
        var ids = await OrderPendingReviews(db.ClinicalReports.AsNoTracking()
                .Where(r => !r.IsDeleted && r.ProcessingStatus == "PENDING_REVIEW"))
            .Select(row => row.Report.ReportId)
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
        var required = BuildReviewerRequiredFields(payload, fields.Fields, []);
        return (payload.DiagnosisItems.Count,
            HasLowSummaryConfidence(required.Select(field => field.Confidence).Concat(payload.DiagnosisItems
                .Select(item => item.HasMeasuredConfidence ? (double?)item.Confidence : null))));
    }

    internal static bool HasLowSummaryConfidence(IEnumerable<double?> values) =>
        values.Any(value => value is >= 0 and < 0.85);

    internal static List<ReviewObservationRowDto> ProjectReviewerObservations(IEnumerable<ReviewDocPageDto> pages,
        Guid ocrAttemptId, IReadOnlyCollection<ObservationResult> stored, byte[]? verifiedManifest = null)
    {
        var pageGroups = pages.Select(page => page.Lines
            .Where(line => line.Key is not null && !line.IsPlaceholder && line.Text.Length <= 350)
            .Select(line => new ObservationSourceLine(page.Number, line.Key!, line.Text.Trim().Replace('−', '-'))).ToArray())
            .ToArray();
        var structured = ReadStructuredObservations(verifiedManifest, pageGroups.SelectMany(page => page).ToArray(), ocrAttemptId);
        var sources = new List<ReviewObservationRowDto>();
        foreach (var page in pageGroups)
        {
            var skipSection = false;
            foreach (var line in page)
            {
                var header = SplitOcrLabel(line.Text).Label;
                var firstColumn = line.Text.Split("  ", 2, StringSplitOptions.TrimEntries)[0];
                var startsSection = ConclusionHeaders.Contains(header) || SymptomHeaders.Contains(header) ||
                    ConclusionHeaders.Contains(firstColumn) || SymptomHeaders.Contains(firstColumn);
                var endsSection = IsSectionTerminator(header, line.Text);
                if (startsSection) skipSection = true;
                else if (endsSection) skipSection = false;

                if (structured.TryGetValue(line.Key, out var verifiedRow))
                    sources.Add(verifiedRow);
                else if (!skipSection && !endsSection && IsOcrFieldValue(line.Text) &&
                    ReadObservationFromText(line, ocrAttemptId) is { } textRow)
                    sources.Add(textRow);
            }
        }

        return MatchReviewerObservations(sources, stored).Select(row => WithStoredCode(row.Source, row.Entity)).ToList();
    }

    private static Dictionary<string, ReviewObservationRowDto> ReadStructuredObservations(byte[]? verifiedManifest,
        IReadOnlyList<ObservationSourceLine> lines, Guid ocrAttemptId)
    {
        var rows = new Dictionary<string, ReviewObservationRowDto>(StringComparer.Ordinal);
        if (verifiedManifest is null) return rows;
        using var document = JsonDocument.Parse(verifiedManifest);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return rows;
        var root = document.RootElement;
        if (!root.TryGetProperty("observations", out var observations) || observations.ValueKind != JsonValueKind.Array)
        {
            if (!root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object ||
                !fields.TryGetProperty("observations", out observations) || observations.ValueKind != JsonValueKind.Array)
                return rows;
        }

        foreach (var observation in observations.EnumerateArray().Take(512))
        {
            if (observation.ValueKind != JsonValueKind.Object) continue;
            var item = ReadObservationString(observation, "item", "name", "test_name", "label");
            var value = ReadObservationString(observation, "value", "value_text", "result");
            var unit = ReadObservationString(observation, "unit", "unit_code") ?? string.Empty;
            if (unit is "—" or "-") unit = string.Empty;
            var reference = ReadObservationString(observation, "reference_range", "reference", "range") ?? "—";
            var flag = MapObservationFlag(ReadObservationString(observation, "flag", "abnormal_flag"));
            if (item is null || !IsObservationLabel(item) || !IsValidReviewedObservationValue(value) ||
                unit.Length > 40 || unit.Any(char.IsControl) || (unit.Length != 0 && !IsOcrFieldValue(unit)) ||
                reference.Length > 150 || reference.Any(char.IsControl) ||
                (reference != "—" && !IsOcrFieldValue(reference))) continue;

            var lineKey = ReadObservationString(observation, "source_line_key", "sourceLineKey", "line_key", "lineKey");
            int? page = null;
            foreach (var pageKey in new[] { "source_page", "sourcePage", "page" })
                if (page is null && observation.TryGetProperty(pageKey, out var sourcePage) &&
                    sourcePage.ValueKind == JsonValueKind.Number && sourcePage.TryGetInt32(out var pageNumber))
                    page = pageNumber;
            var matching = lines.Where(line => (lineKey is null || line.Key == lineKey) &&
                (page is null || line.Page == page) && IsOcrFieldValue(line.Text) &&
                MatchesObservationText(line.Text, item, value!)).Take(2).ToArray();
            if (matching.Length != 1) continue;
            var line = matching[0];
            rows.TryAdd(line.Key, CreateObservation(line, ocrAttemptId, item, value!, unit, reference, flag));
        }
        return rows;
    }

    private static string? ReadObservationString(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
            if (element.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
                field.GetString()?.Trim() is { Length: > 0 } value)
                return value;
        return null;
    }

    private static bool MatchesObservationText(string text, string item, string value)
    {
        if (!text.StartsWith(item, StringComparison.OrdinalIgnoreCase) || text.Length == item.Length ||
            (text[item.Length] is not (':' or '：') && !char.IsWhiteSpace(text[item.Length]))) return false;
        var body = text[item.Length..].TrimStart(' ', '\t', ':', '：');
        var expected = NormalizeObservationEvidence(value);
        if (!expected.Any(char.IsAsciiDigit))
            return body.StartsWith(value, StringComparison.OrdinalIgnoreCase) &&
                (body.Length == value.Length || !char.IsLetterOrDigit(body[value.Length]));
        var content = NormalizeObservationEvidence(body);
        return content.StartsWith(expected, StringComparison.OrdinalIgnoreCase) &&
            (content.Length == expected.Length || (!char.IsAsciiDigit(content[expected.Length]) &&
                content[expected.Length] is not ('.' or ',')));
    }

    private static string NormalizeObservationEvidence(string text) =>
        string.Concat(text.Where(character => !char.IsWhiteSpace(character)))
            .Replace('−', '-').Replace('＜', '<').Replace('＞', '>')
            .Replace("≤", "<=", StringComparison.Ordinal).Replace("≥", ">=", StringComparison.Ordinal);

    private static ReviewObservationRowDto? ReadObservationFromText(ObservationSourceLine line, Guid ocrAttemptId)
    {
        var text = line.Text.Replace('＜', '<').Replace('＞', '>');
        var columns = text.Split("  ", 2, StringSplitOptions.TrimEntries);
        var table = columns.Length == 2 && !columns[0].Contains(':') && !columns[0].Contains('：')
            ? ObservationLine.Match($"{columns[0]}: {columns[1]}") : Match.Empty;
        var fromTable = table.Success;
        var match = fromTable ? table : ObservationLine.Match(text);
        if (!match.Success) return null;
        var item = match.Groups["item"].Value.Trim();
        var value = match.Groups["value"].Value;
        var rawTail = match.Groups["tail"].Value;
        var tail = match.Groups["tail"].Value.TrimStart();
        var number = ParseObservationNumber(value);
        if (!IsObservationLabel(item) || !IsValidReviewedObservationValue(value) ||
            (value.Any(char.IsAsciiDigit) && number is null && !match.Groups["comparison"].Success) ||
            (!value.Any(char.IsAsciiDigit) && rawTail.Length > 0 && char.IsLetterOrDigit(rawTail[0])) ||
            (tail.Length > 1 && tail[0] is '.' or ',' && char.IsAsciiDigit(tail[1]))) return null;
        var range = ObservationInlineRange.Match(tail);
        var reference = range.Success ? range.Groups["range"].Value : "—";
        if (range.Groups["low"].Success && ReadObservationRange(reference) is not { Low: not null, High: not null })
            return null;

        var tokens = tail.Split([' ', '\t', '（', '(', '，', ',', '、', '；', ';'], 3, StringSplitOptions.RemoveEmptyEntries);
        var first = tail.StartsWith('（') || tail.StartsWith('(') ? string.Empty : tokens.FirstOrDefault() ?? string.Empty;
        var flag = MapObservationFlag(first);
        var unit = flag == ReviewObservationFlag.None && first.Length <= 40 && ObservationUnitValue.IsMatch(first)
            ? first : string.Empty;
        if (unit.Length > 0 && tokens.Length > 1) flag = MapObservationFlag(tokens[1]);
        if (flag == ReviewObservationFlag.None && range.Success)
            flag = MapObservationFlag(tail[(range.Index + range.Length)..].Trim());
        if (unit.Length == 0 && ((value.Length == 4 && number is >= 1900 and <= 2099) ||
            (fromTable && !range.Success && number is not null))) return null;

        return CreateObservation(line, ocrAttemptId, item, value, unit, reference, flag);
    }

    private static bool IsObservationLabel(string item) =>
        item.Length is >= 2 and <= 80 && item.Any(char.IsLetter) && !item.Any(char.IsControl) && IsOcrFieldValue(item) &&
        !ObservationMetadataLabels.Contains(item) && !ConclusionHeaders.Contains(item) && !SymptomHeaders.Contains(item) &&
        !IsStudyDateLabel(item) && !IsSectionTerminator(item, item) &&
        !item.StartsWith("病歷", StringComparison.Ordinal) && !item.StartsWith("姓名", StringComparison.Ordinal) &&
        !item.StartsWith("病患", StringComparison.Ordinal) && !item.StartsWith("出生", StringComparison.Ordinal) &&
        !item.Contains("日期", StringComparison.Ordinal) && !item.Contains("時間", StringComparison.Ordinal) &&
        !item.Contains("期間", StringComparison.Ordinal);

    private static ReviewObservationRowDto CreateObservation(ObservationSourceLine line, Guid attempt, string item,
        string value, string unit, string reference, ReviewObservationFlag flag)
    {
        var bounds = ReadObservationRange(reference);
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line.Text)));
        return new()
        {
            Key = $"{ObservationSourcePrefix}{attempt:N}:{line.Key}:{sourceHash}",
            SourcePage = line.Page, SourceLineKey = line.Key, Item = item, Value = value, Unit = unit,
            ReferenceRange = FormatObservationRange(reference, bounds),
            Flag = flag == ReviewObservationFlag.None ? CompareObservationRange(ParseObservationNumber(value), bounds) : flag
        };
    }

    // Source keys bind both the OCR attempt and the exact published row. Older rows without source keys can
    // only be adopted when the verified report and the database each have a single matching item and unit.
    private static IEnumerable<(ReviewObservationRowDto Source, ObservationResult? Entity)> MatchReviewerObservations(
        IReadOnlyCollection<ReviewObservationRowDto> sources, IReadOnlyCollection<ObservationResult> stored)
    {
        var keyed = stored.Where(row => row.SourceLocation?.StartsWith(ObservationSourcePrefix, StringComparison.Ordinal) == true)
            .ToLookup(row => row.SourceLocation, StringComparer.Ordinal);
        var legacy = stored.Where(row => row.SourceLocation?.StartsWith(ObservationSourcePrefix, StringComparison.Ordinal) != true)
            .ToLookup(row => ObservationNameAndUnit(row.TestName, row.UnitCode));
        var sourceCounts = sources.ToLookup(row => ObservationNameAndUnit(row.Item, row.Unit));
        foreach (var source in sources)
        {
            var matchKey = ObservationNameAndUnit(source.Item, source.Unit);
            var exact = keyed[source.Key];
            if (exact.Count() == 1 && string.Equals(exact.First().TestName?.Trim(), source.Item, StringComparison.OrdinalIgnoreCase))
                yield return (source, exact.First());
            else if (!exact.Any() && sourceCounts[matchKey].Count() == 1 && legacy[matchKey].Count() == 1)
                yield return (source, legacy[matchKey].First());
            else
                yield return (source, null);
        }
    }

    private static (string Name, string Unit) ObservationNameAndUnit(string? name, string? unit) =>
        (name?.Trim().ToUpperInvariant() ?? string.Empty, unit?.Trim().ToUpperInvariant() ?? string.Empty);

    private static ReviewObservationRowDto WithStoredCode(ReviewObservationRowDto row, ObservationResult? entity)
    {
        var code = entity?.TestCode;
        var system = entity?.CodingSystem;
        if (string.IsNullOrWhiteSpace(code) || code.StartsWith("LOINC-", StringComparison.OrdinalIgnoreCase))
            return row with { CodeMapped = false, TestCode = null, CodingSystem = null };
        if (string.Equals(system, "LOINC", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(system, "https://loinc.org", StringComparison.OrdinalIgnoreCase))
            system = "http://loinc.org";
        if (!Uri.TryCreate(system, UriKind.Absolute, out _))
            return row with { CodeMapped = false, TestCode = null, CodingSystem = null };
        return row with { CodeMapped = true, TestCode = code, CodingSystem = system };
    }

    private static bool SameObservationSource(ReviewObservationRowDto submitted, ReviewObservationRowDto source) =>
        submitted.Key == source.Key && submitted.SourcePage == source.SourcePage &&
        submitted.SourceLineKey == source.SourceLineKey && submitted.Item == source.Item &&
        submitted.Unit == source.Unit && submitted.ReferenceRange == source.ReferenceRange &&
        submitted.Flag == source.Flag && submitted.CodeMapped == source.CodeMapped &&
        submitted.TestCode == source.TestCode && submitted.CodingSystem == source.CodingSystem &&
        submitted.ProjectionOnly == source.ProjectionOnly && submitted.MeasurementKey == source.MeasurementKey &&
        submitted.OriginalValue == source.OriginalValue;

    internal static bool TryApplyReviewerObservations(ClinicalReport report, List<ReviewObservationRowDto> current,
        List<ReviewObservationRowDto> submitted, out List<ReviewObservationRowDto> reviewed)
    {
        reviewed = [];
        if (current.Count != submitted.Count || current.Any(row => row.Key is null || row.ProjectionOnly) ||
            submitted.Any(row => row.ProjectionOnly) ||
            current.Select(row => row.Key).Distinct(StringComparer.Ordinal).Count() != current.Count ||
            submitted.Zip(current).Any(pair => !SameObservationSource(pair.First, pair.Second) ||
                !IsValidReviewedObservationValue(pair.First.Value))) return false;

        var matches = MatchReviewerObservations(current, report.ObservationResults.ToArray()).ToArray();
        if (matches.Count(row => row.Entity is not null) != report.ObservationResults.Count ||
            matches.Any(row => !SameObservationSource(row.Source, WithStoredCode(row.Source, row.Entity))))
            return false;

        foreach (var (match, edited) in matches.Zip(submitted))
            reviewed.Add(WriteReviewedObservation(report, match.Source, edited, match.Entity));
        return true;
    }

    internal static bool TryApplyApprovedObservations(ClinicalReport report, List<ReviewObservationRowDto> current,
        ReviewerDecisionPolicy.Approval approval, out List<ReviewObservationRowDto> reviewed)
    {
        reviewed = [];
        var matches = MatchReviewerObservations(current, report.ObservationResults.ToArray()).ToArray();
        var existing = matches.Where(match => match.Entity is not null).ToArray();
        if (existing.Length != report.ObservationResults.Count ||
            existing.Select(match => match.Entity).Distinct().Count() != existing.Length ||
            existing.Where(match => match.Source.MeasurementKey is not null)
                .GroupBy(match => match.Source.MeasurementKey).Any(group => group.Skip(1).Any()))
            return false;

        var selections = new List<(ReviewObservationRowDto Source, ReviewObservationRowDto Edited, ObservationResult? Entity)>();
        foreach (var edited in approval.Observations)
        {
            var matched = matches.Where(match => match.Source.Key == edited.Key).Take(2).ToArray();
            if (matched.Length != 1 || edited.Rejected || !edited.Confirmed ||
                !SameObservationSource(edited, WithStoredCode(matched[0].Source, matched[0].Entity))) return false;
            var match = matched[0];
            var entity = match.Entity ?? (edited.MeasurementKey is { } key
                ? existing.SingleOrDefault(entry => entry.Source.MeasurementKey == key).Entity : null);
            if (entity is not null && match.Entity is null &&
                (!ReviewerMeasurementProjection.SameUnit(entity.UnitCode ?? "", edited.Unit) ||
                    !SameObservationSource(edited, WithStoredCode(match.Source, entity)))) return false;
            selections.Add((match.Source, edited, entity));
        }
        if (selections.Where(selection => selection.Entity is not null).GroupBy(selection => selection.Entity)
            .Any(group => group.Skip(1).Any())) return false;

        foreach (var selection in selections)
            reviewed.Add(WriteReviewedObservation(report, selection.Source, selection.Edited, selection.Entity));
        return true;
    }

    private static ReviewObservationRowDto WriteReviewedObservation(ClinicalReport report, ReviewObservationRowDto source,
        ReviewObservationRowDto edited, ObservationResult? existing)
    {
        var entity = existing ?? new ObservationResult { ReportId = report.ReportId, TestName = source.Item };
        entity.SourceLocation = string.IsNullOrWhiteSpace(entity.SourceLocation) ? source.Key : entity.SourceLocation;
        entity.UnitCode = string.IsNullOrEmpty(source.Unit) ? null : source.Unit;
        entity.ValueText = edited.Value.Trim();
        entity.ValueNumber = ParseObservationNumber(entity.ValueText);
        var bounds = ReadObservationRange(source.ReferenceRange);
        if (bounds.Low is not null || bounds.High is not null)
        {
            entity.ReferenceLow = bounds.Low;
            entity.ReferenceHigh = bounds.High;
        }
        var flag = RecalculateObservationFlag(source, entity.ValueText, bounds);
        entity.AbnormalFlag = flag switch
        {
            ReviewObservationFlag.High => "H",
            ReviewObservationFlag.Low => "L",
            ReviewObservationFlag.Normal => "N",
            _ => null
        };
        if (existing is null) report.ObservationResults.Add(entity);
        return edited with { Value = entity.ValueText, Flag = flag };
    }

    private static bool IsValidReviewedObservationValue(string? value) =>
        value is not null && value.Length <= 1000 && !value.Any(char.IsControl) && IsOcrFieldValue(value);

    private static decimal? ParseObservationNumber(string text) =>
        ObservationNumericValue.IsMatch(text) &&
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out var value) &&
        value is > -1_000_000_000_000m and < 1_000_000_000_000m && decimal.Round(value, 6) == value ? value : null;

    private static (decimal? Low, decimal? High, bool Exclusive) ReadObservationRange(string text)
    {
        text = text.Trim().Replace('−', '-');
        var range = ObservationRange.Match(text);
        if (range.Success)
        {
            var low = ParseObservationNumber(range.Groups["low"].Value);
            var high = ParseObservationNumber(range.Groups["high"].Value);
            return low is not null && high is not null && low <= high ? (low, high, false) : (null, null, false);
        }
        var single = ObservationSingleLimit.Match(text);
        if (!single.Success || ParseObservationNumber(single.Groups["limit"].Value) is not { } limit)
            return (null, null, false);

        return single.Groups["comparison"].Value switch
        {
            ">" => (limit, null, true),
            ">=" or "≥" => (limit, null, false),
            "<" => (null, limit, true),
            _ => (null, limit, false)
        };
    }

    private static string FormatObservationRange(string original, (decimal? Low, decimal? High, bool Exclusive) bounds) =>
        bounds switch
        {
            ({ } low, { } high, _) when low <= high => FormattableString.Invariant($"{low:G29}–{high:G29}"),
            ({ } low, null, true) => FormattableString.Invariant($"> {low:G29}"),
            ({ } low, null, false) => FormattableString.Invariant($"≥ {low:G29}"),
            (null, { } high, true) => FormattableString.Invariant($"< {high:G29}"),
            (null, { } high, false) => FormattableString.Invariant($"≤ {high:G29}"),
            _ => original
        };

    private static ReviewObservationFlag RecalculateObservationFlag(ReviewObservationRowDto source, string value,
        (decimal? Low, decimal? High, bool Exclusive) bounds) =>
        value.Trim() == source.Value.Trim() || (bounds.Low is null && bounds.High is null) ? source.Flag :
            CompareObservationRange(ParseObservationNumber(value.Trim()), bounds);

    private static ReviewObservationFlag CompareObservationRange(decimal? value,
        (decimal? Low, decimal? High, bool Exclusive) bounds)
    {
        if (value is not { } number || (bounds.Low is null && bounds.High is null) || bounds.Low > bounds.High)
            return ReviewObservationFlag.None;
        if (bounds.Low is { } low && (number < low || (bounds.Exclusive && number == low)))
            return ReviewObservationFlag.Low;
        if (bounds.High is { } high && (number > high || (bounds.Exclusive && number == high)))
            return ReviewObservationFlag.High;
        return ReviewObservationFlag.Normal;
    }

    private static double? CandidateConfidence(ReviewFieldDto field) =>
        field.Candidates.Count == 1 ? field.Candidates[0].Confidence : null;

    private static ReviewFieldCandidateDto? MatchingStudyDate(DeidDiskPayload payload, ReviewFieldDto date) =>
        date.Candidates.Count == 1 && date.Candidates[0].Value == payload.StudyDate ? date.Candidates[0] : null;

    private async Task<IReadOnlyList<PendingReviewSummaryDto>> ReadPendingSummariesAsync(
        IQueryable<ClinicalReport> reports, CancellationToken token,
        IReadOnlyDictionary<long, (int Count, bool LowConfidence)>? metrics = null)
    {
        var items = await OrderPendingReviews(reports)
            .Select(row => new
            {
                row.Report.ReportId,
                Mrn = row.Report.Patient != null ? row.Report.Patient.Mrn : null,
                row.Report.ReportType,
                row.Report.PhysicianSpecialty,
                row.EffectiveAt,
                ResultCount = metrics == null ? row.Report.CaseResults.Count : 0,
                HasLowConfidence = metrics == null && row.Report.CaseResults.Any(cr => cr.ConfidenceScore != null && cr.ConfidenceScore < 0.85m)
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
                    UploadedAt: r.EffectiveAt,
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
        var payload = await TryLoadDeidPayloadFromDiskAsync(id, token, publication.Manifest, includeOcrSources: true);
        if (payload is null || payload.Pages.Count == 0) return null;
        var effectiveAt = await WithPendingReviewTime(reviewService.ReviewerPendingReports(scope, actor)
                .Where(row => row.ReportId == id))
            .Select(row => (DateTime?)row.EffectiveAt).SingleOrDefaultAsync(token);
        if (effectiveAt is null) return null;
        var draftRecord = await db.ReviewRecords.AsNoTracking().Where(record => record.ReportId == id &&
                record.ReviewerId == actor.UserId && record.ReviewStatus == "DRAFT_SAVED")
            .OrderByDescending(record => record.DataVersion).ThenByDescending(record => record.ReviewId)
            .Select(record => new { record.DataVersion, record.ReviewComment }).FirstOrDefaultAsync(token);
        var fieldEvidence = await reviewService.GetFieldsAsync(id, token);
        if (fieldEvidence.Data is null || publication.OcrAttemptId == Guid.Empty ||
            fieldEvidence.Data.OcrAttemptId != publication.OcrAttemptId) return null;
        var reportTypeOptions = await ReadReportTypeCatalogAsync(token);
        var fields = BuildReviewerRequiredFields(payload, publication.FormalFields ?? fieldEvidence.Data.Fields, reportTypeOptions);
        var reportType = fields.Single(field => field.Key == "reportType");
        var fieldSourceVersion = ReviewService.CreateFieldSourceVersion(publication.Version, fieldEvidence.Data);
        var storedObservations = await db.ObservationResults.AsNoTracking()
            .Where(observation => observation.ReportId == id).ToListAsync(token);
        var observations = ProjectReviewerObservations(payload.Pages, publication.OcrAttemptId, storedObservations, publication.Manifest);
        var requiresAiCandidate = await db.ProcessingLogs.AsNoTracking().AnyAsync(log => log.ReportId == id &&
            log.Status.StartsWith("AI_DONE_"), token);
        var aiCandidate = requiresAiCandidate && AiCandidates is not null
            ? await AiCandidates.ReadCandidateAsync(id, actor.UserId, publication, token) : null;
        if (requiresAiCandidate && aiCandidate is null) return null;

        var detail = new CaseReviewDetailDto
        {
            CaseId = id.ToString(CultureInfo.InvariantCulture), PublicationVersion = publication.Version,
            FieldSourceVersion = fieldSourceVersion,
            OcrAttemptId = fieldEvidence.Data.OcrAttemptId,
            MaskedMrn = "未綁定病歷號", UploadedAt = effectiveAt.Value,
            ReportType = ResolveReportType(reportType.Value, null), Pages = payload.Pages,
            ReportTypeConfidence = reportType.Confidence,
            Version = await CurrentReviewerVersionAsync(id, token),
            OcrQuality = payload.OcrQuality, MaskedCount = payload.MaskedCount, RequiredFields = fields,
            Observations = observations,
            Comment = string.Empty,
            ImportantResults = payload.DiagnosisItems.Select(item => new ReviewImportantResultDto
            {
                Key = $"ocr-diag-{item.LineKey}", Title = item.Text, Source = $"第 {ParsePage(item.LineKey)} 頁・OCR 診斷結論",
                Significance = ReviewSignificance.Significant, Confidence = item.Confidence,
                SourcePage = ParsePage(item.LineKey), SourceLineKey = item.LineKey
            }).ToList()
        };
        var ocrSources = new ReviewerOcrSourceIndex(publication.Version, publication.OcrAttemptId, payload.OcrSources);
        detail.SummaryEvidence = ocrSources;
        // The protected automatic candidate can only be created after verified synthetic consent.
        detail.DevelopmentManualReview = DevelopmentManualReviewEnabled(environment, configuration, aiCandidate is not null);
        var (filterNonMeasurements, omitAnthropometrics) =
            CandidateFilters(aiCandidate?.PromptVersion, detail.ReportType, storedObservations.Count);
        if (omitAnthropometrics) detail.Observations.RemoveAll(row => IsAnthropometric(row.Item));
        var measurements = ProjectOcrMeasurements(detail, ocrSources, omitAnthropometrics);
        if (aiCandidate is not null) ProjectAiCandidate(detail, aiCandidate.Candidate, ocrSources, measurements,
            filterNonMeasurements, omitAnthropometrics);
        foreach (var item in detail.ImportantResults) item.OriginalTitle = item.Title;
        foreach (var row in detail.Observations) row.OriginalValue = row.Value;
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
        if (detail.ReviewDraftVerified && ReviewerDecisionPolicy.UsesWorkflow(detail))
        {
            detail.ApprovalBlocks = EvaluateReviewerApproval(detail, detail, out var approval);
            if (approval is not null)
                foreach (var (key, sources) in approval.FindingWarningSources)
                    detail.ManualReviewFindingSources.Add(key, SourceGroup(sources));
            foreach (var warning in approval?.Warnings ?? [])
                detail.AiSuggestions.Add(new(warning.FieldKey == "case_summary" ? "開發摘要覆核警告" : "開發人工覆核警告", warning.Message,
                    warning.RowKey is { } key && detail.OcrSources.TryGetValue(key, out var source) ? source.Pages :
                    approval?.ProseWarningPages.GetValueOrDefault(warning.Code) ??
                    (warning.Code == "conclusion_claim_unverified" ? approval?.ConclusionWarningSources : approval?.SummaryWarningSources)
                        ?.Select(block => block.Page).Distinct().Order().ToArray() ?? [],
                    "僅供合成病例展示"));
            if (detail.ApprovalBlocks.Count > 0)
                detail.DecisionApprovalBlock = string.Join('\n', detail.ApprovalBlocks.Select(block => block.Message));
        }
        else if (!ReviewerDecisionPolicy.HasAdoptedData(detail))
            detail.ApprovalBlocks = [ReviewerDecisionPolicy.EmptyApproval()];
        var latestPublication = await reviewService.ReadReviewerPublicationAsync(id, token);
        var latestFields = await reviewService.GetFieldsAsync(id, token);
        if (latestPublication is null || latestFields.Data is null ||
            latestPublication.Version != publication.Version || latestPublication.OcrAttemptId != publication.OcrAttemptId ||
            latestFields.Data.OcrAttemptId != fieldEvidence.Data.OcrAttemptId ||
            ReviewService.CreateFieldSourceVersion(latestPublication.Version, latestFields.Data) != fieldSourceVersion)
            return null;
        return detail;
    }

    internal static bool DevelopmentManualReviewEnabled(IWebHostEnvironment environment, IConfiguration configuration,
        bool hasValidatedSyntheticCandidate) => environment.IsDevelopment() && hasValidatedSyntheticCandidate &&
        configuration.GetValue("Review:EnableDevelopmentManualReview", false);

    internal static (bool FilterNonMeasurements, bool OmitAnthropometrics) CandidateFilters(
        string? promptVersion, string reportType, int storedObservationCount)
    {
        // Opt in only after confirming that a Prompt version uses these projection rules.
        // Keep the row inventory for older and unrecognized versions stable.
        var enabled = promptVersion is "synthetic-report-v4" or "synthetic-report-v5" or "synthetic-report-v6";
        return (enabled, enabled && reportType == "心導管檢查報告" && storedObservationCount == 0);
    }

    private static bool IsAnthropometric(string item) =>
        ReviewerMeasurementProjection.Label(item) is "HEIGHT" or "WEIGHT" or "BSA" or "身高" or "體重" or "體表面積";

    private static bool IsNonMeasurementCandidate(string? item) => item is not null &&
        ReviewerMeasurementProjection.Label(item) is "TIME" or "時間" or "DEVICE USAGE DETAILS" or "DEVICE SIZE" or
            "SHEATH" or "SHEATH SIZE" or "GUIDEWIRE" or "GUIDEWIRE SIZE" or "CATHETER SIZE" or
            "BALLOON SIZE" or "STENT SIZE" or "MANUFACTURER" or "廠商" or "器材尺寸";

    internal static void ProjectAiCandidate(CaseReviewDetailDto detail, AiReviewCandidate candidate,
        ReviewerOcrSourceIndex? ocrSources = null, ReviewerMeasurementProjection? measurements = null,
        bool filterNonMeasurements = false, bool omitAnthropometrics = false)
    {
        if (ocrSources is not null && !ocrSources.Matches(detail)) return;

        if (measurements is null && ocrSources is not null)
        {
            measurements = new ReviewerMeasurementProjection(ocrSources);
            measurements.ReadLocal();
        }
        detail.PressureEvidence = measurements;

        var reportType = detail.RequiredFields.Single(field => field.Key == "reportType");
        if (candidate.ReportType is { Length: > 0 and <= 50 } proposedType &&
            reportType.Options.FirstOrDefault(option => option.Equals(proposedType.Trim(), StringComparison.OrdinalIgnoreCase)) is { } catalogType &&
            string.IsNullOrWhiteSpace(reportType.Value))
            reportType.Value = catalogType;
        else if (!string.IsNullOrWhiteSpace(candidate.ReportType) &&
            !string.Equals(candidate.ReportType, reportType.Value, StringComparison.OrdinalIgnoreCase))
            detail.AiSuggestions.Add(new("報告類型", candidate.ReportType[..Math.Min(50, candidate.ReportType.Length)], [],
                "請依本機報告類型目錄確認"));

        var summary = string.Join("\n", new[] { (ReviewerSummaryEvidence.SummaryLabel, candidate.CaseSummary.Summary),
            (ReviewerSummaryEvidence.ConclusionLabel, candidate.CaseSummary.Conclusion) }
            .Where(part => !string.IsNullOrWhiteSpace(part.Item2)).Select(part => part.Item1 + part.Item2));
        if (summary.Length > 0 && !HasUnsafeControlCharacters(summary, allowNewlines: true))
        {
            var requiresAggregateReview = ReviewerMeasurementProjection.IsAggregate(summary);
            var fitsSummaryField = summary.Length <= ReviewerFieldMaxLength("case_summary");
            if (requiresAggregateReview)
            {
                detail.AggregateSummaryPending = true;
                detail.AiSuggestions.Add(new("GPT 摘要／結論", summary[..Math.Min(2000, summary.Length)], [],
                    fitsSummaryField ? "來源證據不足，請人工核對完整表格" :
                        "來源證據不足，請人工核對完整表格。篇幅超過現有欄位限制，僅顯示前段"));
            }
            if (fitsSummaryField)
            {
                var index = detail.RequiredFields.FindIndex(field => field.Key == "case_summary");
                if (index >= 0 && (!requiresAggregateReview || string.IsNullOrWhiteSpace(detail.RequiredFields[index].Value)))
                {
                    var originalSummary = detail.RequiredFields[index].Value;
                    if (originalSummary.Length > 0)
                        detail.AiSuggestions.Add(new("地端檢查摘要／結論", originalSummary, [], "地端 OCR"));
                    detail.OriginalAiSummary = summary;
                    detail.RequiredFields[index] = new ReviewExtractedFieldDto
                    {
                        Key = "case_summary", Label = detail.RequiredFields[index].Label,
                        Value = summary, Hint = requiresAggregateReview ? "僅供草稿覆核，來源證據不足" : "GPT 待人工確認",
                        Kind = ReviewFieldKind.TextArea,
                        Rows = detail.RequiredFields[index].Rows
                    };
                }
            }
            else if (!requiresAggregateReview)
                detail.AiSuggestions.Add(new("摘要／結論", summary[..2000], [], "篇幅超過現有欄位限制，僅顯示前段"));
        }

        var knownPages = detail.Pages.Select(page => page.Number).ToHashSet();
        foreach (var (observation, index) in candidate.Observations.Take(128).Select((item, index) => (item, index)))
        {
            if (filterNonMeasurements && IsNonMeasurementCandidate(observation.Item) ||
                omitAnthropometrics && observation.Item is { } item && IsAnthropometric(item)) continue;
            ProjectAiObservation(detail, observation, index, measurements, ocrSources, EvidencePages(observation.Evidence));
        }

        foreach (var (finding, index) in candidate.ImportantResults.Take(128).Select((item, index) => (item, index)))
        {
            if (finding.Text.Length is < 1 or > 2000 || finding.Text.Any(char.IsControl) ||
                ReviewerMeasurementProjection.IsFindingNoise(finding.Text)) continue;
            var aggregate = ReviewerMeasurementProjection.IsAggregate(finding.Text);
            if (!aggregate && detail.ImportantResults.Any(item => item.Title == finding.Text)) continue;
            var pages = EvidencePages(finding.Evidence);
            if (finding.Evidence.Issues.Count != 0 || pages.Length == 0 || detail.ImportantResults.Count >= 512)
            {
                if (aggregate) detail.AggregateSummaryPending = true;
                detail.AiSuggestions.Add(new("重要結果", finding.Text, pages,
                    aggregate ? "來源證據不足，請人工核對完整表格" : AiEvidenceNote(finding.Evidence)));
                continue;
            }
            var key = FormattableString.Invariant($"ai-finding-{index + 1}");
            var blocks = ocrSources?.Resolve(finding.Evidence) ?? [];
            var primarySource = blocks.FirstOrDefault();
            detail.OcrSources.Add(key, new(pages, blocks));
            string? comparisonKey = null;
            string? evidenceNote = null;
            if (aggregate)
            {
                var comparison = measurements?.CompareAggregate(finding.Text, blocks) ?? ("來源證據不足，請人工核對完整表格", []);
                evidenceNote = comparison.Item1;
                if (comparison.Item2.Length > 0)
                {
                    comparisonKey = key + ":comparison";
                    detail.OcrSources.Add(comparisonKey, SourceGroup(comparison.Item2));
                }
            }
            var matchingMeasurements = aggregate ? [] : detail.Observations.Where(row => row.MeasurementKey is not null &&
                row.SourceLineKey is not null && ReviewerMeasurementProjection.DescribesMeasurement(finding.Text, row.Item, row.Value) &&
                detail.OcrSources.TryGetValue(row.Key!, out var group) && group.Blocks.Count > 0 &&
                blocks.Any(block => SameBlock(block, group.Blocks[0]))).Select(row => row.MeasurementKey).Distinct().Take(2).ToArray();
            detail.ImportantResults.Add(new()
            {
                Key = key, Title = finding.Text,
                Source = $"GPT 待確認・第 {string.Join("、", pages)} 頁", SourcePage = primarySource?.Page ?? pages[0],
                SourceLineKey = primarySource?.LineKey,
                Confidence = null, Confirmed = false, Significance = ReviewSignificance.Undetermined,
                ProjectionOnly = true, EvidenceNote = evidenceNote, ComparisonSourceKey = comparisonKey,
                MeasurementKey = matchingMeasurements.Length == 1 ? matchingMeasurements[0] : null
            });
        }

        int[] EvidencePages(AiCandidateEvidence evidence) => evidence.Locations.Select(item => item.Page)
            .Where(knownPages.Contains).Distinct().Order().ToArray();
    }

    internal static ReviewerMeasurementProjection? ProjectOcrMeasurements(CaseReviewDetailDto detail, ReviewerOcrSourceIndex sources,
        bool omitAnthropometrics = false)
    {
        if (!sources.Matches(detail)) return null;
        var projection = new ReviewerMeasurementProjection(sources);
        projection.ReadLocal();
        if (projection.HasCardiacLayout)
            detail.ImportantResults.RemoveAll(result => ReviewerMeasurementProjection.IsFindingNoise(result.Title));

        foreach (var measurement in projection.Local)
        {
            if (omitAnthropometrics && IsAnthropometric(measurement.Item)) continue;
            var valueBlock = measurement.ValueBlock;
            var key = measurement.Key(detail.OcrAttemptId);
            var existing = detail.Observations.Select((row, index) => (row, index)).Where(entry =>
                entry.row.SourcePage == valueBlock.Page && entry.row.SourceLineKey == valueBlock.LineKey &&
                ReviewerMeasurementProjection.Label(entry.row.Item) == ReviewerMeasurementProjection.Label(measurement.Item) &&
                ReviewerMeasurementProjection.SameValue(entry.row.Value, measurement.Value) &&
                ReviewerMeasurementProjection.SameUnit(entry.row.Unit, measurement.Unit)).Take(2).ToArray();
            var blocks = new[] { valueBlock }.Concat(measurement.Blocks.Where(block => !SameBlock(block, valueBlock))).ToArray();
            if (existing is [{ } match] && match.row.Key is { } existingKey &&
                projection.Local.Count(candidate => candidate.ValueBlock.Page == valueBlock.Page &&
                    candidate.ValueBlock.LineKey == valueBlock.LineKey &&
                    ReviewerMeasurementProjection.Label(candidate.Item) == ReviewerMeasurementProjection.Label(measurement.Item) &&
                    ReviewerMeasurementProjection.SameValue(candidate.Value, measurement.Value) &&
                    ReviewerMeasurementProjection.SameUnit(candidate.Unit, measurement.Unit)) == 1)
            {
                detail.Observations[match.index] = match.row with { MeasurementKey = key };
                detail.OcrSources[existingKey] = SourceGroup(blocks);
            }
            else if (existing.Length == 0 && detail.Observations.Count < 512)
            {
                detail.Observations.Add(new()
                {
                    Key = key, MeasurementKey = key, SourcePage = valueBlock.Page, SourceLineKey = valueBlock.LineKey,
                    Item = measurement.Item, Value = measurement.Value, Unit = measurement.Unit,
                    ProjectionOnly = true, AiSourceNote = "地端 OCR 座標配對・待確認"
                });
                detail.OcrSources[key] = SourceGroup(blocks);
            }
        }
        return projection;
    }

    private static void ProjectAiObservation(CaseReviewDetailDto detail, AiObservationCandidate observation, int index,
        ReviewerMeasurementProjection? measurements, ReviewerOcrSourceIndex? sources, int[] pages)
    {
        if (observation.Item?.Trim() is not { Length: > 0 } item || !IsObservationLabel(item) ||
            ReviewerMeasurementProjection.Label(item) is "AGE" or "年齡" or "歲數" or "CARDIAC_REPORT" or "REPORT TYPE" or "VITAL SIGNS") return;
        var value = observation.Value?.Trim();
        var unit = observation.Unit?.Trim() ?? string.Empty;
        var text = string.Join(' ', new[] { item, value, unit }.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (text.Length > 2000 || text.Any(char.IsControl)) return;
        if (value is null || !ReviewerMeasurementProjection.ValidMeasurement(item, value, unit))
        {
            detail.AiSuggestions.Add(new("檢查數值", text, pages, "來源無可採用的數值"));
            return;
        }

        var citations = sources?.Resolve(observation.Evidence, includeConflictingValues: true) ?? [];
        var matches = detail.Observations.Select((row, position) => (row, position)).Where(entry =>
            entry.row.Key is { } rowKey && entry.row.MeasurementKey is not null &&
            ReviewerMeasurementProjection.Label(entry.row.Item) == ReviewerMeasurementProjection.Label(item) &&
            detail.OcrSources.TryGetValue(rowKey, out var group) && group.Blocks.Count > 0 &&
            citations.Any(block => SameBlock(block, group.Blocks[0])) &&
            citations.All(block => group.Blocks.Any(source => SameBlock(block, source)))).Take(2).ToArray();
        var match = matches.Length == 1 ? matches[0].row : null;
        if (match is not null && ReviewerMeasurementProjection.SameValue(match.Value, value) &&
            (unit.Length == 0 || ReviewerMeasurementProjection.SameUnit(match.Unit, unit)))
        {
            var note = observation.Evidence.Issues.Contains(AiEvidenceIssue.ConflictingValues)
                ? "此 GPT 候選與地端一致，另有衝突候選・待確認" : "GPT 候選與地端值一致・待確認";
            detail.Observations[matches[0].position] = match with { AiSourceNote = note };
            detail.OcrSources[match.Key!] = SourceGroup(detail.OcrSources[match.Key!].Blocks.Concat(citations));
            return;
        }

        var directlySupported = matches.Length == 0 ? measurements?.ReadCitedMeasurement(item, value, unit, citations) : null;
        if (directlySupported is not null)
        {
            var legacy = detail.Observations.Select((row, position) => (row, position)).Where(entry =>
                entry.row.SourcePage == directlySupported.ValueBlock.Page && entry.row.SourceLineKey == directlySupported.ValueBlock.LineKey &&
                ReviewerMeasurementProjection.Label(entry.row.Item) == ReviewerMeasurementProjection.Label(item) &&
                ReviewerMeasurementProjection.SameValue(entry.row.Value, value) &&
                ReviewerMeasurementProjection.SameUnit(entry.row.Unit, unit)).Take(2).ToArray();
            if (legacy is [{ } existing] && existing.row.Key is { } existingKey)
            {
                detail.Observations[existing.position] = existing.row with
                {
                    MeasurementKey = directlySupported.Key(detail.OcrAttemptId), AiSourceNote = "GPT 候選與地端值一致"
                };
                detail.OcrSources[existingKey] = SourceGroup(new[] { directlySupported.ValueBlock }.Concat(citations));
                return;
            }
            if (legacy.Length != 0) directlySupported = null;
        }
        if ((match is not null || directlySupported is not null) && detail.Observations.Count < 512)
        {
            var anchor = directlySupported?.ValueBlock ?? detail.OcrSources[match!.Key!].Blocks[0];
            var measurementKey = match?.MeasurementKey ?? directlySupported!.Key(detail.OcrAttemptId);
            if (detail.Observations.Any(row => row.MeasurementKey == measurementKey && row.Value == value && row.Unit == unit)) return;
            var key = FormattableString.Invariant($"ai-observation-{index + 1}");
            detail.Observations.Add(new()
            {
                Key = key, MeasurementKey = measurementKey, SourcePage = anchor.Page, SourceLineKey = anchor.LineKey,
                Item = item, Value = value, Unit = unit, ProjectionOnly = true,
                AiSourceNote = match is null ? "GPT 來源可核對・待確認" : $"GPT 與 OCR 衝突，待確認（OCR：{match.Value} {match.Unit}）"
            });
            detail.OcrSources[key] = SourceGroup(new[] { anchor }.Concat(citations));
            return;
        }

        detail.AiSuggestions.Add(new("檢查數值", text, pages, AiEvidenceNote(observation.Evidence)));
    }

    private static string AiEvidenceNote(AiCandidateEvidence evidence) =>
        evidence.Issues.Contains(AiEvidenceIssue.ConflictingValues) ? "數值衝突，請核對原報告" : "來源缺失或無法核對";

    private static bool SameBlock(ReviewOcrSourceDto a, ReviewOcrSourceDto b) => a.Page == b.Page && a.BlockId == b.BlockId;

    private static ReviewOcrSourcesDto SourceGroup(IEnumerable<ReviewOcrSourceDto> evidence)
    {
        var blocks = evidence.DistinctBy(block => (block.Page, block.BlockId)).ToArray();
        return new(blocks.Select(block => block.Page).Distinct().Order().ToArray(), blocks);
    }

    internal static List<ReviewExtractedFieldDto> BuildReviewerRequiredFields(DeidDiskPayload payload,
        ReviewCandidateFieldsDto candidates, List<string> reportTypeOptions)
    {
        var type = candidates.ReportType;
        var typeSource = type.Candidates.Count == 1 ? type.Candidates[0] : null;
        var useHeaderType = type.Value is null && type.Candidates.Count == 0;
        var dateSource = MatchingStudyDate(payload, candidates.ReportDate);
        var reportType = BuildField("reportType", "報告類型", useHeaderType ? payload.ReportHeaderTitle : type.Value,
            ReviewFieldKind.Select, useHeaderType ? payload.ReportHeaderPage : typeSource?.Page,
            useHeaderType ? payload.ReportHeaderConfidence : CandidateConfidence(type),
            type.Candidates.Where(candidate => IsOcrFieldValue(candidate.Value)).Select(ToFieldSource).ToArray());
        if (reportType.Value.Length > 0 && !reportTypeOptions.Contains(reportType.Value, StringComparer.Ordinal))
            reportTypeOptions.Insert(0, reportType.Value);
        reportType.Options = reportTypeOptions;

        return
        [
            BuildField("study_number", "檢查單號", payload.StudyNumber, ReviewFieldKind.Mono,
                payload.StudyNumberPage, payload.StudyNumberConf),
            BuildField("studyDate", "檢查日期", payload.StudyDate, ReviewFieldKind.Mono,
                dateSource?.Page ?? payload.StudyDatePage, dateSource?.Confidence ?? payload.StudyDateConf,
                dateSource is null ? [] : [ToFieldSource(dateSource)]),
            reportType,
            BuildField("specialty", "科別", payload.Specialty, ReviewFieldKind.Text,
                payload.SpecialtyPage, payload.SpecialtyConf),
            BuildField("case_summary", "檢查摘要／結論", payload.ClinicalSummary, ReviewFieldKind.TextArea,
                payload.DiagnosisItems.FirstOrDefault() is { } diagnosis ? ParsePage(diagnosis.LineKey) : null,
                payload.ClinicalSummaryConf)
        ];

        static ReviewSourceCandidateDto ToFieldSource(ReviewFieldCandidateDto candidate) =>
            new(candidate.Source, candidate.Page, candidate.BlockId, candidate.Bbox, candidate.Confidence);

        static ReviewExtractedFieldDto BuildField(string key, string label, string? value, ReviewFieldKind kind,
            int? page, double? confidence, IReadOnlyList<ReviewSourceCandidateDto>? sources = null)
        {
            var hasValue = value is not null && IsOcrFieldValue(value) &&
                value.Trim().Length <= ReviewerFieldMaxLength(key) &&
                !HasUnsafeControlCharacters(value, allowNewlines: kind == ReviewFieldKind.TextArea);
            return new()
            {
                Key = key, Label = label, Value = hasValue ? value!.Trim() : string.Empty,
                Kind = kind, Rows = kind == ReviewFieldKind.TextArea ? 4 : 2,
                Confidence = hasValue ? confidence : null,
                Sources = sources ?? [],
                Hint = hasValue ? OcrFieldHint(page, confidence) :
                    kind == ReviewFieldKind.Select ? "請依授權單據選擇報告類型" : "請依授權單據補填"
            };
        }
    }

    private static string OcrFieldHint(int? page, double? confidence) =>
        page is not { } pageNumber ? "請依去識別化文件核對" :
        confidence is { } measured ? $"{measured:0.00}・第 {pageNumber} 頁" : $"去識別化 OCR・第 {pageNumber} 頁";

    internal static bool TryApplyReviewerDraft(CaseReviewDetailDto current, long reportId, long reviewerId,
        int rowVersion, string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || System.Text.Encoding.UTF8.GetByteCount(json) > MaxReviewerDraftBytes)
            return false;
        try
        {
            var draft = JsonSerializer.Deserialize<ReviewerDraftSnapshot>(json, JsonOptions);
            if (draft is null || draft.SchemaVersion is not (ReviewerDraftSchema or ReviewerDecisionDraftSchema) || draft.ReportId != reportId ||
                draft.ReviewerId != reviewerId || draft.Version != rowVersion || draft.Version != current.Version ||
                draft.PublicationVersion != current.PublicationVersion || draft.FieldSourceVersion != current.FieldSourceVersion ||
                draft.OcrAttemptId == Guid.Empty || draft.OcrAttemptId != current.OcrAttemptId ||
                draft.SavedAt == default || draft.SavedAt.Offset != TimeSpan.Zero ||
                draft.Comment is null || draft.Comment.Length > 2000 || HasUnsafeControlCharacters(draft.Comment, allowNewlines: true) ||
                draft.Fields is null || !CanApplyReviewerDraftFields(current.RequiredFields, draft.Fields) ||
                draft.Results is null || draft.Results.Count != current.ImportantResults.Count ||
                draft.Results.Zip(current.ImportantResults).Any(pair => pair.First.Key != pair.Second.Key ||
                    pair.First.Title is null || pair.First.Title.Length > 2000 || pair.First.Title.Any(char.IsControl)) ||
                draft.Observations is null || !TryReadObservationDraft(current.Observations, draft.Observations, out var observationEdits))
                return false;

            var fullDraft = draft.SchemaVersion == ReviewerDecisionDraftSchema;
            if (fullDraft && (draft.Observations.Count != current.Observations.Count ||
                draft.Results.Zip(current.ImportantResults).Any(pair => pair.First.SourceBinding != FindingBinding(current, pair.Second) ||
                    pair.First.Source != FindingSource(pair.Second) ||
                    !ReviewerDecisionPolicy.ValidFindingDecision(pair.First.Title, pair.First.Confirmed, pair.First.Rejected,
                        pair.First.ReviewedTitle, pair.First.EvidenceReviewed)) ||
                observationEdits.Any(pair => pair.Value.SourceBinding != ObservationBinding(current, current.Observations[pair.Key]) ||
                    pair.Value.Source != ObservationSource(current.Observations[pair.Key]) ||
                    !ReviewerDecisionPolicy.ValidRowDecision(pair.Value.Value, pair.Value.Confirmed, pair.Value.Rejected, pair.Value.ReviewedValue)) ||
                (draft.ReviewedSummary is not null && (!draft.Fields.TryGetValue("case_summary", out var savedSummary) ||
                    draft.ReviewedSummary != savedSummary)))) return false;

            foreach (var field in current.RequiredFields)
                if (draft.Fields.TryGetValue(field.Key, out var value))
                    field.Value = value;
            foreach (var (saved, currentResult) in draft.Results.Zip(current.ImportantResults))
            {
                currentResult.Title = saved.Title;
                currentResult.Confirmed = saved.Confirmed;
                if (!fullDraft) continue;
                currentResult.Rejected = saved.Rejected;
                currentResult.ReviewedTitle = saved.ReviewedTitle;
                currentResult.EvidenceReviewed = saved.EvidenceReviewed;
            }
            foreach (var (index, saved) in observationEdits)
            {
                var source = current.Observations[index];
                current.Observations[index] = source with
                {
                    Value = saved.Value,
                    Flag = RecalculateObservationFlag(source, saved.Value, ReadObservationRange(source.ReferenceRange)),
                    Confirmed = fullDraft && saved.Confirmed,
                    Rejected = fullDraft && saved.Rejected,
                    ReviewedValue = fullDraft ? saved.ReviewedValue : null
                };
            }
            current.ReviewDraftVerified = fullDraft;
            current.ReviewedSummary = fullDraft ? draft.ReviewedSummary : null;
            current.Comment = draft.Comment;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadObservationDraft(List<ReviewObservationRowDto> current, List<ReviewerDraftObservation> saved,
        out Dictionary<int, ReviewerDraftObservation> edits)
    {
        edits = [];
        if (saved.Count > current.Count || (saved.Count != current.Count && current.Any(row => row.Key is null))) return false;
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < current.Count; index++)
            if (current[index].Key is { } key && !positions.TryAdd(key, index)) return false;

        for (var index = 0; index < saved.Count; index++)
        {
            if (saved[index] is not { } row || !IsValidReviewedObservationValue(row.Value)) return false;
            var position = index;
            if (row.Key is not null && !positions.TryGetValue(row.Key, out position)) return false;
            var source = current[position];
            if (row.Key != source.Key || row.Item != source.Item || row.Unit != source.Unit ||
                !edits.TryAdd(position, row)) return false;
        }
        return true;
    }

    private static bool CanApplyReviewerDraftFields(List<ReviewExtractedFieldDto> current, Dictionary<string, string> saved)
    {
        var sameFields = saved.Count == current.Count && current.All(field => saved.ContainsKey(field.Key));
        // Earlier drafts may omit the study number or store report date and gender instead of the five current fields.
        // A previous report date stays separate from the study date.
        var previousLayout = current.Select(field => field.Key)
            .SequenceEqual(["study_number", "studyDate", "reportType", "specialty", "case_summary"]) &&
            (saved.Count == 4 && saved.ContainsKey("studyDate") && saved.ContainsKey("reportType") &&
             saved.ContainsKey("specialty") && saved.ContainsKey("case_summary") ||
             saved.Count == 3 && saved.ContainsKey("gender") && saved.ContainsKey("reportDate") &&
             saved.ContainsKey("reportType"));
        return (sameFields || previousLayout) &&
            current.All(field => !saved.TryGetValue(field.Key, out var value) || ValidReviewerFieldValue(field, value));
    }

    private static string FindingBinding(CaseReviewDetailDto detail, ReviewImportantResultDto item) =>
        EvidenceBinding(detail, item.Key, item.MeasurementKey, item.SourcePage, item.SourceLineKey, item.OriginalTitle);

    private static string ObservationBinding(CaseReviewDetailDto detail, ReviewObservationRowDto row) =>
        EvidenceBinding(detail, row.Key, row.MeasurementKey, row.SourcePage, row.SourceLineKey, row.OriginalValue);

    private static ReviewerDraftSource FindingSource(ReviewImportantResultDto item) =>
        new(item.MeasurementKey, item.SourcePage, item.SourceLineKey, item.OriginalTitle);

    private static ReviewerDraftSource ObservationSource(ReviewObservationRowDto row) =>
        new(row.MeasurementKey, row.SourcePage, row.SourceLineKey, row.OriginalValue);

    private static string EvidenceBinding(CaseReviewDetailDto detail, string? key, string? measurementKey, int? page,
        string? line, string? original)
    {
        var sources = key is not null ? detail.OcrSources.GetValueOrDefault(key) : null;
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { key, measurementKey, page, line, original, sources }, JsonOptions)));
    }

    internal static ReviewerDraftSnapshot CreateReviewerDraft(CaseReviewDetailDto current, CaseReviewDetailDto submitted,
        long reportId, long reviewerId, int version, bool fullDraft)
    {
        var findings = current.ImportantResults.Zip(submitted.ImportantResults).Select(pair => fullDraft
            ? new ReviewerDraftResult(pair.Second.Key, pair.Second.Title, pair.Second.Confirmed, pair.Second.Rejected,
                pair.Second.ReviewedTitle, pair.Second.EvidenceReviewed, FindingBinding(current, pair.First), FindingSource(pair.First))
            : new ReviewerDraftResult(pair.Second.Key, pair.Second.Title, pair.Second.Confirmed)).ToList();
        var observations = current.Observations.Zip(submitted.Observations)
            .Where(pair => fullDraft || !pair.First.ProjectionOnly).Select(pair => fullDraft
                ? new ReviewerDraftObservation(pair.Second.Item, pair.Second.Unit, pair.Second.Value, pair.Second.CodeMapped,
                    pair.Second.Key, pair.Second.Confirmed, pair.Second.Rejected, pair.Second.ReviewedValue,
                    ObservationBinding(current, pair.First), ObservationSource(pair.First))
                : new ReviewerDraftObservation(pair.Second.Item, pair.Second.Unit, pair.Second.Value, pair.Second.CodeMapped,
                    pair.Second.Key)).ToList();
        return new(fullDraft ? ReviewerDecisionDraftSchema : ReviewerDraftSchema, reportId, reviewerId,
            current.PublicationVersion!, current.FieldSourceVersion!, current.OcrAttemptId, version, DateTimeOffset.UtcNow,
            submitted.RequiredFields.ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal),
            findings, observations, submitted.Comment, fullDraft ? submitted.ReviewedSummary : null);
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
            var fields = submitted.RequiredFields;
            if (fields is null)
                return new(false, "病例資料版本或來源已變更，請重新載入後再儲存。");
            var studyNumber = fields.FirstOrDefault(field => field?.Key == "study_number");
            if (studyNumber?.Value is { } value && string.IsNullOrWhiteSpace(value))
                studyNumber.Value = string.Empty;
            if (!CanApplyReviewerEdits(current, submitted))
                return ReviewerEditFailure(current, submitted);
            if (submitted.ImportantResults.Any(item => !current.ImportantResults.Any(existing => existing.Key == item.Key)))
                return new(false, "覆核項目來源不符，無法儲存。");
            // Recovery appends a source-bound draft without updating the clinical report.
            var fullDraft = current.DraftSourceConflict || ReviewerDecisionPolicy.UsesWorkflow(current) ||
                ReviewerDecisionPolicy.UsesWorkflow(submitted);
            if (fullDraft && !ReviewerDecisionPolicy.ValidDraft(submitted))
                return ReviewerWriteFailure("invalid_review_decisions", "檢查數值、重要結果或摘要的覆核狀態不一致，無法儲存。");
            var before = JsonSerializer.Serialize(new { report.StudyNumber, report.StudyDate, report.ReportType,
                report.PhysicianSpecialty, report.CaseSummary, report.Comment }, JsonOptions);
            if (!fullDraft)
                ApplyEditsToEntities(report, submitted, actor.UserId, markConfirmedAsApproved: false, current);
            var version = await NextReviewVersionAsync(reportId, token);
            var snapshot = CreateReviewerDraft(current, submitted, reportId, actor.UserId, version, fullDraft);
            var snapshotJson = JsonSerializer.Serialize(snapshot, JsonOptions);
            if (System.Text.Encoding.UTF8.GetByteCount(snapshotJson) > MaxReviewerDraftBytes)
                return ReviewerWriteFailure("draft_size_limit", "草稿內容超過安全上限，請縮減後再儲存。");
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
            return new(true, $"草稿已儲存（版本 v{version}）。") { DraftVersion = version };
        }, token);

    internal Task<ReviewOperationResponse> SubmitReviewerAsync(long reportId, ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, CaseReviewDetailDto submitted,
        Func<CancellationToken, Task<bool>> revalidateSession, CancellationToken token) =>
        RunReviewerWriteAsync(reportId, scope, actor, submitted, revalidateSession, async (report, current) =>
        {
            if (!HasReviewerStudyNumber(submitted.RequiredFields))
                return ReviewerWriteFailure("study_number_required", "未辨識到檢查單號，請核對原始報告並補填。", "study_number");
            if (ReviewerProjectionWriteBlock(current, submitting: false) is { } reason)
                return ReviewerWriteFailure("draft_source_conflict", reason);
            if (!CanApplyReviewerEdits(current, submitted))
                return ReviewerEditFailure(current, submitted);
            var usesDecisions = ReviewerDecisionPolicy.UsesWorkflow(current) || ReviewerDecisionPolicy.UsesWorkflow(submitted);
            if (!usesDecisions && !ReviewerDecisionPolicy.HasAdoptedData(submitted))
            {
                var empty = ReviewerDecisionPolicy.EmptyApproval();
                return new(false, empty.Message) { ApprovalBlocks = [empty] };
            }
            ReviewerDecisionPolicy.Approval? approval = null;
            if (usesDecisions)
            {
                var blocks = EvaluateReviewerApproval(current, submitted, out approval);
                if (blocks.Count > 0)
                    return new(false, string.Join('\n', blocks.Select(block => block.Message))) { ApprovalBlocks = blocks };
            }
            if (approval is null && ReviewerProjectionWriteBlock(current, submitting: true) is { } hold) return new(false, hold);
            if (!usesDecisions && submitted.ImportantResults.Any(item => !item.Confirmed))
                return new(false, "尚有重要結果未勾選確認，無法送出審核。");
            var observationsApplied = approval is not null
                ? TryApplyApprovedObservations(report, current.Observations, approval, out var reviewedObservations)
                : TryApplyReviewerObservations(report, current.Observations, submitted.Observations, out reviewedObservations);
            if (!observationsApplied)
                return ReviewerWriteFailure("stored_observation_source_mismatch", "既有檢查數值與已驗證來源不符，無法送出。", "observations");

            report.Patient = await db.Patients.FirstOrDefaultAsync(patient => patient.PatientId == report.PatientId, token);
            var before = JsonSerializer.Serialize(new { report.ProcessingStatus, report.CaseSummary, report.Comment }, JsonOptions);
            ApplyEditsToEntities(report, submitted, actor.UserId, markConfirmedAsApproved: true, current, approval);
            report.ProcessingStatus = "COMPLETED";
            var version = (await db.StructuredOutputs.Where(output => output.ReportId == reportId)
                .MaxAsync(output => (int?)output.VersionNo, token) ?? 0) + 1;
            if (BuildReviewerApprovalOutput(report, current, submitted, reviewedObservations, approval) is not { } output)
                return new(false, "此病例含僅供來源核對的待確認資料，暫無法送出審核。");
            var (structured, localBundle) = output;
            if (approval is not null && (approval.Warnings.Count > 0 ||
                current.DevelopmentManualReview && current.OriginalAiSummary is not null))
                structured = AttachManualReview(structured, current, approval, reportId, actor.UserId, DateTimeOffset.UtcNow);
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
            const string success = "病例已完成覆核；FHIR JSON 已儲存於本機資料庫，未同步外部 FHIR Server。";
            return new(true, approval is { Warnings.Count: > 0 }
                ? success + "\n" + string.Join('\n', approval.Warnings.Select(warning => warning.Message).Distinct())
                : success);
        }, token);

    internal static IReadOnlyList<ReviewApprovalBlockDto> EvaluateReviewerApproval(CaseReviewDetailDto current,
        CaseReviewDetailDto submitted, out ReviewerDecisionPolicy.Approval? approval)
    {
        var blocks = ReviewerDecisionPolicy.ApprovalBlocks(current, submitted, out approval);
        if (approval is not { Warnings.Count: > 0 } || ManualReviewItems(current, approval).All(item => item.Sources.Count > 0))
            return blocks;
        approval = null;
        return [new("manual_review_source_missing", "人工覆核警告缺少可定位的原文。")];
    }

    internal static string AttachManualReview(string structured, CaseReviewDetailDto current,
        ReviewerDecisionPolicy.Approval approval, long caseId, long actorId, DateTimeOffset reviewedAt)
    {
        var snapshot = JsonNode.Parse(structured)!.AsObject();
        snapshot["manualReview"] = JsonSerializer.SerializeToNode(new
        {
            caseId, actorId, DraftVersion = current.Version, current.OcrAttemptId,
            current.PublicationVersion, current.FieldSourceVersion, reviewedAt,
            Summary = current.OriginalAiSummary is { } original ? new
            {
                OriginalAiText = original, AdoptedText = ReviewerDecisionPolicy.Summary(current),
                Corrected = original != ReviewerDecisionPolicy.Summary(current),
                Confirmed = current.ReviewedSummary == ReviewerDecisionPolicy.Summary(current)
            } : null,
            Items = ManualReviewItems(current, approval)
        }, JsonOptions);
        return snapshot.ToJsonString(JsonOptions);
    }

    internal sealed record ManualReviewSource(int Page, string? BlockId, string? LineKey, string? Text);
    internal sealed record ManualReviewItem(string Code, string Field, string Text, string Reason,
        IReadOnlyList<ManualReviewSource> Sources)
    {
        public string Status => "manually_adopted";
    }

    internal static IReadOnlyList<ManualReviewItem> ManualReviewItems(CaseReviewDetailDto detail,
        ReviewerDecisionPolicy.Approval approval) => approval.Warnings.Select(warning =>
    {
        var finding = approval.Results.FirstOrDefault(item => item.Key == warning.RowKey);
        var isSummary = warning.FieldKey == "case_summary";
        var blocks = warning.RowKey is { } key
            ? approval.FindingWarningSources.GetValueOrDefault(key) ?? detail.OcrSources.GetValueOrDefault(key)?.Blocks ?? [] : [];
        var proseSources = warning.Code == "conclusion_claim_unverified" ? approval.ConclusionWarningSources : approval.SummaryWarningSources;
        var pageOnly = isSummary ? approval.ProseWarningPages.GetValueOrDefault(warning.Code) : null;
        var sources = (pageOnly is not null ? [] : isSummary ? blocks.Concat(proseSources) : blocks)
            .DistinctBy(block => (block.Page, block.BlockId))
            .Select(block => new ManualReviewSource(block.Page, block.BlockId, block.LineKey, block.Text)).ToList();
        if (pageOnly is not null)
            sources.AddRange(pageOnly.Select(page => new ManualReviewSource(page, null, null, null)));
        if (warning.RowKey is { } findingKey && approval.FindingWarningPages.TryGetValue(findingKey, out var page))
            sources.Add(new(page, null, null, null));
        return new ManualReviewItem(warning.Code, warning.FieldKey ?? "", isSummary
            ? ReviewerDecisionPolicy.Summary(detail) : finding?.Title ?? "", warning.Message, sources);
    }).ToArray();

    internal static string? ReviewerProjectionWriteBlock(CaseReviewDetailDto current, bool submitting)
    {
        if (current.DraftSourceConflict) return "既有草稿來源無法核對，原草稿已保留，請先人工處理。";
        if (submitting && (current.AggregateSummaryPending || current.Observations.Any(row => row.ProjectionOnly) ||
            current.ImportantResults.Any(item => item.ProjectionOnly)))
            return "此病例含僅供來源核對的待確認資料，暫無法送出審核。";
        return null;
    }

    internal static (string Structured, string Fhir)? BuildReviewerApprovalOutput(ClinicalReport report,
        CaseReviewDetailDto current, CaseReviewDetailDto submitted, List<ReviewObservationRowDto> reviewed,
        ReviewerDecisionPolicy.Approval? approval = null)
    {
        if (approval is null && (ReviewerProjectionWriteBlock(current, submitting: true) is not null ||
            ReviewerProjectionWriteBlock(submitted, submitting: true) is not null || reviewed.Any(row => row.ProjectionOnly))) return null;
        if (approval is not null && (!reviewed.Select(row => row.Key).SequenceEqual(approval.Observations.Select(row => row.Key)) ||
            reviewed.Any(row => !row.Confirmed || row.Rejected))) return null;

        var acceptedResults = approval?.Results ?? submitted.ImportantResults;
        var sourceKeys = acceptedResults.Select(item => item.Key)
            .Concat(reviewed.Select(row => row.Key).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        if (approval is not null)
            sourceKeys.UnionWith(approval.PressureSummaries.Select(item => current.ImportantResults
                .First(source => source.Key == item.Key).ComparisonSourceKey).OfType<string>());
        var snapshot = new
        {
            report.ReportId, report.StudyNumber, report.StudyDate, report.ReportType,
            report.PhysicianSpecialty, report.CaseSummary, report.Comment,
            ImportantResults = acceptedResults, Observations = reviewed,
            Sources = current.OcrSources.Where(pair => sourceKeys.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            ReviewedSummary = approval is not null
        };
        var structured = JsonSerializer.Serialize(snapshot, JsonOptions);
        if (approval is { Warnings.Count: > 0 })
        {
            var auditedSnapshot = JsonNode.Parse(structured)!.AsObject();
            auditedSnapshot["manualReviewWarnings"] = JsonSerializer.SerializeToNode(approval.Warnings, JsonOptions);
            if (approval.SummaryWarningSources.Count > 0)
                auditedSnapshot["summaryWarningSources"] = JsonSerializer.SerializeToNode(approval.SummaryWarningSources, JsonOptions);
            structured = auditedSnapshot.ToJsonString(JsonOptions);
        }
        return (structured, BuildTwCoreFhirBundleJson(report, submitted, reviewed, approval?.PressureSummaries));
    }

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
        if (current is null)
            return ReviewerWriteFailure("review_case_unavailable", "病例無法載入或已不符合待覆核資格。");
        if (current.Version != submitted.Version)
            return ReviewerWriteFailure("draft_version_mismatch", "草稿版本已變更，請重新載入後再操作。", "version");
        if (current.PublicationVersion != submitted.PublicationVersion || current.OcrAttemptId != submitted.OcrAttemptId ||
            current.FieldSourceVersion != submitted.FieldSourceVersion)
            return ReviewerWriteFailure("source_version_mismatch", "OCR、出版或欄位來源版本已變更，請重新載入後再操作。");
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
        if (await claim.ExecuteScalarAsync(token) is not string status || status != "PENDING_REVIEW" ||
            !await IsReviewerWriteEligibleAsync(reportId, scope, actor, token))
            return ReviewerWriteFailure("review_case_unavailable", "病例不存在或已不符合待覆核資格。");
        if (await reviewService.ReadReviewerPublicationAsync(reportId, token) is not { } publication ||
            publication.Version != submitted.PublicationVersion ||
            await reviewService.GetReviewerFieldSourceVersionAsync(reportId, token) != submitted.FieldSourceVersion)
            return ReviewerWriteFailure("source_version_mismatch", "出版或欄位來源版本已變更，請重新載入後再操作。");
        if (await CurrentReviewerVersionAsync(reportId, token) != submitted.Version)
            return ReviewerWriteFailure("draft_version_mismatch", "草稿版本已變更，請重新載入後再操作。", "version");
        if (!await revalidateSession(token))
            return ReviewerWriteFailure("review_session_expired", "登入狀態已失效。");
        var report = await db.ClinicalReports.Include(row => row.CaseResults)
            .Include(row => row.ObservationResults).SingleAsync(row => row.ReportId == reportId, token);
        var validation = await operation(report, current);
        if (!validation.Succeeded) return validation;
        if (!await revalidateSession(token)) return ReviewerWriteFailure("review_session_expired", "登入狀態已失效。");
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

    internal static bool HasReviewerStudyNumber(IEnumerable<ReviewExtractedFieldDto>? fields) =>
        fields?.Any(field => field?.Key == "study_number" && !string.IsNullOrWhiteSpace(field.Value)) == true;

    private static ReviewOperationResponse ReviewerWriteFailure(string code, string message, string? field = null,
        string? row = null, string? item = null) =>
        new(false, message) { ApprovalBlocks = [new(code, message, field, row, item)] };

    private static ReviewOperationResponse ReviewerEditFailure(CaseReviewDetailDto current, CaseReviewDetailDto submitted)
    {
        foreach (var field in current.RequiredFields)
        {
            var edited = submitted.RequiredFields?.FirstOrDefault(item => item?.Key == field.Key);
            if (edited is not null && !ValidReviewerFieldValue(field, edited.Value))
                return ReviewerWriteFailure("field_value_invalid", $"「{field.Label}」的內容或格式無法驗證。", field.Key);
        }
        foreach (var row in submitted.Observations ?? [])
            if (row is not null && !IsValidReviewedObservationValue(row.Value))
                return ReviewerWriteFailure("observation_value_invalid", $"檢查數值「{row.Item}」的內容或格式無法驗證。",
                    "observations", row.Key, row.Item);
        foreach (var finding in submitted.ImportantResults ?? [])
            if (finding?.Title is { } title && (title.Length > 2000 || title.Any(char.IsControl)))
                return ReviewerWriteFailure("finding_value_invalid", "重要結果的文字長度或格式無法驗證。", "importantResults", finding.Key);
        if (submitted.Comment is { } comment && (comment.Length > 2000 || HasUnsafeControlCharacters(comment, allowNewlines: true)))
            return ReviewerWriteFailure("comment_value_invalid", "審核意見的文字長度或格式無法驗證。", "comment");
        return ReviewerWriteFailure("review_shape_or_source_mismatch", "覆核欄位、資料列或來源與目前病例不符，請重新載入後再操作。");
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
            submitted.ImportantResults.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != submitted.ImportantResults.Count ||
            submitted.ImportantResults.Count != current.ImportantResults.Count ||
            submitted.ImportantResults.Zip(current.ImportantResults).Any(pair => pair.First.Key != pair.Second.Key ||
                pair.First.SourcePage != pair.Second.SourcePage || pair.First.SourceLineKey != pair.Second.SourceLineKey ||
                pair.First.Confidence != pair.Second.Confidence || pair.First.Source != pair.Second.Source ||
                pair.First.ProjectionOnly != pair.Second.ProjectionOnly || pair.First.Significance != pair.Second.Significance ||
                pair.First.MeasurementKey != pair.Second.MeasurementKey || pair.First.OriginalTitle != pair.Second.OriginalTitle ||
                pair.First.ComparisonSourceKey != pair.Second.ComparisonSourceKey || pair.First.EvidenceNote != pair.Second.EvidenceNote) ||
            submitted.Observations.Count != current.Observations.Count ||
            submitted.Observations.Zip(current.Observations).Any(pair => !SameObservationSource(pair.First, pair.Second)) ||
            submitted.RequiredFields.Any(item => !current.RequiredFields.Any(source => source.Key == item.Key &&
                source.Label == item.Label && source.Kind == item.Kind && source.Confidence == item.Confidence &&
                source.Hint == item.Hint && source.Options.SequenceEqual(item.Options) &&
                SourcesEqual(source.Sources, item.Sources))) ||
            submitted.ImportantResults.Any(item => !current.ImportantResults.Any(source => source.Key == item.Key)))
            return false;
        return submitted.Comment.Length <= 2000 && !HasUnsafeControlCharacters(submitted.Comment, allowNewlines: true) &&
               submitted.RequiredFields.Zip(current.RequiredFields).All(pair =>
                   ValidReviewerFieldValue(pair.Second, pair.First.Value)) &&
               submitted.ImportantResults.All(item => item.Title.Length <= 2000 && !item.Title.Any(char.IsControl)) &&
               submitted.Observations.All(item => IsValidReviewedObservationValue(item.Value));
    }

    private static bool ValidReviewerFieldValue(ReviewExtractedFieldDto field, string? value) =>
        value is not null && value.Length <= ReviewerFieldMaxLength(field.Key) &&
        !HasUnsafeControlCharacters(value, field.Kind == ReviewFieldKind.TextArea) &&
        (field.Key switch
        {
            "gender" => value == field.Value,
            "studyDate" or "study_date" or "reportDate" => string.IsNullOrWhiteSpace(value) ||
                DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "reportType" or "report_type" => value.Length == 0 || field.Options.Contains(value, StringComparer.Ordinal),
            _ => true
        });

    private static int ReviewerFieldMaxLength(string key) => key switch
    {
        "study_number" => 80,
        "reportType" or "report_type" => 50,
        "specialty" or "physician_specialty" => 100,
        _ => 2000
    };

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
        long? requestedId;
        if (string.IsNullOrWhiteSpace(caseId))
        {
            requestedId = await OrderPendingReviews(db.ClinicalReports.AsNoTracking()
                    .Where(r => !r.IsDeleted && r.ProcessingStatus == "PENDING_REVIEW"))
                .Select(row => (long?)row.Report.ReportId).FirstOrDefaultAsync(token);
        }
        else if (long.TryParse(caseId, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId) && reportId > 0)
        {
            requestedId = reportId;
        }
        else
        {
            return null;
        }

        if (requestedId is null) return null;
        var reports = db.ClinicalReports.AsNoTracking().Where(r => !r.IsDeleted && r.ReportId == requestedId);
        if (string.IsNullOrWhiteSpace(caseId))
            reports = reports.Where(r => r.ProcessingStatus == "PENDING_REVIEW");
        var review = await WithPendingReviewTime(reports
                .Include(r => r.Patient)
                .Include(r => r.ReportSections)
                .Include(r => r.CaseResults)
                    .ThenInclude(cr => cr.ResultEvidences)
                .Include(r => r.ObservationResults)
                .Include(r => r.StructuredOutputs)
                .Include(r => r.ReviewRecords))
            .Select(row => new { row.Report, row.EffectiveAt }).SingleOrDefaultAsync(token);
        if (review is null || !await reviewService.HasValidFormalPublicationAsync(review.Report.ReportId, token))
            return null;
        var report = review.Report;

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
                var page = ParsePage(d.LineKey);
                importantResults.Add(new ReviewImportantResultDto
                {
                    Key = $"ocr-diag-{i + 1}",
                    Title = d.Text,
                    Source = $"第 {page} 頁・OCR 診斷結論",
                    Significance = ReviewSignificance.Significant,
                    Confidence = d.Confidence,
                    Confirmed = status == ReviewCaseStatus.Completed,
                    SourceLineKey = d.LineKey,
                    SourcePage = page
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
                return WithStoredCode(new ReviewObservationRowDto
                {
                    Item = o.TestName ?? o.TestCode ?? $"項目 #{o.ObservationId}",
                    Value = val,
                    Unit = o.UnitCode ?? string.Empty,
                    ReferenceRange = range,
                    Flag = MapObservationFlag(o.AbnormalFlag)
                }, o);
            })
            .ToList();

        var fhirChecks = new List<ReviewFhirCheckDto>();
        if (latestOutput is not null && !string.IsNullOrWhiteSpace(latestOutput.FhirJson))
            fhirChecks.Add(new ReviewFhirCheckDto("LocalBundle", true, "FHIR JSON 已存本機"));

        var rawMrn = !string.IsNullOrWhiteSpace(report.Patient?.Mrn)
            ? report.Patient.Mrn
            : diskPayload?.FallbackMrn;

        return new CaseReviewDetailDto
        {
            CaseId = report.ReportId.ToString(CultureInfo.InvariantCulture),
            MaskedMrn = MaskMrn(rawMrn),
            ReportType = resolvedReportType,
            UploadedAt = status == ReviewCaseStatus.PendingReview ? review.EffectiveAt : report.UploadedAt,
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

    internal async Task<DeidDiskPayload?> TryLoadDeidPayloadFromDiskAsync(long reportId, CancellationToken token,
        byte[]? verifiedManifest = null, bool includeOcrSources = false)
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
            double? reportHeaderConfidence = null;
            int? reportHeaderPage = null;
            var hasExplicitReportHeader = false;
            var studyNumbers = new Dictionary<string, OcrBlock>(StringComparer.Ordinal);
            string? studyDate = null;
            double? studyDateConf = null;
            int? studyDatePage = null;
            string? specialty = null;
            double? specialtyConf = null;
            int? specialtyPage = null;
            var diagnosisItems = new List<ExtractedDiagnosisItem>();
            var symptomItems = new List<string>();
            var ocrSources = new Dictionary<(int, string), ReviewOcrSourceDto>();
            var indexSources = verifiedManifest is not null && includeOcrSources;
            var seenBlockIds = new HashSet<(int, string)>();
            var duplicateBlockIds = new HashSet<(int, string)>();

            if (root.TryGetProperty("blocks", out var blocksArray) && blocksArray.ValueKind == JsonValueKind.Array)
            {
                var parsedBlocks = new List<OcrBlock>();
                foreach (var b in blocksArray.EnumerateArray())
                {
                    var hasPage = b.TryGetProperty("page", out var pEl);
                    var page = 1;
                    if (hasPage && (!TryReadOcrCoordinate(pEl, out page) || page < 1)) continue;
                    var text = b.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                    var conf = b.TryGetProperty("confidence", out var cEl) && cEl.ValueKind == JsonValueKind.Number
                        ? cEl.GetDouble() : double.NaN;
                    var measured = conf is >= 0 and <= 1;
                    var x = 0;
                    var y = 0;
                    var hasBox = b.TryGetProperty("bbox", out var bboxEl) && bboxEl.ValueKind == JsonValueKind.Array;
                    if (hasBox && bboxEl.GetArrayLength() >= 2 && TryReadOcrCoordinate(bboxEl[0], out var left) &&
                        TryReadOcrCoordinate(bboxEl[1], out var top))
                    {
                        x = left;
                        y = top;
                    }

                    var blockId = indexSources && hasPage && page > 0 && b.TryGetProperty("block_id", out var idEl) &&
                        idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(blockId)) blockId = null;
                    if (blockId is not null && !seenBlockIds.Add((page, blockId)))
                        duplicateBlockIds.Add((page, blockId));
                    var bbox = blockId is not null && hasBox ? ReadOcrSourceBox(bboxEl) : null;

                    var displayText = text.Trim() switch
                    {
                        "病歷號碼：" or "病歷號碼:" => "病歷號碼：[ID]",
                        "病患姓名：" or "病患姓名:" => "病患姓名：[PERSON]",
                        "檢查單號：" or "檢查單號:" => "檢查單號：[ID]",
                        _ => text
                    };

                    if (!string.IsNullOrWhiteSpace(displayText))
                    {
                        parsedBlocks.Add(new(page, x, y, text.Trim(), displayText, measured ? conf : null, blockId, bbox));
                    }
                }

                if (parsedBlocks.Count > 0)
                {
                    avgConfidence = Math.Round(parsedBlocks.Average(b => b.Confidence ?? 0.95), 2);
                }

                if (verifiedManifest is not null)
                    (studyDate, studyDateConf, studyDatePage) = ReadVerifiedStudyDateSource(
                        parsedBlocks.Select(b => (b.Page, b.X, b.Y, b.RawText, b.Confidence ?? double.NaN)));

                foreach (var pageGroup in parsedBlocks.GroupBy(b => b.Page).OrderBy(g => g.Key))
                {
                    var sourcePageSize = indexSources && pageGroup.Key > 0 ? ReadOcrSourcePageSize(root, pageGroup.Key) : null;
                    var lines = new List<ReviewDocLineDto>();
                    var sorted = pageGroup.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();

                    var rowGroups = new List<List<OcrBlock>>();
                    foreach (var blk in sorted)
                    {
                        var existingRow = rowGroups.LastOrDefault(r => Math.Abs((long)r[0].Y - blk.Y) <= 18);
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
                        lines.Add(new ReviewDocLineDto(rowText, lineKey, IsHeading: i == 0));
                        if (sourcePageSize is { } size)
                        {
                            foreach (var block in orderedRow)
                            {
                                if (block.BlockId is { } blockId && block.Bbox is { } box &&
                                    box[2] <= size.Width && box[3] <= size.Height &&
                                    !duplicateBlockIds.Contains((block.Page, blockId)))
                                    ocrSources.TryAdd((block.Page, blockId), new(block.Page, blockId, box, lineKey)
                                    {
                                        Text = block.DisplayText
                                    });
                            }
                        }
                        if (IsOcrUiNoise(rawRowText)) continue;

                        for (var k = 0; k < orderedRow.Count; k++)
                        {
                            var (label, inlineValue) = SplitOcrLabel(orderedRow[k].RawText);
                            var valueBlock = inlineValue.Length > 0 ? orderedRow[k] :
                                k + 1 < orderedRow.Count ? orderedRow[k + 1] : null;
                            var value = inlineValue.Length > 0 ? inlineValue : valueBlock?.RawText;

                            if (IsStudyNumberLabel(label))
                            {
                                if (valueBlock is not null && value is not null && IsStudyNumberValue(value) &&
                                    (inlineValue.Length > 0 ||
                                     (valueBlock.X > orderedRow[k].X &&
                                      (k + 2 == orderedRow.Count || orderedRow[k + 2].X > valueBlock.X))))
                                    studyNumbers.TryAdd(value, valueBlock);
                                continue;
                            }

                            if (value is null || !IsOcrFieldValue(value) || value.IndexOfAny(['：', ':']) >= 0) continue;

                            switch (label.ToUpperInvariant())
                            {
                                case "科別" or "檢查科別" or "開單科別" or "DEPARTMENT" or "SPECIALTY" or "DIVISION"
                                    when specialty is null:
                                    specialty = value;
                                    specialtyConf = valueBlock?.Confidence;
                                    specialtyPage = pageGroup.Key;
                                    break;
                                case var dateLabel when verifiedManifest is null && studyDate is null &&
                                    IsStudyDateLabel(dateLabel) && TryParseOcrDate(value, out var date):
                                    studyDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                                    studyDateConf = valueBlock?.Confidence;
                                    studyDatePage = pageGroup.Key;
                                    break;
                                case "檢查項目" or "報告名稱" or "檢查名稱" or "REPORT TYPE" or "EXAM TYPE" or "REPORT TITLE"
                                    when !hasExplicitReportHeader && IsValidReportTypeLabel(value):
                                    reportHeaderTitle = value;
                                    reportHeaderConfidence = valueBlock?.Confidence;
                                    reportHeaderPage = pageGroup.Key;
                                    hasExplicitReportHeader = true;
                                    break;
                            }
                        }

                        var (header, inlineConclusion) = SplitOcrLabel(rawRowText);
                        var contentBlocks = orderedRow.AsEnumerable();
                        if (!ConclusionHeaders.Contains(header) && !SymptomHeaders.Contains(header) &&
                            orderedRow.Count > 1 &&
                            (ConclusionHeaders.Contains(orderedRow[0].RawText) || SymptomHeaders.Contains(orderedRow[0].RawText)))
                        {
                            header = orderedRow[0].RawText;
                            inlineConclusion = string.Join(" ", orderedRow.Skip(1).Select(block => block.RawText));
                            contentBlocks = orderedRow.Skip(1);
                        }
                        else if (inlineConclusion.Length > 0 && orderedRow.Count > 1 &&
                            SplitOcrLabel(orderedRow[0].RawText) == (header, string.Empty))
                        {
                            contentBlocks = orderedRow.Skip(1);
                        }

                        if (ConclusionHeaders.Contains(header) || SymptomHeaders.Contains(header))
                        {
                            inDiagnosisSection = ConclusionHeaders.Contains(header);
                            inSymptomSection = !inDiagnosisSection;
                            if (IsOcrFieldValue(inlineConclusion))
                            {
                                if (inDiagnosisSection) diagnosisItems.Add(CreateDiagnosis(inlineConclusion, lineKey, contentBlocks));
                                else symptomItems.Add(inlineConclusion);
                            }
                            continue;
                        }

                        if (IsSectionTerminator(header, rawRowText))
                        {
                            inDiagnosisSection = false;
                            inSymptomSection = false;
                            continue;
                        }

                        if (!IsOcrFieldValue(rawRowText)) continue;
                        if (inDiagnosisSection)
                            diagnosisItems.Add(CreateDiagnosis(rawRowText, lineKey, orderedRow));
                        else if (inSymptomSection)
                            symptomItems.Add(rawRowText);
                        else if (i < 4 && reportHeaderTitle is null && inlineConclusion.Length == 0 &&
                            IsValidReportTypeLabel(rawRowText) && LooksLikeReportTitle(rawRowText))
                        {
                            reportHeaderTitle = rawRowText;
                            reportHeaderConfidence = orderedRow.All(block => block.Confidence.HasValue)
                                ? orderedRow.Average(block => block.Confidence) : null;
                            reportHeaderPage = pageGroup.Key;
                        }
                    }

                    pages.Add(new ReviewDocPageDto(pageGroup.Key, lines));
                }
            }

            if (indexSources && root.TryGetProperty("page_count", out var pageCount) &&
                pageCount.TryGetInt32(out var count) && root.TryGetProperty("pages", out var manifestPages) &&
                manifestPages.ValueKind == JsonValueKind.Array && manifestPages.GetArrayLength() == count)
            {
                // A verified image page can have no OCR text. Keep it in the existing page list.
                var textPages = pages.Select(page => page.Number).ToHashSet();
                for (var page = 1; page <= count; page++)
                    if (!textPages.Contains(page))
                        pages.Add(new(page, []));
                pages.Sort((left, right) => left.Number.CompareTo(right.Number));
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
                clinicalSummaryConf = diagnosisItems.All(d => d.HasMeasuredConfidence)
                    ? diagnosisItems.Average(d => d.Confidence) : null;
            }

            var studyNumber = studyNumbers.Count == 1 ? studyNumbers.Single() : default;
            return new DeidDiskPayload(
                pages,
                maskedCount,
                avgConfidence,
                reportHeaderTitle,
                reportHeaderConfidence,
                reportHeaderPage,
                studyNumber.Key,
                studyNumber.Value?.Confidence,
                studyNumber.Value?.Page,
                studyDate,
                studyDateConf,
                studyDatePage,
                specialty,
                specialtyConf,
                specialtyPage,
                clinicalSummary,
                clinicalSummaryConf,
                diagnosisItems,
                fallbackMrn) { OcrSources = ocrSources };
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height)? ReadOcrSourcePageSize(JsonElement manifest, int page)
    {
        try
        {
            var filename = FormattableString.Invariant($"page_{page:000}.png");
            return ReviewService.ValidatePreviewManifest(manifest, page, filename);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static bool TryReadOcrCoordinate(JsonElement value, out int coordinate)
    {
        coordinate = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out coordinate);
    }

    private static int[]? ReadOcrSourceBox(JsonElement value)
    {
        if (value.GetArrayLength() != 4) return null;
        var box = new int[4];
        for (var i = 0; i < box.Length; i++)
            if (!TryReadOcrCoordinate(value[i], out box[i]) || box[i] < 0) return null;
        return box[2] > box[0] && box[3] > box[1] ? box : null;
    }

    private static bool IsHospitalHeader(string value) =>
        value.Contains("醫院", StringComparison.Ordinal) ||
        value.Contains("醫學中心", StringComparison.Ordinal) ||
        value.Contains("診所", StringComparison.Ordinal) ||
        value.Contains("Hospital", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("Medical Center", StringComparison.OrdinalIgnoreCase);

    private static (string Label, string Value) SplitOcrLabel(string text)
    {
        var separator = text.IndexOfAny(['：', ':']);
        return separator < 0 ? (text.Trim(), string.Empty) :
            (text[..separator].Trim(), text[(separator + 1)..].Trim());
    }

    private static bool IsStudyNumberLabel(string label) => label.ToUpperInvariant() is
        "檢查單號" or "申請單號" or "報告編號" or "ACCESSION NO" or "ACCESSION NO." or "EXAM ID" or "ORDER NO" or "STUDY NUMBER";

    private static bool IsStudyNumberValue(string value) =>
        value.Length <= ReviewerFieldMaxLength("study_number") && IsOcrFieldValue(value) &&
        char.IsAsciiLetterOrDigit(value[0]) && value.Any(char.IsAsciiDigit) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.' or '#' or '+' or ':') &&
        !ObservationMetadataLabels.Contains(SplitOcrLabel(value).Label) &&
        !TryParseOcrDate(value, out _);

    private static bool IsOcrUiNoise(string text) =>
        text.Contains("回查詢畫面", StringComparison.Ordinal) ||
        text.Contains("調閱本報告影像", StringComparison.Ordinal) ||
        text.Contains("調閱所有影像", StringComparison.Ordinal) ||
        text.Contains("列印報告", StringComparison.Ordinal) ||
        text.Contains("關閉視窗", StringComparison.Ordinal);

    private static bool IsOcrFieldValue(string text) =>
        !string.IsNullOrWhiteSpace(text) &&
        text is not ("[DATE]" or "[HOSPITAL]" or "—") &&
        !text.Contains("[ID]", StringComparison.Ordinal) &&
        !text.Contains("[PERSON]", StringComparison.Ordinal) &&
        !IsOcrUiNoise(text);

    private static bool IsSectionTerminator(string header, string text) =>
        header.StartsWith("Endoscopic Findings", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Findings", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Procedure", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Technique", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Checker", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("Physician", StringComparison.OrdinalIgnoreCase) ||
        header is "檢查所見" or "影像所見" or "報告者" or "操作者" or "病歷號碼" or "病患姓名" or "檢查單號" ||
        text.Contains("醫師", StringComparison.Ordinal);

    private static bool LooksLikeReportTitle(string text) =>
        text.Contains("報告", StringComparison.Ordinal) || text.EndsWith("檢查", StringComparison.Ordinal) ||
        text.Contains("Report", StringComparison.OrdinalIgnoreCase);

    private static ExtractedDiagnosisItem CreateDiagnosis(string text, string lineKey, IEnumerable<OcrBlock> blocks)
    {
        var contributingBlocks = blocks.ToArray();
        return new(text, lineKey, contributingBlocks.Average(block => block.Confidence ?? 0.95),
            contributingBlocks.All(block => block.Confidence.HasValue));
    }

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
        var (date, confidence, _) = ReadVerifiedStudyDateSource(input);
        return (date, confidence);
    }

    private static (string? Date, double? Confidence, int? Page) ReadVerifiedStudyDateSource(
        IEnumerable<(int Page, int X, int Y, string Text, double Confidence)> input)
    {
        var blocks = input.ToArray();
        var labels = blocks.Where(block => IsExamDateLabel(SplitOcrLabel(block.Text).Label)).ToArray();
        if (labels.Length == 0)
            labels = blocks.Where(block => IsStudyDateLabel(SplitOcrLabel(block.Text).Label)).ToArray();
        if (labels.Length != 1) return (null, null, null);

        var anchor = labels[0];
        var (_, inlineValue) = SplitOcrLabel(anchor.Text);
        if (inlineValue.Length > 0)
            return TryParseOcrDate(inlineValue, out var inlineDate)
                ? DateResult(inlineDate, anchor.Confidence, anchor.Page) : (null, null, null);

        // Date boxes can start slightly below their labels. Do not cross into the next OCR row.
        var right = blocks.Where(b => b.Page == anchor.Page && b.X > anchor.X &&
            Math.Abs((long)b.Y - anchor.Y) <= 8).OrderBy(b => b.X).ToArray();
        if (right.Length == 0 || !TryParseOcrDate(right[0].Text, out var date) ||
            (right.Length > 1 && (right[1].X == right[0].X || TryParseOcrDate(right[1].Text, out _))))
            return (null, null, null);
        return DateResult(date, right[0].Confidence, anchor.Page);

        static (string, double?, int) DateResult(DateOnly date, double confidence, int page) =>
            (date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), confidence is >= 0 and <= 1 ? confidence : null, page);
    }

    private static bool IsExamDateLabel(string label) => label.ToUpperInvariant() is
        "檢查日期" or "執行日期" or "EXAM DATE" or "STUDY DATE";

    private static bool IsStudyDateLabel(string label) => IsExamDateLabel(label) ||
        label.ToUpperInvariant() is "報告日期" or "記錄日期" or "REPORT DATE";

    private static bool TryParseOcrDate(string text, out DateOnly date) => DateOnly.TryParseExact(
        text.Trim(), ["yyyy-M-d", "yyyy/M/d", "yyyy.M.d", "yyyyMMdd"],
        CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    internal static void ApplyEditsToEntities(ClinicalReport report, CaseReviewDetailDto detail, long reviewerId,
        bool markConfirmedAsApproved, CaseReviewDetailDto? current = null, ReviewerDecisionPolicy.Approval? approval = null)
    {
        foreach (var field in detail.RequiredFields)
        {
            if (current is not null && !(approval is not null && field.Key == "case_summary") &&
                string.IsNullOrWhiteSpace(field.Value) &&
                current.RequiredFields.Any(source => source.Key == field.Key && string.IsNullOrWhiteSpace(source.Value)))
                continue;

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
                    if (approval is not null || current?.AggregateSummaryPending != true)
                        report.CaseSummary = field.Value.Trim();
                    break;
            }
        }

        report.Comment = detail.Comment;

        var orderIndex = 1;
        foreach (var item in approval?.Results ?? detail.ImportantResults)
        {
            if (item.Rejected || (approval is null && (item.ProjectionOnly || item.Significance == ReviewSignificance.Undetermined ||
                item.Key.StartsWith("ai-finding-", StringComparison.Ordinal)))) continue;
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
                var identity = "review-result:" + (item.MeasurementKey ?? item.Key);
                var location = approval is null ? item.Source : identity;
                var exists = approval is null
                    ? report.CaseResults.Any(r => string.Equals(r.ResultText, title, StringComparison.Ordinal))
                    : report.CaseResults.Any(r => string.Equals(r.SourceLocation, identity, StringComparison.Ordinal));
                if (!exists)
                {
                    report.CaseResults.Add(new CaseResult
                    {
                        ReportId = report.ReportId,
                        ResultCategory = "DIAGNOSIS",
                        ResultName = "診斷結論",
                        ResultText = title,
                        SourceLocation = location.Length <= 300 ? location : location[..300],
                        ClinicalSignificance = item.Significance == ReviewSignificance.Undetermined ? null :
                            approval is null ? "SIGNIFICANT" : item.Significance.ToString().ToUpperInvariant(),
                        ResultOrder = orderIndex,
                        ConfidenceScore = (decimal?)item.Confidence,
                        ResultStatus = markConfirmedAsApproved ? "APPROVED" : "CONFIRMED",
                        ReviewedBy = reviewerId,
                        ReviewedAt = DateTime.Now
                    });
                }
            }
            orderIndex++;
        }

        if (current is not null) return;

        foreach (var obs in detail.Observations.Where(row => !row.ProjectionOnly))
        {
            var entity = report.ObservationResults.FirstOrDefault(o =>
                string.Equals(o.TestName, obs.Item, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.TestCode, obs.Item, StringComparison.OrdinalIgnoreCase));
            if (entity is not null)
            {
                entity.ValueText = obs.Value.Trim();
                entity.ValueNumber = ParseObservationNumber(entity.ValueText);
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

    private static string BuildTwCoreFhirBundleJson(ClinicalReport report, CaseReviewDetailDto detail,
        IReadOnlyCollection<ReviewObservationRowDto>? reviewedObservations = null,
        IReadOnlyList<ReviewImportantResultDto>? pressureSummaries = null)
    {
        var reviewedReportType = detail.RequiredFields
            .FirstOrDefault(field => field.Key is "reportType" or "report_type")?.Value;
        if (string.IsNullOrWhiteSpace(reviewedReportType))
            reviewedReportType = detail.ReportType;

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
        foreach (var obs in reviewedObservations ?? detail.Observations)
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
                    status = "final",
                    code = reviewedObservations is not null && obs is { CodeMapped: true, TestCode: { } code, CodingSystem: { } system }
                        ? new { text = obs.Item, coding = new[] { new { system, code } } }
                        : (object)new { text = obs.Item },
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
                code = new { text = reviewedReportType },
                subject = new { reference = patientRef },
                effectiveDateTime = report.StudyDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? report.UploadedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                result = obsRefs,
                conclusion = pressureSummaries is { Count: > 0 }
                    ? string.Join("\n", new[] { report.CaseSummary }.Concat(pressureSummaries.Select(item => item.Title.Trim()))
                        .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.Ordinal))
                    : report.CaseSummary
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
        "L" or "LOW" => ReviewObservationFlag.Low,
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
