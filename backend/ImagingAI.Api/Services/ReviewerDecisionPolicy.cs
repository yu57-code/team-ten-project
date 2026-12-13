using System.Text.RegularExpressions;
using ImagingAI.Api.Models;

namespace ImagingAI.Api.Services;

internal static class ReviewerDecisionPolicy
{
    internal sealed record Approval(List<ReviewObservationRowDto> Observations, List<ReviewImportantResultDto> Results,
        IReadOnlyList<ReviewImportantResultDto> PressureSummaries);

    public static string Summary(CaseReviewDetailDto detail) =>
        detail.RequiredFields.FirstOrDefault(field => field.Key == "case_summary")?.Value ?? "";

    public static bool UsesWorkflow(CaseReviewDetailDto detail) => detail.AggregateSummaryPending ||
        detail.Observations.Count > 0 || detail.ImportantResults.Count > 0 ||
        !string.IsNullOrWhiteSpace(Summary(detail)) || !string.IsNullOrWhiteSpace(detail.Comment) ||
        detail.RequiredFields.Any(field => field.Key == "case_summary" &&
            field.Hint is "GPT 待人工確認" or "僅供草稿覆核，來源證據不足");

    public static bool ValidRowDecision(string value, bool confirmed, bool rejected, string? reviewedValue) =>
        !(confirmed && rejected) && (confirmed ? reviewedValue == value : reviewedValue is null);

    public static bool ValidFindingDecision(string title, bool confirmed, bool rejected, string? reviewedTitle,
        bool evidenceReviewed) => !(rejected && (confirmed || evidenceReviewed)) &&
        (confirmed ? reviewedTitle is null || reviewedTitle == title : reviewedTitle is null);

    public static bool ValidDraft(CaseReviewDetailDto detail) =>
        (detail.ReviewedSummary is null || detail.ReviewedSummary == Summary(detail)) &&
        detail.Observations.All(row => ValidRowDecision(row.Value, row.Confirmed, row.Rejected, row.ReviewedValue)) &&
        detail.ImportantResults.All(item => ValidFindingDecision(item.Title, item.Confirmed, item.Rejected,
            item.ReviewedTitle, item.EvidenceReviewed)) &&
        CoherentMeasurements(detail);

    private static bool CoherentMeasurements(CaseReviewDetailDto detail)
    {
        var rows = detail.Observations.Where(row => row.MeasurementKey is not null).ToLookup(row => row.MeasurementKey!);
        if (rows.Any(group => group.Count(row => !row.Rejected) > 1 && group.Any(row => row.Confirmed))) return false;
        foreach (var item in detail.ImportantResults.Where(item => item.MeasurementKey is not null))
        {
            var group = rows[item.MeasurementKey!].ToArray();
            if (group.Length == 0) return false;
            var available = group.Where(row => !row.Rejected).Take(2).ToArray();
            var confirmed = available.Length == 1 && available[0].Confirmed;
            if (item.Rejected != (available.Length == 0) || item.Confirmed != confirmed ||
                (confirmed && item.Title != MeasurementText(available[0]))) return false;
        }
        return true;
    }

    public static string? ValidateApproval(CaseReviewDetailDto current, CaseReviewDetailDto submitted, out Approval? approval)
    {
        var blocks = ApprovalBlocks(current, submitted, out approval);
        return blocks.Count == 0 ? null : string.Join("\n", blocks.Select(block => block.Message));
    }

