using System.Text.RegularExpressions;
using ImagingAI.Api.Models;

namespace ImagingAI.Api.Services;

internal static class ReviewerDecisionPolicy
{
    internal sealed record Approval(List<ReviewObservationRowDto> Observations, List<ReviewImportantResultDto> Results,
        IReadOnlyList<ReviewImportantResultDto> PressureSummaries)
    {
        internal IReadOnlyList<ReviewApprovalBlockDto> Warnings { get; init; } = [];
        internal IReadOnlyList<ReviewOcrSourceDto> SummaryWarningSources { get; init; } = [];
        internal IReadOnlyDictionary<string, IReadOnlyList<ReviewOcrSourceDto>> FindingWarningSources { get; init; } =
            new Dictionary<string, IReadOnlyList<ReviewOcrSourceDto>>();
    }

    private static readonly Regex LungNodule = new(
        @"^(?:(?<side>left|right) (?:lung|pulmonary) nodule|(?:pulmonary )?nodule in (?:the )?(?<side>left|right) lung)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex MeasurementGroupHeading = new(
        @"^(?:vital signs|measurements|observations)(?: recorded)?(?: include[d]?)?(?:\s*:\s*|\s+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex MeasurementGroupSeparator = new(
        @"\s*(?:,|;|、)\s*(?:and\s+)?|\s+and\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Summary(CaseReviewDetailDto detail) =>
        detail.RequiredFields.FirstOrDefault(field => field.Key == "case_summary")?.Value ?? "";

    internal static bool HasAdoptedData(CaseReviewDetailDto detail) => Summary(detail).Split('\n').Any(line =>
        line.Trim() is not ("" or ReviewerSummaryEvidence.SummaryLabel or ReviewerSummaryEvidence.ConclusionLabel)) ||
        detail.Observations.Any(row => !row.Rejected) || detail.ImportantResults.Any(item => !item.Rejected);

    internal static ReviewApprovalBlockDto EmptyApproval() => new("empty_approval", "尚無採用的檢查數值、重要結果或結論。");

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
        if (!HasAdoptedData(submitted))
            return [EmptyApproval()];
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
        var warnings = new List<ReviewApprovalBlockDto>();
        var findingWarningSources = new Dictionary<string, IReadOnlyList<ReviewOcrSourceDto>>(StringComparer.Ordinal);
        var summaryWarningSources = new List<ReviewOcrSourceDto>();
        var manualSources = new Dictionary<string, string>(StringComparer.Ordinal);
        var verifiedBlocks = current.DevelopmentManualReview && current.SummaryEvidence?.Matches(current) == true
            ? current.SummaryEvidence!.Blocks.ToLookup(block => (block.Page, block.BlockId)) : null;
        var rejectedBlocks = rejectedFindings.SelectMany(item => current.OcrSources.GetValueOrDefault(item.Key)?.Blocks ?? [])
            .Select(block => (block.Page, block.BlockId)).ToHashSet();
        var rejectedClaims = rejectedFindings.SelectMany(item => new[] { item.Title, item.OriginalTitle }).OfType<string>()
            .Select(ManualClaimKey).ToHashSet(StringComparer.Ordinal);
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
            else
            {
                var claimKey = ManualClaimKey(item.Title);
                var sources = verifiedBlocks is not null && SourceProblem(current, item.Key, item.SourcePage, item.SourceLineKey) is null
                    ? current.OcrSources[item.Key].Blocks : [];
                var eligibleSources = sources.Count > 0 && !rejectedClaims.Contains(claimKey) &&
                    sources.All(block => !rejectedBlocks.Contains((block.Page, block.BlockId)) &&
                        verifiedBlocks![(block.Page, block.BlockId)].Any(original => original == block));
                var matchesReport = eligibleSources && ManualReportStatement(item.Title) is { } core &&
                    MatchesCompleteCitedStatement(current, sources, verifiedBlocks!, core);
                var measurementSources = eligibleSources && !matchesReport && !matchedLine && !matchedMeasurement && item.EvidenceReviewed
                    ? MatchCitedMeasurementGroup(current, item.Title, sources, supportedMeasurements, verifiedBlocks!, rejectedBlocks) : [];
                if (eligibleSources && item.EvidenceReviewed && !matchedLine && !matchedMeasurement &&
                    !matchesReport && measurementSources.Count == 0 && current.PressureEvidence is { } projection)
                {
                    measurementSources = MatchPressurePair(projection, item.Title, sources);
                    if (measurementSources.Count == 0) measurementSources = projection.FindSupplyEvidence(item.Title, sources);
                    if (measurementSources.Any(block => rejectedBlocks.Contains((block.Page, block.BlockId)) ||
                        !verifiedBlocks![(block.Page, block.BlockId)].Contains(block)))
                        measurementSources = [];
                }
                var manuallyReviewed = !matchedLine && !matchedMeasurement && item.EvidenceReviewed &&
                    (matchesReport || measurementSources.Count > 0);
                if (manuallyReviewed)
                {
                    findingWarningSources[item.Key] = matchesReport ? sources : measurementSources;
                    warnings.Add(new("finding_manual_review", "重要結果已由人工核對原文。整句未通過自動語意驗證。", "importantResults", item.Key));
                }
                else if (!matchedLine && !matchedMeasurement)
                {
                    Block("finding_claim_unverified", "重要結果的修正內容無法由引用原文或同一來源的採用數值驗證。" +
                        (current.DevelopmentManualReview ? "請修正未受原文支持的內容並重新確認，或選擇不採用。" : ""));
                    continue;
                }
                if (manuallyReviewed || eligibleSources && matchedLine &&
                    MatchesCompleteCitedStatement(current, sources, verifiedBlocks!, ManualEvidenceKey(item.Title)))
                    manualSources.TryAdd(claimKey, item.Key);
                // Manually reviewed claims cannot be reused as automatically verified evidence.
                if (!manuallyReviewed) supportedFindings.Add(item.Title);
            }
        }
        if (blocks.Count > 0) return blocks;

