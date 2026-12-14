using System.Text.RegularExpressions;
using ImagingAI.Api.Models;

namespace ImagingAI.Api.Services;

internal static class ReviewerSummaryEvidence
{
    internal const string SummaryLabel = "【GPT 摘要】";
    internal const string ConclusionLabel = "【原報告結論】";

    private static readonly Regex Sentences = new(@"[。；;\n]|(?<=\.)[ \t]+");
    private static readonly Regex JoinedClaims = new(@"(?:,\s+and\s+|，且|，並且)", RegexOptions.IgnoreCase);
    private static readonly Regex ConclusionHeading = new(
        @"^(?:Conclusion|Impression|結論|診斷結論|影像印象|判讀結論)(?:\s*[:：]\s*|$)(?<text>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ClinicalSection = new(
        @"^(?:Findings|Results|Indications?|Procedural outcome|檢查所見|檢查結果|適應症|處置結果)\s*[:：]\s*(?<text>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Quantities = new(@"\d+(?:\.\d+)?");
    // These categories require substantiation even in manual review. Unmatched prose
    // outside these categories is an automation limitation, not an adverse finding.
    private static readonly Regex ClinicalAssertion = new(
        """
        \b(?:
            diagnos(?:is|es|ed|tic)|(?:the\s+)?patient\s+(?:has|suffers\s+from|presents\s+with)
          | recommend(?:s|ed|ation|ations)?|advis(?:e|es|ed)|prescrib(?:e|es|ed)|should|must\s+(?:take|receive)
          | administer|discontinue|(?:start|continue|stop)\s+taking|treat\s+with
          | dose|dosage|cancer|carcinoma|malignan\w*|tumou?rs?|nodules?|stenosis|pneumothorax|effusion
          | hypertens\w*|diabet\w*|heart\s+failure|infarct\w*|thrombo\w*|fractures?|infections?
          | COPD|asthma|pneumonia|stroke|sepsis|arrhythmia|ischemia
          | success(?:ful(?:ly)?)?|implanted|deployed|no\s+(?:acute\s+)?abnormalit\w*
          | negative\s+for|positive\s+for|no\s+evidence\s+of|rules?\s+out
          | (?:PCI|angioplasty|stenting|revascularization|surgery)\s+(?:was\s+)?(?:performed|completed)
        )\b
        | 確診|診斷|罹患|患有|建議|應服|應給予|給予|開始服用|停藥|處方|劑量|癌|腫瘤|結節|狹窄|氣胸|積液|高血壓|糖尿病
        | 心衰|心臟衰竭|梗塞|血栓|骨折|感染|氣喘|肺炎|中風|敗血症|心律不整|缺血
        | 未見異常|陰性|陽性|成功|已置入|已植入|已完成(?:手術|介入|治療)
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace,
        TimeSpan.FromMilliseconds(100));
    private static readonly Regex ClinicalQuantity = new(
        @"\d[\d./]*(?:\s*[-–—~～至]\s*\d[\d./]*)?\s*(?:%|mmHg\b|kPa\b|BPM\b|°[CF]\b|mmol/L\b|mg/(?:dL|L|kg)\b|\b(?:mm|cm|mL|mg|mcg)\b)|\b(?:BP|HR|SpO2|MAP|LVEF)\s*[:=：]?\s*\d|(?:血壓|血氧|心率|心跳|體溫|射出分率)(?:為|：|:)?\s*\d",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    // Each template consumes the full claim and retains every clinical argument. Generic claims use exact evidence.
    private static readonly (Regex Pattern, string Format)[] EquivalentClaims =
    [
        Rule(@"Coronary angiography (?:found|showed|identified) (?<value>\d{1,3}(?:\.\d+)?)\s*%\s+(?<site>LM|LAD|LCX|RCA|left anterior descending artery) stenosis",
            "angiography ${site} ${value}%"),
        Rule(@"(?:(?:After PCI|Post-PCI),? residual (?<site>LM|LAD|LCX|RCA|left anterior descending artery) stenosis(?: was|:)?\s*(?<value>\d{1,3}(?:\.\d+)?)\s*%|Residual (?<site>LM|LAD|LCX|RCA|left anterior descending artery) stenosis(?: was|:)?\s*(?<value>\d{1,3}(?:\.\d+)?)\s*% after PCI)",
            "post-PCI residual ${site} ${value}%"),
        Rule(@"(?:LVEF|left ventricular ejection fraction)(?: was| is|:|為)?\s*(?<value>\d{1,3}(?:\.\d+)?)\s*%",
            "LVEF ${value}%"),
        Rule(@"SYNTAX score(?: was| is|:)?\s*(?<value>\d+(?:\.\d+)?)", "SYNTAX score ${value}"),
        Rule(@"左心室射出分率(?:為|:)\s*(?<value>\d{1,3}(?:\.\d+)?)\s*%",
            "LVEF ${value}%")
    ];

    internal static IReadOnlyList<ReviewApprovalBlockDto> FindBlocks(CaseReviewDetailDto current, string text,
        IEnumerable<string> accepted, Func<string, bool> acceptedMeasurement, Func<string, bool> rejectedMeasurement,
        IReadOnlyList<ReviewObservationRowDto> rejectedRows, IReadOnlyList<ReviewImportantResultDto> rejectedFindings,
        Func<string, bool>? manuallySupported = null, Func<string, string>? manualKey = null,
        Action<IReadOnlyList<ReviewOcrSourceDto>>? recordManualSource = null,
        Action<IReadOnlyList<ReviewOcrSourceDto>>? recordManualConclusion = null,
        Action<bool, IReadOnlyList<int>>? recordPageReview = null)
    {
        var evidence = ReadEvidence(current);
        var excludedLines = new HashSet<(int?, string?)>();
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var rejectedManual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in rejectedFindings)
        {
            Exclude(finding.Key, finding.SourcePage, finding.SourceLineKey);
            foreach (var title in new[] { finding.Title, finding.OriginalTitle })
                if (!string.IsNullOrWhiteSpace(title))
                    foreach (var claim in Claims(title).Prepend(title))
                    {
                        rejected.Add(ClaimKey(claim));
                        if (manualKey is not null) rejectedManual.Add(manualKey(claim));
                    }
        }
        foreach (var row in rejectedRows) Exclude(row.Key, row.SourcePage, row.SourceLineKey);
        foreach (var row in current.Observations.Where(row => row.OriginalValue is not null && row.OriginalValue != row.Value))
            Exclude(row.Key, row.SourcePage, row.SourceLineKey);
        foreach (var finding in current.ImportantResults.Where(item => item.OriginalTitle is not null && item.OriginalTitle != item.Title))
            Exclude(finding.Key, finding.SourcePage, finding.SourceLineKey);

        var acceptedKeys = accepted.Select(ClaimKey).ToHashSet(StringComparer.Ordinal);
        var reportClaims = evidence.Where(source => !source.Conclusion && !Excluded(source))
            .Select(source => EquivalentKey(source.Text)).OfType<string>().Distinct(StringComparer.Ordinal)
            .ToLookup(MeasurementContext, StringComparer.Ordinal);
        var manualEvidence = manualKey is null ? [] : ReadEvidence(current, includeSplitClinicalLines: true)
            .Where(source => !Excluded(source)).ToArray();
        var explicitManualSources = manualEvidence.Where(source => !source.Conclusion).ToArray();
        var manualReport = manualKey is null ? null : explicitManualSources.ToLookup(source => manualKey(source.Text), StringComparer.Ordinal);
        var manualQuantities = explicitManualSources.Select(source => EquivalentKey(source.Text)).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToLookup(MeasurementContext, StringComparer.Ordinal);

        bool Rejected(string claim) => rejected.Contains(ClaimKey(claim)) || rejectedMeasurement(claim) ||
            manualKey is not null && rejectedManual.Contains(manualKey(claim));
        bool ContainsRejected(string text) => Rejected(text) ||
            Claims(text).Any(claim => Rejected(claim) || JoinedClaims.Split(claim).Any(Rejected));
        bool Supported(string claim) => !ContainsRejected(claim) &&
            (acceptedKeys.Contains(ClaimKey(claim)) || acceptedMeasurement(claim) ||
                EquivalentKey(claim) is { } key && reportClaims[MeasurementContext(key)].Take(2).SequenceEqual([key]));

        var summary = new List<string>();
        var conclusion = new List<string>();
        var inConclusion = false;
        var sawSummaryLabel = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(SummaryLabel, StringComparison.Ordinal) && !sawSummaryLabel && !inConclusion && summary.Count == 0)
            {
                sawSummaryLabel = true;
                line = line[SummaryLabel.Length..].TrimStart();
            }
            else if (!inConclusion && line.StartsWith(ConclusionLabel, StringComparison.Ordinal))
            {
                inConclusion = true;
                line = line[ConclusionLabel.Length..].TrimStart();
            }
            else if (!inConclusion && ConclusionHeading.Match(line) is { Success: true } heading)
            {
                inConclusion = true;
                line = heading.Groups["text"].Value;
            }

            if (line.Length > 0) (inConclusion ? conclusion : summary).Add(line);
        }

        var blocks = new List<ReviewApprovalBlockDto>();
        blocks.AddRange(ValidateSummary());
        var conclusionText = string.Join("\n", conclusion);
        if (inConclusion && (conclusion.Count == 0 || ContainsRejected(conclusionText) ||
            !evidence.Any(source => source.Conclusion && !Excluded(source) &&
                Normalize(source.Text) == Normalize(conclusionText))))
        {
            var matching = recordManualConclusion is null || conclusion.Count == 0 || ContainsRejected(conclusionText) ? [] :
                manualEvidence.Where(source => source.Conclusion &&
                    Normalize(source.Text) == Normalize(conclusionText)).Take(2).ToArray();
            if (matching is [var source])
                recordManualConclusion!(source.Lines);
            else if (recordPageReview is not null && conclusion.Count > 0 && !ContainsRejected(conclusionText) &&
                FindPublishedConclusionPages() is { Length: > 0 } pages)
                recordPageReview(true, pages);
            else
                blocks.Add(Block(conclusionText, conclusion: true, "無法對應有效的原報告結論或印象，或包含已不採用的結果"));
        }
        return blocks;

        IEnumerable<ReviewApprovalBlockDto> ValidateSummary()
        {
            foreach (var line in summary)
            {
                if (Supported(line)) continue;
                foreach (var claim in Claims(line).DefaultIfEmpty(line))
                {
                    if (Supported(claim)) continue;
                    var rejectedClaim = ContainsRejected(claim);
                    if (!rejectedClaim)
                    {
                        var joined = JoinedClaims.Split(claim);
                        if (joined.Length > 1 && joined.All(part => EquivalentKey(part) is not null && Supported(part))) continue;
                        if (manuallySupported?.Invoke(claim) == true) continue;
                        var sources = manualReport?[manualKey!(claim)].Take(2).ToArray();
                        if (sources is [var source] &&
                            (EquivalentKey(claim) is not { } typed ||
                                manualQuantities[MeasurementContext(typed)].Take(2).SequenceEqual([typed])))
                        {
                            recordManualSource?.Invoke(source.Lines);
                            continue;
                        }
                        if (recordPageReview is not null && EquivalentKey(claim) is null)
                        {
                            var presentation = ProsePresentationKey(claim);
                            var pages = current.Pages.Where(page => page.Lines.Any(line =>
                                !line.IsPlaceholder && !excludedLines.Contains((page.Number, line.Key)) &&
                                ClinicalSection.Match(line.Text.Trim()) is { Success: true } section &&
                                SafeEvidenceText(section.Groups["text"].Value) &&
                                ProsePresentationKey(section.Groups["text"].Value) == presentation))
                                .Select(page => page.Number).Distinct().Order().ToArray();
                            if (pages.Length == 0 && !RequiresClinicalEvidence(claim))
                                pages = current.Pages.Select(page => page.Number).Distinct().Order().ToArray();
                            if (pages.Length > 0)
                            {
                                recordPageReview(false, pages);
                                continue;
                            }
                        }
                    }
                    yield return Block(claim, conclusion: false, rejectedClaim ? "與已選擇不採用的結果相符" :
                        EquivalentKey(claim) is { } key && reportClaims.Contains(MeasurementContext(key))
                            ? "原文有同項結果，但數值不符或有多個可能的讀值"
                            : recordPageReview is not null
                                ? "含有仍需原文支持的具體臨床主張或量測"
                                : "缺少可定位且語意、數值和條件一致的來源");
                    if (recordPageReview is null) yield break;
                }
            }
        }

        int[] FindPublishedConclusionPages()
        {
            var expected = ProsePresentationKey(conclusionText);
            var typed = EquivalentKey(conclusionText);
            bool Matches(string candidate)
            {
                var actual = ProsePresentationKey(candidate);
                return actual == expected || typed is not null && EquivalentKey(candidate) == typed;
            }

            var matches = new List<int>();
            foreach (var page in current.Pages)
            {
                for (var i = 0; i < page.Lines.Count; i++)
                {
                    var line = page.Lines[i];
                    if (line.IsPlaceholder || excludedLines.Contains((page.Number, line.Key)) ||
                        ConclusionHeading.Match(line.Text.Trim()) is not { Success: true } heading) continue;
                    var content = heading.Groups["text"].Value;
                    if (content.Length == 0 && i + 1 < page.Lines.Count)
                    {
                        var next = page.Lines[i + 1];
                        if (!next.IsPlaceholder && !excludedLines.Contains((page.Number, next.Key)) &&
                            !next.IsHeading && !next.Text.Contains(':') && !next.Text.Contains('：'))
                            content = next.Text;
                    }
                    if (SafeEvidenceText(content) && Matches(content)) matches.Add(page.Number);
                }
            }
            return matches.Distinct().Order().ToArray();
        }

        bool Excluded(Source source) => source.Lines.Any(line => excludedLines.Contains((line.Page, line.LineKey)));

        void Exclude(string? key, int? page, string? line)
        {
            excludedLines.Add((page, line));
            if (key is not null && current.OcrSources.TryGetValue(key, out var group))
                foreach (var block in group.Blocks) excludedLines.Add((block.Page, block.LineKey));
        }
    }

    private sealed record Source(string Text, bool Conclusion, ReviewOcrSourceDto[] Lines);

    private static List<Source> ReadEvidence(CaseReviewDetailDto detail, bool includeSplitClinicalLines = false)
    {
        var result = new List<Source>();
        if (detail.SummaryEvidence is not { } index || !index.Matches(detail)) return result;

        var blocks = index.Blocks.ToLookup(block => (block.Page, block.LineKey));
        foreach (var page in detail.Pages)
        {
            ReviewOcrSourceDto? heading = null;
            foreach (var line in page.Lines)
            {
                var prior = heading;
                heading = null;
                if (line.IsPlaceholder || line.Key is not { } key) continue;
                var matches = blocks[(page.Number, key)].Take(2).ToArray();
                // The development path can reconstruct a whole explicitly labelled narrative row.
                // It cannot infer a result from adjacent cells or a partial row.
                if (includeSplitClinicalLines && matches.Length > 1)
                {
                    var row = blocks[(page.Number, key)].OrderBy(block => block.Bbox[0]).ToArray();
                    var complete = string.Join(' ', row.Select(block => block.Text));
                    if (row.All(ValidBox) && Normalize(complete) == Normalize(line.Text))
                    {
                        var conclusionMarker = ConclusionHeading.Match(complete);
                        var section = conclusionMarker.Success ? conclusionMarker : ClinicalSection.Match(complete);
                        if (section.Success && SafeEvidenceText(section.Groups["text"].Value))
                            result.Add(new(section.Groups["text"].Value, conclusionMarker.Success, row));
                    }
                    continue;
                }
                if (matches is not [var block] ||
                    !ValidBox(block) || block.Text.Trim() != line.Text.Trim()) continue;

                var text = block.Text.Trim();
                if (!SafeEvidenceText(text)) continue;
                if (ConclusionHeading.Match(text) is { Success: true } marker)
                {
                    var content = marker.Groups["text"].Value;
                    if (content.Length == 0) heading = block;
                    else result.Add(new(content, true, [block]));
                }
                else if (ClinicalSection.Match(text) is { Success: true } section)
                    result.Add(new(section.Groups["text"].Value, false, [block]));
                else if (prior is not null && !text.Contains(':') && !text.Contains('：') &&
                    detail.ImportantResults.Any(item => !item.ProjectionOnly && item.SourcePage == page.Number &&
                        item.SourceLineKey == line.Key && item.OriginalTitle == text) &&
                    block.Bbox[0] >= prior.Bbox[0] && block.Bbox[0] <= prior.Bbox[2] &&
                    block.Bbox[1] >= prior.Bbox[3] &&
                    block.Bbox[1] - prior.Bbox[3] <= prior.Bbox[3] - prior.Bbox[1])
                    result.Add(new(text, true, [prior, block]));
            }
        }
        return result;
    }

    private static bool ValidBox(ReviewOcrSourceDto block) =>
        block.Bbox is [>= 0, >= 0, _, _] && block.Bbox[2] > block.Bbox[0] && block.Bbox[3] > block.Bbox[1];

    private static bool SafeEvidenceText(string text) => text.Length is > 0 and <= 2000 &&
        !text.Contains("[ID]", StringComparison.Ordinal) && !text.Contains("[PERSON]", StringComparison.Ordinal);

    private static ReviewApprovalBlockDto Block(string claim, bool conclusion, string reason)
    {
        var excerpt = string.Join(" ", claim.Split('\n'));
        if (excerpt.Length > 160) excerpt = excerpt[..160] + "…";
        return new(conclusion ? "conclusion_claim_unverified" : "summary_claim_unverified",
            $"摘要／結論的{(conclusion ? "原報告結論" : "整合摘要")}「{excerpt}」{reason}。", "case_summary");
    }

    private static IEnumerable<string> Claims(string text) => Sentences.Split(text)
        .Select(claim => claim.Trim()).Where(claim => claim.Length > 0);

    private static string ClaimKey(string claim) => EquivalentKey(claim) is { } equivalent
        ? "clinical:" + equivalent : "literal:" + Normalize(claim);

    private static string MeasurementContext(string key) => Quantities.Replace(key, "#");

    private static string? EquivalentKey(string claim)
    {
        var text = Normalize(claim);
        foreach (var (pattern, format) in EquivalentClaims)
            if (pattern.Match(text) is { Success: true } match)
                return match.Result(format).ToUpperInvariant().Replace("LEFT ANTERIOR DESCENDING ARTERY", "LAD", StringComparison.Ordinal);
        return null;
    }

    private static string Normalize(string text) =>
        Regex.Replace(text.Normalize(System.Text.NormalizationForm.FormKC).Trim().TrimEnd('。', '.'), @"\s+", " ").TrimEnd();

    private static string ProsePresentationKey(string text) =>
        Regex.Replace(Normalize(text).ToUpperInvariant(), @"\s*([,，、;；])\s*", "$1");

    private static bool RequiresClinicalEvidence(string claim)
    {
        var text = Normalize(claim);
        try
        {
            return ClinicalAssertion.IsMatch(text) || ClinicalQuantity.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static (Regex, string) Rule(string pattern, string format) =>
        (new($"^(?:{pattern})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), format);
}