    internal static IReadOnlyList<ReviewApprovalBlockDto> ApprovalBlocks(
        CaseReviewDetailDto current, CaseReviewDetailDto submitted, out Approval? approval)
    {
        approval = null;
        var conflicts = submitted.Observations.Where(row => !row.Rejected && row.MeasurementKey is not null)
            .GroupBy(row => row.MeasurementKey).Where(group => group.Skip(1).Any())
            .Select(group => group.First()).ToArray();
        if (conflicts.Length > 0)
            return conflicts.Select(row => new ReviewApprovalBlockDto("measurement_conflict",
                $"檢查數值「{row.Item}」有多個採用來源，請先裁決。", "observations", row.Key, row.Item)).ToArray();
        if (!ValidDraft(submitted))
            return [new("invalid_review_decisions", "檢查數值、重要結果或摘要的覆核狀態不一致。")];

        var acceptedRows = submitted.Observations.Where(row => !row.Rejected).ToList();
        var acceptedResults = submitted.ImportantResults.Where(item => !item.Rejected).ToList();
        var blocks = new List<ReviewApprovalBlockDto>();
        foreach (var row in acceptedRows.Where(row => !row.Confirmed))
            blocks.Add(new("observation_unconfirmed", $"檢查數值「{row.Item}」尚未確認。", "observations", row.Key, row.Item));
        foreach (var item in acceptedResults.Where(item => !item.Confirmed))
            blocks.Add(new("finding_unconfirmed", "有重要結果尚未確認。", "importantResults", item.Key));
        if (submitted.ReviewedSummary != Summary(submitted))
            blocks.Add(new("summary_unconfirmed", "請明確核對摘要／結論，留空時也須確認。", "case_summary"));
        if (blocks.Count > 0) return blocks;
        if (acceptedRows.Count == 0 && acceptedResults.Count == 0 && string.IsNullOrWhiteSpace(Summary(submitted)))
            return [new("empty_approval", "尚無採用的檢查數值、重要結果或結論。")];
        if (!current.ReviewDraftVerified || !DecisionsMatch(current, submitted))
            return [new("draft_version_mismatch", "請先儲存這次人工覆核草稿，再送出相同版本。")];

        foreach (var row in acceptedRows)
        {
            if (ReviewerMeasurementProjection.IsFindingNoise(row.Value) || row.ProjectionOnly &&
                !ReviewerMeasurementProjection.ValidMeasurement(row.Item, row.Value.Trim(), row.Unit))
                blocks.Add(new("observation_value_invalid", $"檢查數值「{row.Item}」的修正值格式無法驗證。", "observations", row.Key, row.Item));
            else if (ObservationSourceProblem(current, row) is { } code)
                blocks.Add(new(code, $"檢查數值「{row.Item}」缺少與該值對應的可核對來源。", "observations", row.Key, row.Item));
        }
        if (blocks.Count > 0) return blocks;

        var supportedMeasurements = acceptedRows.ToArray();
        var rejectedRows = submitted.Observations.Where(row => row.Rejected).ToArray();
        var rejectedFindings = submitted.ImportantResults.Where(item => item.Rejected).ToArray();
        var pressureSummaries = new List<ReviewImportantResultDto>();
        var supportedFindings = new List<string>();
        foreach (var item in acceptedResults)
        {
            void Block(string code, string message) => blocks.Add(new(code, message, "importantResults", item.Key));

            if (string.IsNullOrWhiteSpace(item.Title) || ReviewerMeasurementProjection.IsFindingNoise(item.Title))
            {
                Block("finding_value_invalid", "採用的重要結果需要有效內容。");
                continue;
            }
            if (item.ReviewedTitle != item.Title)
            {
                Block("finding_unconfirmed", "請重新勾選已修正或從舊草稿還原的重要結果。");
                continue;
            }

            if (item.ProjectionOnly && item.MeasurementKey is null)
            {
                if (!item.EvidenceReviewed)
                {
                    Block("finding_evidence_unconfirmed", "請先核對重要結果的原始來源。");
                    continue;
                }

                var original = current.ImportantResults.FirstOrDefault(source => source.Key == item.Key);
                if (original?.ComparisonSourceKey is { } comparisonKey &&
                    ReviewerMeasurementProjection.IsAggregate(item.Title))
                {
                    if (!current.OcrSources.TryGetValue(comparisonKey, out var comparison) ||
                        current.PressureEvidence?.HasCompletePressureEvidence(comparison.Blocks) != true)
                        Block("pressure_evidence_incomplete", "請先核對原文：壓力彙總缺少完整單一表格及數值來源。");
                    else if (!current.PressureEvidence.SupportsPressureRanges(item.Title, comparison.Blocks))
                        Block("pressure_range_invalid", "請先核對原文：壓力彙總的欄位、單位、範圍格式或極值無法與原表核對。");
                    else
                        pressureSummaries.Add(item);
                    continue;
                }
            }

            if (item.ProjectionOnly && SourceProblem(current, item.Key, item.SourcePage, item.SourceLineKey) is { } sourceCode)
            {
                Block(sourceCode, "重要結果缺少有效的原文頁面、列或 OCR 區塊。");
                continue;
            }

            var matchedLine = MatchesCitedLine(current, item);
            var matchedMeasurement = supportedMeasurements.Any(row => MatchesMeasurement(item.Title, row) &&
                SharesValueBlock(current, item.Key, row.Key));
            if ((!matchedMeasurement && rejectedRows.Any(row => MatchesMeasurement(item.Title, row) ||
                    SharesValueBlock(current, item.Key, row.Key))) ||
                rejectedFindings.Any(rejected => NormalizeClaim(rejected.Title) == NormalizeClaim(item.Title)))
                Block("finding_rejected_claim", "重要結果與已選擇不採用的資料重疊，請核對採用來源。");
            else if (!matchedLine && !matchedMeasurement)
                Block("finding_claim_unverified", "重要結果的修正內容無法由引用原文或同一來源的採用數值驗證。");
            else if (matchedLine || matchedMeasurement)
                supportedFindings.Add(item.Title);
        }
        if (blocks.Count > 0) return blocks;

        var allowed = supportedFindings.Concat(pressureSummaries.Select(item => item.Title))
            .SelectMany(ClaimLines)
            .Where(claim => !rejectedRows.Any(row => MatchesMeasurement(claim, row)) &&
                            !rejectedFindings.Any(rejected => NormalizeClaim(rejected.Title) == claim))
            .ToHashSet(StringComparer.Ordinal);
        if (ReviewerSummaryEvidence.FindBlock(current, Summary(submitted), allowed,
                claim => supportedMeasurements.Any(row => MatchesMeasurement(NormalizeClaim(claim), row)),
                claim => rejectedRows.Any(row => MatchesMeasurement(NormalizeClaim(claim), row) ||
                    row.OriginalValue is { } original && MatchesMeasurement(NormalizeClaim(claim), row with { Value = original })),
                rejectedRows, rejectedFindings) is { } summaryBlock)
            blocks.Add(summaryBlock);
        if (!VerifiedText(submitted.Comment, allowed, supportedMeasurements))
            blocks.Add(new("comment_claim_unverified", "審核意見有無法對應已採用結果與來源的敘述，請逐項核對。", "comment"));
        if (blocks.Count == 0)
            approval = new(acceptedRows, acceptedResults, pressureSummaries);
        return blocks;
    }