        var allowed = supportedFindings.Concat(pressureSummaries.Select(item => item.Title))
            .SelectMany(ClaimLines)
            .Where(claim => !rejectedRows.Any(row => MatchesMeasurement(claim, row)) &&
                            !rejectedFindings.Any(rejected => NormalizeClaim(rejected.Title) == claim))
            .ToHashSet(StringComparer.Ordinal);
        blocks.AddRange(ReviewerSummaryEvidence.FindBlocks(current, Summary(submitted), allowed,
                claim => supportedMeasurements.Any(row => MatchesMeasurement(NormalizeClaim(claim), row)),
                claim => rejectedRows.Any(row => MatchesMeasurement(NormalizeClaim(claim), row) ||
                    row.OriginalValue is { } original && MatchesMeasurement(NormalizeClaim(claim), row with { Value = original })),
                rejectedRows, rejectedFindings, verifiedBlocks is null ? null : claim =>
                {
                    if (!manualSources.TryGetValue(ManualClaimKey(claim), out var key))
                    {
                        var groups = supportedMeasurements
                            .Where(row => row.Key is not null && row.MeasurementKey is not null &&
                                !rejectedRows.Any(rejected => MatchesMeasurement(MeasurementText(row), rejected)) &&
                                !rejectedFindings.Any(rejected => MatchesMeasurement(NormalizeClaim(rejected.Title), row) ||
                                    rejected.OriginalTitle is { } original && MatchesMeasurement(NormalizeClaim(original), row)) &&
                                current.OcrSources.GetValueOrDefault(row.Key)?.Blocks.FirstOrDefault() is { } anchor &&
                                verifiedBlocks[(anchor.Page, anchor.BlockId)].Any(original => original == anchor))
                            .GroupBy(row => (row.SourcePage, row.SourceLineKey))
                            .Select(group => MatchMeasurementGroup(claim, group))
                            .Where(group => group.Count > 0).Take(2).ToArray();
                        if (groups is not [var one]) return false;
                        key = one[0].Key;
                        summaryWarningSources.AddRange(one.Select(row => current.OcrSources[row.Key!].Blocks[0]));
                    }
                    warnings.Add(new("summary_manual_review", "摘要敘述已由人工核對原文。整句未通過自動語意驗證。", "case_summary", key));
                    return true;
                }, verifiedBlocks is null ? null : ManualClaimKey, sources =>
                {
                    summaryWarningSources.AddRange(sources);
                    warnings.Add(new("summary_manual_review", "摘要敘述已由人工核對原文。整句未通過自動語意驗證。", "case_summary"));
                }));
        if (!VerifiedText(submitted.Comment, allowed, supportedMeasurements))
            blocks.Add(new("comment_claim_unverified", "審核意見有無法對應已採用結果與來源的敘述，請逐項核對。", "comment"));
        if (blocks.Count == 0)
            approval = new(acceptedRows, acceptedResults, pressureSummaries)
            {
                Warnings = warnings.Distinct().ToArray(),
                FindingWarningSources = findingWarningSources,
                SummaryWarningSources = summaryWarningSources.DistinctBy(source => (source.Page, source.BlockId)).ToArray()
            };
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

    private static string? ManualReportStatement(string text)
    {
        // Strip only an attribution frame. Every clinical word, qualifier and number must
        // still match the complete, cited OCR statement.
        var normalized = NormalizeClaim(text);
        foreach (var prefix in new[] { "The report documents ", "The report notes ", "報告記載：" })
        {
            var label = prefix.Normalize(System.Text.NormalizationForm.FormKC);
            if (normalized.StartsWith(label, StringComparison.OrdinalIgnoreCase))
                return ManualEvidenceKey(normalized[label.Length..]);
        }
        return LungNodule.IsMatch(normalized) ? ManualEvidenceKey(normalized) : null;
    }

