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
        detail.Observations.Count > 0 || detail.ImportantResults.Any(item => item.ProjectionOnly || item.Rejected) ||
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
        approval = null;
        if (!ValidDraft(submitted)) return "檢查數值、重要結果或摘要的覆核狀態不一致。";
        if (submitted.Observations.Any(row => !row.Rejected && !row.Confirmed) ||
            submitted.ImportantResults.Any(item => !item.Rejected && !item.Confirmed))
            return "請完成檢查數值及重要結果的覆核，並裁決所有衝突。";

        var acceptedRows = submitted.Observations.Where(row => !row.Rejected).ToList();
        var acceptedResults = submitted.ImportantResults.Where(item => !item.Rejected).ToList();
        if (acceptedRows.Count == 0 && acceptedResults.Count == 0 && string.IsNullOrWhiteSpace(Summary(submitted)))
            return "尚無採用的檢查數值、重要結果或結論。";
        if (submitted.ReviewedSummary != Summary(submitted)) return "請明確核對摘要／結論，留空時也須確認。";
        if (!current.ReviewDraftVerified || !DecisionsMatch(current, submitted))
            return "請先儲存這次人工覆核草稿，再送出相同版本。";

        foreach (var row in acceptedRows)
            if (ReviewerMeasurementProjection.IsFindingNoise(row.Value) ||
                row.ProjectionOnly && (!ReviewerMeasurementProjection.ValidMeasurement(row.Item, row.Value.Trim(), row.Unit) ||
                    !HasSource(current, row.Key, row.SourcePage, row.SourceLineKey)))
                return "採用的檢查數值缺少有效值或可核對來源。";

        var allowedMeasurements = acceptedRows.Select(MeasurementText).ToHashSet(StringComparer.Ordinal);
        var hasRejections = submitted.Observations.Any(row => row.Rejected) || submitted.ImportantResults.Any(item => item.Rejected);
        var rejectedItems = submitted.Observations.Where(row => row.Rejected).Select(row => row.Item)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var pressureSummaries = new List<ReviewImportantResultDto>();
        foreach (var item in acceptedResults)
        {
            if (string.IsNullOrWhiteSpace(item.Title) || ReviewerMeasurementProjection.IsFindingNoise(item.Title))
                return "採用的重要結果需要有效內容。";
            if (item.ReviewedTitle != item.Title) return "請重新勾選已修正或從舊草稿還原的重要結果。";
            if (item.ProjectionOnly && item.MeasurementKey is null && item.EvidenceReviewed &&
                current.ImportantResults.FirstOrDefault(source => source.Key == item.Key)?.ComparisonSourceKey is { } comparisonKey &&
                current.OcrSources.TryGetValue(comparisonKey, out var comparison) &&
                current.PressureEvidence?.SupportsPressureRanges(item.Title, comparison.Blocks) == true)
            {
                pressureSummaries.Add(item);
                continue;
            }
            if (item.ProjectionOnly && !HasSource(current, item.Key, item.SourcePage, item.SourceLineKey))
                return "有重要結果缺少可核對的原文來源，請裁決為不採用。";
            if (item.ProjectionOnly && item.MeasurementKey is null &&
                (!item.EvidenceReviewed || (!allowedMeasurements.Contains(item.Title) &&
                    (!MatchesCitedLine(current, item) || !SafeFreeText(item.Title, allowedMeasurements, rejectedItems, false))) ||
                    (item.EvidenceNote is not null && ReviewerMeasurementProjection.IsAggregate(item.Title))))
                return "請先核對原文，修正來源不足的彙總或選擇不採用。";
        }

        var allowedSummaryLines = new HashSet<string>(allowedMeasurements, StringComparer.Ordinal);
        foreach (var item in pressureSummaries)
            allowedSummaryLines.UnionWith(item.Title.Split('\n').Select(line => line.Trim()));
        foreach (var item in acceptedResults.Where(item => item.ProjectionOnly && item.MeasurementKey is null ||
            !item.ProjectionOnly && item.OriginalTitle == item.Title && MatchesCitedLine(current, item)))
            if (SafeFreeText(item.Title, allowedSummaryLines, rejectedItems, false)) allowedSummaryLines.Add(item.Title);

        var summaryError = SafeFreeText(Summary(submitted), allowedSummaryLines, rejectedItems, false)
            ? null : "摘要／結論包含已標記為不採用的項目，請移除或修正後重新核對摘要。";
        var commentError = SafeFreeText(submitted.Comment, allowedSummaryLines, rejectedItems, false)
            ? null : "審核意見包含已標記為不採用的項目，請修正審核意見。";
        if (summaryError is not null && commentError is not null) return $"{summaryError}\n{commentError}";
        if ((summaryError ?? commentError) is { } textError) return textError;

        approval = new(acceptedRows, acceptedResults, pressureSummaries);
        return null;
    }

    public static string MeasurementText(ReviewObservationRowDto row) => $"{row.Item} {row.Value} {row.Unit}".TrimEnd();

    private static bool HasSource(CaseReviewDetailDto detail, string? key, int? page, string? line) =>
        key is not null && page is not null && line is not null &&
        detail.OcrSources.TryGetValue(key, out var group) &&
        group.Blocks.Any(block => block.Page == page && block.LineKey == line);

    private static bool MatchesCitedLine(CaseReviewDetailDto detail, ReviewImportantResultDto result)
    {
        var sources = detail.OcrSources.GetValueOrDefault(result.Key);
        var title = result.Title.Trim();
        return detail.Pages.Any(page => page.Lines.Any(line => !line.IsPlaceholder && line.Text.Trim() == title &&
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

    private static bool SafeFreeText(string text, HashSet<string> accepted, string[] rejectedItems, bool requireTraceableLines)
    {
        foreach (var raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim().Normalize(System.Text.NormalizationForm.FormKC);
            if (line.Length == 0) continue;
            if (accepted.Any(value => value.Normalize(System.Text.NormalizationForm.FormKC) == line)) continue;
            if (requireTraceableLines ||
                rejectedItems.Any(item => Regex.IsMatch(line, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(item)}(?![\p{{L}}\p{{N}}])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))) return false;
        }
        return true;
    }
}