    private static bool VerifiedText(string text, HashSet<string> accepted, ReviewObservationRowDto[] measurements)
    {
        bool Supported(string claim) => accepted.Contains(claim) || measurements.Any(row => MatchesMeasurement(claim, row));
        return ClaimLines(text).All(line => Supported(line) ||
            line.Contains(';') && line.Split(';').Select(NormalizeClaim).All(Supported));
    }

    // Only normalize presentation. Negation, comparative operators, and clinical words are retained.
    private static string NormalizeClaim(string text) =>
        Regex.Replace(text.Normalize(System.Text.NormalizationForm.FormKC).Trim().TrimEnd('。', '.'), @"\s+", " ").TrimEnd();

    private static IEnumerable<string> ClaimLines(string text) =>
        text.Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)).Select(NormalizeClaim);

    private static bool MatchesMeasurement(string claim, ReviewObservationRowDto row)
    {
        var name = ReviewerMeasurementProjection.Label(row.Item) switch
        {
            "HR" or "心率" or "心跳" => "HR|heart rate|pulse|心率|心跳",
            "BP" or "血壓" => "BP|blood pressure|血壓",
            "SPO2" or "血氧" => "SpO2|SpO₂|oxygen saturation|血氧",
            "RR" or "RESPIRATORY RATE" or "呼吸速率" => "RR|respiratory rate|呼吸速率",
            _ => Regex.Escape(NormalizeClaim(row.Item))
        };
        var value = Regex.Escape(NormalizeClaim(row.Value));
        var unit = Regex.Escape(NormalizeClaim(row.Unit));
        if (name.Length == 0 || value.Length == 0) return false;
        return Regex.IsMatch(NormalizeClaim(claim), $@"^(?i:{name})(?:\s*[:=為是]\s*|\s+(?i:was)\s+|\s+){value}\s*{unit}$",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    private static bool SharesValueBlock(CaseReviewDetailDto detail, string itemKey, string? rowKey) =>
        rowKey is not null && detail.OcrSources.TryGetValue(rowKey, out var row) && row.Blocks.FirstOrDefault() is { } anchor &&
        detail.OcrSources.TryGetValue(itemKey, out var item) &&
        item.Blocks.Any(block => block.Page == anchor.Page && block.BlockId == anchor.BlockId);

    public static string MeasurementText(ReviewObservationRowDto row) => $"{row.Item} {row.Value} {row.Unit}".TrimEnd();

    private static string? SourceProblem(CaseReviewDetailDto detail, string? key, int? page, string? line)
    {
        if (key is null || !detail.OcrSources.TryGetValue(key, out var group) || group.Blocks.Count == 0)
            return "source_missing";
        return group.Blocks.Any(block => block.Page == page && block.LineKey == line &&
            !string.IsNullOrWhiteSpace(block.BlockId) && block.Bbox is [var left, var top, var right, var bottom] &&
            left >= 0 && top >= 0 && right > left && bottom > top) ? null : "source_location_mismatch";
    }

    private static string? ObservationSourceProblem(CaseReviewDetailDto current, ReviewObservationRowDto row)
    {
        var problem = SourceProblem(current, row.Key, row.SourcePage, row.SourceLineKey);
        // Existing verified OCR rows may carry a line binding without a block group.
        if (!row.ProjectionOnly && problem == "source_missing" && row.SourceLineKey is { } line &&
            current.Pages.Any(page => page.Number == row.SourcePage &&
                page.Lines.Any(source => !source.IsPlaceholder && source.Key == line)))
            return null;
        return problem;
    }

    private static bool MatchesCitedLine(CaseReviewDetailDto detail, ReviewImportantResultDto result)
    {
        var sources = detail.OcrSources.GetValueOrDefault(result.Key);
        var title = NormalizeClaim(result.Title);
        return detail.Pages.Any(page => page.Lines.Any(line => !line.IsPlaceholder && NormalizeClaim(line.Text) == title &&
            (sources is null ? page.Number == result.SourcePage && line.Key == result.SourceLineKey :
                sources.Blocks.Any(block => block.Page == page.Number && block.LineKey == line.Key))));
    }

    private static bool DecisionsMatch(CaseReviewDetailDto a, CaseReviewDetailDto b) =>
        a.ReviewedSummary == b.ReviewedSummary && a.Comment == b.Comment &&
        a.RequiredFields.Select(item => item.Value).SequenceEqual(b.RequiredFields.Select(item => item.Value)) &&
        a.Observations.Select(row => (row.Key, row.Value, row.Confirmed, row.Rejected, row.ReviewedValue))
            .SequenceEqual(b.Observations.Select(row => (row.Key, row.Value, row.Confirmed, row.Rejected, row.ReviewedValue))) &&
        a.ImportantResults.Select(item => (item.Key, item.Title, item.Confirmed, item.Rejected, item.ReviewedTitle, item.EvidenceReviewed))
            .SequenceEqual(b.ImportantResults.Select(item => (item.Key, item.Title, item.Confirmed, item.Rejected, item.ReviewedTitle, item.EvidenceReviewed)));
}