    private static string ManualEvidenceKey(string text)
    {
        var normalized = NormalizeClaim(text);
        var nodule = LungNodule.Match(normalized);
        return nodule.Success ? $"lung-nodule:{nodule.Groups["side"].Value.ToLowerInvariant()}" : "literal:" + normalized;
    }

    private static string ManualClaimKey(string text) => ManualReportStatement(text) ?? ManualEvidenceKey(text);

    private static bool MatchesCompleteCitedStatement(CaseReviewDetailDto current, IReadOnlyList<ReviewOcrSourceDto> cited,
        ILookup<(int Page, string BlockId), ReviewOcrSourceDto> index, string claim)
    {
        var byLine = index.SelectMany(group => group).ToLookup(block => (block.Page, block.LineKey));
        foreach (var group in cited.GroupBy(block => (block.Page, block.LineKey)))
        {
            var complete = byLine[group.Key].OrderBy(block => block.Bbox[0]).ToArray();
            if (!complete.All(group.Contains)) continue;
            var original = string.Join(' ', complete.Select(block => block.Text));
            if (ManualEvidenceKey(original) == claim && current.Pages.Any(page => page.Number == group.Key.Page &&
                page.Lines.Any(line => line.Key == group.Key.LineKey && !line.IsPlaceholder &&
                    NormalizeClaim(line.Text) == NormalizeClaim(original)))) return true;
        }
        return false;
    }

    private static IReadOnlyList<ReviewOcrSourceDto> MatchCitedMeasurementGroup(CaseReviewDetailDto current, string text,
        IReadOnlyList<ReviewOcrSourceDto> cited, IReadOnlyList<ReviewObservationRowDto> accepted,
        ILookup<(int Page, string BlockId), ReviewOcrSourceDto> verified,
        HashSet<(int Page, string BlockId)> rejected)
    {
        var source = cited[0];
        if (cited.Any(block => block.Page != source.Page || block.LineKey != source.LineKey))
            return [];
        var rows = MatchMeasurementGroup(text, accepted.Where(row => row.Key is not null &&
            row.MeasurementKey is not null && row.SourcePage == source.Page && row.SourceLineKey == source.LineKey &&
            current.OcrSources.GetValueOrDefault(row.Key)?.Blocks.FirstOrDefault() is { } anchor &&
            !rejected.Contains((anchor.Page, anchor.BlockId)) && verified[(anchor.Page, anchor.BlockId)].Contains(anchor)));
        var anchors = rows.Select(row => current.OcrSources[row.Key!].Blocks[0]).Distinct().ToArray();
        return anchors.Length == rows.Count && cited.All(anchors.Contains) ? anchors : [];
    }

    private static IReadOnlyList<ReviewOcrSourceDto> MatchPressurePair(ReviewerMeasurementProjection projection,
        string text, IReadOnlyList<ReviewOcrSourceDto> cited)
    {
        // Use the existing verified row and measurement matcher. Do not infer a site, time or missing reading.
        var matches = projection.PressureRows.Where(row => row.Site is not null &&
            row.Title.Text.Trim().EndsWith("(mmHg)", StringComparison.OrdinalIgnoreCase) &&
            cited.Contains(row.Sys) && cited.Contains(row.Dias) &&
            cited.All(block => block == row.Sys || block == row.Dias || block == row.Site ||
                block == row.Time || block == row.Title) &&
            MatchesMeasurement(NormalizeClaim(text), new ReviewObservationRowDto
            {
                Item = $"{row.Site.Text} pressure", Value = $"{row.Sys.Text}/{row.Dias.Text}", Unit = "mmHg"
            })).Take(2).ToArray();
        return matches is [var match] ? [match.Title, match.Time, match.Site!, match.Sys, match.Dias] : [];
    }

    private static IReadOnlyList<ReviewObservationRowDto> MatchMeasurementGroup(string text,
        IEnumerable<ReviewObservationRowDto> accepted)
    {
        var clinicalText = MeasurementGroupHeading.Replace(NormalizeClaim(text), "", 1);
        var clauses = MeasurementGroupSeparator.Split(clinicalText);
        if (clauses.Length < 2) return [];
        var available = accepted.Where(row => row.OriginalValue is { } original &&
            ReviewerMeasurementProjection.SameValue(original, row.Value)).ToArray();
        var matched = new List<ReviewObservationRowDto>();
        foreach (var part in clauses)
        {
            // Allow presentation words around complete item/value/unit tuples, never clinical qualifiers.
            var clause = Regex.Replace(part.Trim(), @"^(?:a|an)\s+|\s+of(?=\s+\d)", "", RegexOptions.IgnoreCase);
            var matching = available.Where(row => MatchesMeasurement(clause, row)).Take(2).ToArray();
            if (matching is not [var row] || matched.Contains(row)) return [];
            matched.Add(row);
        }
        return matched;
    }

    private static bool MatchesCitedLine(CaseReviewDetailDto detail, ReviewImportantResultDto result, string? claim = null)
    {
        var sources = detail.OcrSources.GetValueOrDefault(result.Key);
        var title = NormalizeClaim(claim ?? result.Title);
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
