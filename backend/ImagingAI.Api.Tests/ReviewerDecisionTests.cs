using System.Security.Claims;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class ReviewerDecisionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Register(Action<string, Func<Task>> test, string[] args)
    {
        test("Reviewer v2 draft preserves decisions, validates identity and isolates rejected values", DecisionRoundTrip);
        test("Non-cardiac corrected findings use OCR evidence and expose precise source blockers", NonCardiacEvidence);
        test("Integrated cardiac summary combines sourced claims and verifies the explicit conclusion separately", IntegratedCardiacSummary);
        test("Integrated non-cardiac summary verifies an OCR measurement without a projected Observation", IntegratedOtherSummary);
        test("Integrated summary blocks altered clinical meaning, rejected aliases and stale source evidence", IntegratedSummarySafety);
        test("Integrated summary reloads a versioned draft and rejects ambiguous raw measurements", IntegratedSummaryDraft);
        test("Development manual review requires opt-in, Development and validated synthetic provenance", DevelopmentManualReviewGate);
        test("Development manual review warns for cited report wording and audits only approved data", DevelopmentManualReview);
        test("Development manual review recognizes a cited anatomical paraphrase without losing laterality", DevelopmentManualParaphrase);
        test("Development manual review accepts same-row verified measurement groups despite unrelated rejection", DevelopmentMeasurementGroup);
        test("Development integrated summary uses complete published OCR rows and validates conclusion independently", PublishedSummaryEvidence);
        test("Development manual review records a split explicit conclusion and blocks a changed diagnosis", SplitConclusionReview);
        test("Development review adopts objective multilingual summaries with page-only warnings and preserves AI provenance", SummaryPageReview);
        test("Single manual review submits the saved decisions and retains warning provenance", SingleManualReview);
        test("Manual supply evidence uses one time row and its actual item, size and manufacturer", ManualSupplyEvidence);
        test("V4 projection suppresses time and equipment and scopes anthropometrics to catheterization", V4CandidateFiltering);
        test("V4 and V5 share candidate filters while older and unknown versions retain their projection", CandidateFilterCompatibility);
        if (args.Contains("--phase53bc-isolated", StringComparer.Ordinal))
            test("Isolated PostgreSQL reviewer draft, rollback, concurrent submit, and accepted-only FHIR", async () =>
            {
                try { await IsolatedPostgres(); }
                catch (Exception error)
                {
                    Console.WriteLine("Isolated reviewer fixture failure: " + error.GetBaseException().Message);
                    throw;
                }
            });
    }

    private static Task ManualSupplyEvidence()
    {
        static ReviewOcrSourceDto Block(string id, int x, int y, string text) =>
            new(1, id, [x, y, x + 20, y + 10], $"row-{y}") { Text = text };
        var blocks = new[]
        {
            Block("title", 0, 0, "Supplies Summary"),
            Block("time", 0, 20, "Time"), Block("size", 50, 20, "Size"),
            Block("manufacturer", 100, 20, "Manufacturer"), Block("name", 150, 20, "Item Name"),
            Block("t1", 0, 40, "18:00"), Block("s1", 50, 40, "6 Fr 16 cm"),
            Block("m1", 100, 40, "Terumo"), Block("i1", 150, 40, "Sheath"),
            Block("t2", 0, 60, "18:01"), Block("s2", 50, 60, "5 Fr"),
            Block("m2", 100, 60, "Other"), Block("i2", 150, 60, "Guidewire")
        };
        var index = new ReviewerOcrSourceIndex("publication", Guid.NewGuid(),
            blocks.ToDictionary(block => (block.Page, block.BlockId)));
        var projection = new ReviewerMeasurementProjection(index);
        Check(projection.FindSupplyEvidence("Sheath 6 Fr 16 cm, Terumo.", [blocks[6], blocks[7], blocks[10]])
            .Any(block => block.BlockId == "i1"), "missing device source was not recovered");
        Check(projection.FindSupplyEvidence("Sheath 6 Fr 16 cm, Other.", [blocks[6], blocks[11]]).Count == 0 &&
            projection.FindSupplyEvidence("Guidewire 6 Fr 16 cm, Terumo.", [blocks[6], blocks[7]]).Count == 0,
            "cross-row manufacturer or wrong item passed");
        const string overview = "The supplies summary lists sheaths and guidewires.";
        var detail = SummaryFixture("心導管檢查報告", overview, null);
        detail.DevelopmentManualReview = true;
        var reportIndex = new ReviewerOcrSourceIndex(detail.PublicationVersion!, detail.OcrAttemptId,
            blocks.ToDictionary(block => (block.Page, block.BlockId)));
        detail.SummaryEvidence = reportIndex;
        detail.PressureEvidence = OcrReviewService.ProjectOcrMeasurements(detail, reportIndex);
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out var approval).Count == 0 &&
            approval!.SummaryWarningSources.Any(block => block.BlockId == "i2"),
            "the objective device overview did not retain its original table evidence");
        foreach (var unsupported in new[] { "The supplies summary lists implanted stents.",
                     "The supplies summary lists sheath and successful PCI.", "The supplies summary lists guidewire and recommends aspirin." })
        {
            EditSummary(detail, unsupported);
            Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "summary_claim_unverified",
                "an ungrounded clinical inference was treated as an evidence warning");
        }
        return Task.CompletedTask;
    }

    private static Task SingleManualReview()
    {
        var detail = SummaryFixture("胸部 X 光檢查報告", "The report notes Left lung nodule.", null, "Findings: Left lung nodule");
        detail.DevelopmentManualReview = true;
        var submitted = Copy(detail);
        Check(OcrReviewService.EvaluateReviewerApproval(detail, submitted, out var approved).Count == 0 &&
            approved is { Warnings.Count: 1 }, "saved warning did not allow single-confirmation submission");
        var snapshot = OcrReviewService.AttachManualReview("{}", detail, approved!, 42, 7, DateTimeOffset.UnixEpoch);
        using var audit = JsonDocument.Parse(snapshot);
        var review = audit.RootElement.GetProperty("manualReview");
        Check(review.GetProperty("actorId").GetInt64() == 7 && review.GetProperty("draftVersion").GetInt32() == detail.Version &&
            review.GetProperty("items")[0].GetProperty("sources")[0].GetProperty("text").GetString() == "Findings: Left lung nodule" &&
            !audit.RootElement.TryGetProperty("manualSecondConfirmation", out _), "single-review audit lost provenance");
        submitted.ReviewedSummary = null;
        Check(OcrReviewService.EvaluateReviewerApproval(detail, submitted, out _).Single().Code == "summary_unconfirmed",
            "unconfirmed summary was accepted");
        EditSummary(submitted, "Right lung nodule");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, submitted, out _).Single().Code == "draft_version_mismatch",
            "an edit outside the saved draft was accepted");
        EditSummary(detail, "Right lung nodule");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "a known laterality error survived single review");
        return Task.CompletedTask;
    }

    private static Task PublishedSummaryEvidence()
    {
        var detail = SummaryFixture("胸部 X 光檢查報告",
            "Pulmonary nodule in the left lung. The report notes Apical pleural thickening.", null);
        detail.Pages.Add(new(1, [new("Findings:  Left lung nodule", "a"), new("Results:  Apical pleural thickening", "b")]));
        var blocks = new[]
        {
            new ReviewOcrSourceDto(1, "a1", [0, 0, 40, 9], "a") { Text = "Findings:" },
            new ReviewOcrSourceDto(1, "a2", [45, 0, 100, 9], "a") { Text = "Left lung nodule" },
            new ReviewOcrSourceDto(1, "b1", [0, 20, 40, 29], "b") { Text = "Results:" },
            new ReviewOcrSourceDto(1, "b2", [45, 20, 140, 29], "b") { Text = "Apical pleural thickening" }
        };
        detail.SummaryEvidence = new(detail.PublicationVersion!, detail.OcrAttemptId,
            blocks.ToDictionary(block => (block.Page, block.BlockId)));
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "strict mode accepted a development-only summary");
        detail.DevelopmentManualReview = true;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var approval).Count == 0 &&
            approval is { Warnings.Count: 1, SummaryWarningSources.Count: 4, Results.Count: 0 },
            "published split OCR rows did not independently support the summary");
        var report = new ClinicalReport { ReportId = 42 };
        OcrReviewService.ApplyEditsToEntities(report, detail, 7, true, detail, approval);
        Check(OcrReviewService.BuildReviewerApprovalOutput(report, detail, detail, [], approval) is { } output &&
            output.Structured.Contains("summaryWarningSources") && output.Fhir.Contains("Apical pleural thickening") &&
            !output.Fhir.Contains("summary_manual_review"), "summary warning provenance or local FHIR differs");
        EditSummary(detail, "【GPT 摘要】Pulmonary nodule in the right lung.\n【原報告結論】Follow-up surgery is recommended.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Select(block => block.Code)
            .SequenceEqual(["summary_claim_unverified", "conclusion_claim_unverified"]),
            "unsupported summary hid an independent conclusion blocker");
        detail.ImportantResults.Add(new() { Key = "rejected-nodule", Source = "synthetic",
            Title = "Pulmonary nodule in the left lung", Rejected = true });
        EditSummary(detail, "【GPT 摘要】Left lung nodule.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "manual OCR source reintroduced a rejected clinical alias");
        return Task.CompletedTask;
    }

    private static Task DevelopmentMeasurementGroup()
    {
        var attempt = Guid.NewGuid();
        var sp = new ReviewOcrSourceDto(1, "spo2", [20, 20, 40, 30], "same-row") { Text = "96" };
        var hr = new ReviewOcrSourceDto(1, "hr", [50, 20, 70, 30], "same-row") { Text = "71" };
        var unsupported = new ReviewOcrSourceDto(1, "sys", [20, 40, 40, 50], "pressure") { Text = "159" };
        const string confirmed = "Vital signs recorded include a SpO2 of 96% and heart rate of 71 BPM.";
        var finding = new ReviewImportantResultDto
        {
            Key = "vitals", Title = confirmed, ReviewedTitle = confirmed, Source = "synthetic",
            ProjectionOnly = true, Confirmed = true, EvidenceReviewed = true, SourceLineKey = "same-row"
        };
        var detail = new CaseReviewDetailDto
        {
            CaseId = "42", MaskedMrn = "synthetic", OcrAttemptId = attempt, PublicationVersion = "publication",
            DevelopmentManualReview = true, ReviewDraftVerified = true, ReviewedSummary = "",
            RequiredFields = [new() { Key = "case_summary", Label = "摘要", Value = "" }],
            Observations = [Observation("spo2", "SpO2", "96", "%"), Observation("hr", "HR", "71", "BPM")],
            ImportantResults = [finding, new()
            {
                Key = "pressure", Title = "Significant pressure of 159/69 mmHg", Source = "synthetic",
                ProjectionOnly = true, Rejected = true, SourceLineKey = "pressure"
            }],
            Pages = [new(1, [new("96  71", "same-row"), new("159", "pressure")])],
            OcrSources = new() { ["spo2"] = new([1], [sp]), ["hr"] = new([1], [hr]),
                ["vitals"] = new([1], [sp, hr]), ["pressure"] = new([1], [unsupported]) },
            SummaryEvidence = new("publication", attempt, new Dictionary<(int, string), ReviewOcrSourceDto>
                { [(1, sp.BlockId)] = sp, [(1, hr.BlockId)] = hr, [(1, unsupported.BlockId)] = unsupported })
        };
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var approval).Count == 0 &&
            approval is { Warnings.Count: 1, Results.Count: 1, Observations.Count: 2 },
            "independent rejected finding prevented approval of a same-row measurement group");
        detail.OcrSources["vitals"] = new([1], [sp]);
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var expanded).Count == 0 && expanded is not null &&
            OcrReviewService.ManualReviewItems(detail, expanded).Single().Sources.Select(source => source.BlockId)
                .SequenceEqual(["spo2", "hr"]), "confirmation did not bind the independently approved same-row source");
        detail.OcrSources["vitals"] = new([1], [sp, hr]);
        var report = new ClinicalReport { ReportId = 42 };
        Check(OcrReviewService.TryApplyApprovedObservations(report, detail.Observations, approval!, out var rows),
            "approved observations failed staging");
        OcrReviewService.ApplyEditsToEntities(report, detail, 7, true, detail, approval);
        Check(OcrReviewService.BuildReviewerApprovalOutput(report, detail, detail, rows, approval) is { } output &&
            !output.Structured.Contains("Significant pressure") && !output.Fhir.Contains("Significant pressure"),
            "rejected finding leaked into output");
        EditSummary(detail, "SpO2 96% and HR 71 BPM.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var summarized).Count == 0 &&
            summarized is { Warnings.Count: 2, SummaryWarningSources.Count: 2 },
            "cited observations did not support an independently phrased measurement summary");
        detail.ImportantResults.Add(new() { Key = "stable", Title = "Vital signs stable", Source = "synthetic",
            Rejected = true, SourceLineKey = "same-row" });
        detail.OcrSources["stable"] = new([1], [sp, hr]);
        finding.Rejected = true;
        finding.Confirmed = finding.EvidenceReviewed = false;
        finding.ReviewedTitle = null;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out summarized).Count == 0 &&
            summarized is { Results.Count: 0, Warnings.Count: 1 },
            "rejecting a clinical interpretation invalidated independently approved readings");
        detail.ImportantResults.RemoveAt(detail.ImportantResults.Count - 1);
        detail.OcrSources.Remove("stable");
        finding.Rejected = false;
        finding.Confirmed = finding.EvidenceReviewed = true;
        finding.ReviewedTitle = finding.Title;
        EditSummary(detail, "SpO2 96% and HR 72 BPM.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "summary warning accepted an incorrect measurement");
        EditSummary(detail, "");

        foreach (var invalid in new[] { confirmed.Replace("71", "72"), confirmed.Replace("BPM", "mmHg"),
            confirmed.Replace("include", "do not include"), "Stable vital signs with SpO2 96% and HR 71 BPM.",
            "SpO2 96% at 18:04 and HR 71 BPM." })
        {
            finding.Title = finding.ReviewedTitle = invalid;
            Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "finding_claim_unverified",
                "invalid qualifier, time, units or value escaped verification");
        }
        finding.Title = finding.ReviewedTitle = confirmed;
        detail.Observations[1] = detail.Observations[1] with { SourceLineKey = "pressure" };
        detail.OcrSources["hr"] = new([1], [hr, unsupported]);
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "finding_claim_unverified",
            "measurements from different rows were combined");
        return Task.CompletedTask;

        static ReviewObservationRowDto Observation(string key, string item, string value, string unit) =>
            new() { Key = key, Item = item, Value = value, Unit = unit, SourcePage = 1, SourceLineKey = "same-row",
                MeasurementKey = key, ProjectionOnly = true, OriginalValue = value, ReviewedValue = value, Confirmed = true };
    }

    private static Task DevelopmentManualReviewGate()
    {
        var environment = new TestEnvironment(Path.GetTempPath()) { EnvironmentName = "Development" };
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Check(!OcrReviewService.DevelopmentManualReviewEnabled(environment, settings, true), "default enabled");
        settings["Review:EnableDevelopmentManualReview"] = "true";
        Check(OcrReviewService.DevelopmentManualReviewEnabled(environment, settings, true) &&
            !OcrReviewService.DevelopmentManualReviewEnabled(environment, settings, false), "synthetic case gate");
        environment.EnvironmentName = "Production";
        Check(!OcrReviewService.DevelopmentManualReviewEnabled(environment, settings, true), "production flag enabled");
        return Task.CompletedTask;
    }

    private static Task DevelopmentManualReview()
    {
        const string text = "Post-PCI at 18:06: residual LAD stenosis 10%";
        var detail = SummaryFixture("心導管檢查報告", $"The report notes {text}.", null, text);
        var finding = new ReviewImportantResultDto
        {
            Key = "finding", Title = $"The report documents {text}.", Source = "synthetic",
            Confirmed = true, EvidenceReviewed = true, ProjectionOnly = true, SourceLineKey = "line-0"
        };
        finding.ReviewedTitle = finding.Title;
        detail.ImportantResults.Add(finding);
        var source = detail.SummaryEvidence!.Blocks.Single();
        detail.OcrSources[finding.Key] = new([1], [source]);
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "finding_claim_unverified",
            "strict finding verification changed");
        detail.DevelopmentManualReview = true;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var approval).Count == 0 && approval is not null &&
            approval.Warnings.Select(w => w.Code).SequenceEqual(["finding_manual_review", "summary_manual_review"]),
            "source-bound wording should require manual review with warnings");
        var report = new ClinicalReport { ReportId = 42 };
        OcrReviewService.ApplyEditsToEntities(report, detail, 7, true, detail, approval);
        Check(OcrReviewService.BuildReviewerApprovalOutput(report, detail, detail, [], approval) is { } output &&
            output.Structured.Contains("finding_manual_review") && output.Structured.Contains("summary_manual_review") &&
            !output.Fhir.Contains("finding_manual_review"), "approval metadata leaked into FHIR or was not audited");

        var original = finding.Title;
        foreach (var invalid in new[] { text.Replace("18:06", "18:04"), text.Replace("LAD", "RCA"),
                     text.Replace("10%", "12%"), text.Replace("10%", "10 mm"), text.Replace("residual", "no residual"),
                     "Follow-up intervention is recommended" })
        {
            finding.Title = finding.ReviewedTitle = $"The report documents {invalid}.";
            Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "finding_claim_unverified",
                "manual finding accepted an unsupported clinical change");
        }
        finding.Title = finding.ReviewedTitle = original;
        detail.OcrSources.Remove(finding.Key);
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "source_missing",
            "manual finding accepted missing source");
        detail.OcrSources[finding.Key] = new([1], [source]);
        finding.EvidenceReviewed = false;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "finding_evidence_unconfirmed",
            "manual finding accepted unchecked evidence");
        finding.EvidenceReviewed = true;
        EditSummary(detail, $"【GPT 摘要】The report notes {text}.\n【原報告結論】Further treatment is recommended.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "conclusion_claim_unverified",
            "manual mode approved an unsupported conclusion");
        EditSummary(detail, "【GPT 摘要】The report notes a new diagnosis of heart failure.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "manual mode approved an unsupported diagnosis");
        return Task.CompletedTask;
    }

    private static Task V4CandidateFiltering()
    {
        var evidence = new AiCandidateEvidence([], []);
        var candidate = new AiReviewCandidate(null, new(null, null),
            [new("Height", "170", "cm", evidence), new("Time", "18:04", "", evidence),
             new("Guidewire", "0.035", "cm", evidence), new("RRA Systolic Pressure", "159", "mmHg", evidence)],
            [], true);
        var cardiac = SummaryFixture("心導管檢查報告", "", null);
        OcrReviewService.ProjectAiCandidate(cardiac, candidate, filterNonMeasurements: true, omitAnthropometrics: true);
        Check(cardiac.Observations.Count == 0 && cardiac.AiSuggestions.Single().Text == "RRA Systolic Pressure 159 mmHg",
            "candidate filtering promoted pressure or retained unrelated cardiac rows");
        var other = SummaryFixture("心臟超音波報告", "", null);
        OcrReviewService.ProjectAiCandidate(other, candidate, filterNonMeasurements: true);
        Check(other.AiSuggestions.Any(s => s.Text == "Height 170 cm") && other.AiSuggestions.Count == 2,
            "other report anthropometrics were filtered");
        return Task.CompletedTask;
    }

    private static Task CandidateFilterCompatibility()
    {
        const string catheterization = "心導管檢查報告";
        const string ultrasound = "心臟超音波報告";
        var evidence = new AiCandidateEvidence([], []);
        var candidate = new AiReviewCandidate(null, new(null, null),
            [new("Height", "170", "cm", evidence), new("Weight", "72", "kg", evidence),
             new("BSA", "1.85", "m²", evidence), new("Time", "18:04", "", evidence),
             new("Guidewire", "0.035", "cm", evidence), new("RRA Systolic Pressure", "159", "mmHg", evidence)], [], true);

        foreach (var version in new[] { "synthetic-report-v4", "synthetic-report-v5", OpenAiResponsesClient.PromptVersion }.Distinct())
        {
            Check(Project(version, catheterization, 0).SequenceEqual(["RRA Systolic Pressure 159 mmHg"]),
                $"{version} did not filter catheterization candidates");
            Check(Project(version, catheterization, 1).SequenceEqual(Project(version, ultrasound, 0)) &&
                Project(version, ultrasound, 0).Length == 4,
                $"{version} filtered anthropometrics outside the original scope");
        }
        foreach (var version in new[] { "synthetic-report-v2", "synthetic-report-v3", "synthetic-report-v999", "", null })
            Check(Project(version, catheterization, 0).Length == 6, $"{version} unexpectedly enabled filtering");
        Check(candidate.Observations.Count == 6, "projection altered the original candidate");

        const string findingText = "SYNTAX score: 22";
        var review = SummaryFixture(catheterization, "", null, findingText);
        var sourceIndex = review.SummaryEvidence!;
        var block = sourceIndex.Blocks.Single();
        var v5Candidate = candidate with
        {
            ImportantResults = [new(findingText, new([new("T1", 1, block.BlockId, false)], []))]
        };
        var (filterV5, omitV5) = OcrReviewService.CandidateFilters("synthetic-report-v5", catheterization, 0);
        OcrReviewService.ProjectAiCandidate(review, v5Candidate, sourceIndex, filterNonMeasurements: filterV5,
            omitAnthropometrics: omitV5);
        var finding = review.ImportantResults.Single();
        finding.Confirmed = finding.EvidenceReviewed = true;
        finding.ReviewedTitle = finding.Title;
        Check(OcrReviewService.EvaluateReviewerApproval(review, review, out var approved).Count == 0 &&
            approved?.Results.Single().Title == findingText, "V5 finding could not complete ordinary manual review");
        var report = new ClinicalReport { ReportId = 42 };
        OcrReviewService.ApplyEditsToEntities(report, review, 7, true, review, approved);
        Check(OcrReviewService.BuildReviewerApprovalOutput(report, review, review, [], approved) is { } output &&
            output.Structured.Contains(findingText, StringComparison.Ordinal) &&
            output.Fhir.Contains("\"Bundle\"", StringComparison.Ordinal), "V5 review could not create local FHIR");
        return Task.CompletedTask;

        string[] Project(string? version, string reportType, int storedCount)
        {
            var detail = SummaryFixture(reportType, "", null);
            var (filter, omit) = OcrReviewService.CandidateFilters(version, reportType, storedCount);
            OcrReviewService.ProjectAiCandidate(detail, candidate, filterNonMeasurements: filter, omitAnthropometrics: omit);
            return detail.AiSuggestions.Select(suggestion => suggestion.Text).ToArray();
        }
    }

    private static Task DevelopmentManualParaphrase()
    {
        var detail = SummaryFixture("胸部 X 光檢查報告", "Nodule in the left lung.", null, "Left lung nodule");
        var source = detail.SummaryEvidence!.Blocks.Single();
        var finding = new ReviewImportantResultDto
        {
            Key = "nodule", Title = "Pulmonary nodule in the left lung", Source = "synthetic",
            Confirmed = true, EvidenceReviewed = true, ProjectionOnly = true, SourceLineKey = source.LineKey,
            ReviewedTitle = "Pulmonary nodule in the left lung"
        };
        detail.ImportantResults.Add(finding);
        detail.OcrSources[finding.Key] = new([1], [source]);
        detail.DevelopmentManualReview = true;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var approval).Count == 0 &&
            approval is { Warnings.Count: 2 }, "sourced anatomical paraphrase did not pass manual review");
        EditSummary(detail, "Nodule in the right lung.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "opposite laterality passed manual review");
        detail.DevelopmentManualReview = false;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "finding_claim_unverified",
            "strict mode retained the manual allowance");

        var split = new ReviewOcrSourceDto(1, "side", [0, 0, 75, 12], source.LineKey) { Text = "Left lung" };
        var remainder = new ReviewOcrSourceDto(1, "finding", [77, 0, 133, 12], source.LineKey) { Text = "nodule" };
        detail.SummaryEvidence = new(detail.PublicationVersion!, detail.OcrAttemptId,
            new Dictionary<(int, string), ReviewOcrSourceDto> { [(1, split.BlockId)] = split, [(1, remainder.BlockId)] = remainder });
        detail.DevelopmentManualReview = true;
        detail.OcrSources[finding.Key] = new([1], [split]);
        EditSummary(detail, "Nodule in the left lung.");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out var partialApproval).Count == 0 &&
            partialApproval!.FindingWarningSources[finding.Key].SequenceEqual([split, remainder]),
            "partial citation could not be reconciled against the complete original statement");
        return Task.CompletedTask;
    }

    private const string CardiacSummary = "Coronary angiography identified 80% left anterior descending artery stenosis, and after PCI, residual LAD stenosis was 10%. SYNTAX score was 22.";
    private const string CardiacConclusion = "Residual LAD stenosis was 10% after PCI.";

    private static Task IntegratedCardiacSummary()
    {
        var detail = SummaryFixture("心導管檢查報告", CardiacSummary, CardiacConclusion,
            "Findings: Coronary angiography found 80% LAD stenosis.",
            "Results: SYNTAX score: 22.",
            "Procedural outcome: Residual LAD stenosis was 10% after PCI.",
            "Conclusion: Residual LAD stenosis was 10% after PCI.");
        Check(ReviewerDecisionPolicy.Summary(detail) == $"【GPT 摘要】{CardiacSummary}\n【原報告結論】{CardiacConclusion}",
            "mock candidate labels must remain in the display");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var approved).Count == 0 &&
            approved is { Observations.Count: 0, Results.Count: 0 }, "integrated paragraph failed or created an unapproved row");

        var report = new ClinicalReport { ReportId = 42 };
        Check(OcrReviewService.TryApplyApprovedObservations(report, detail.Observations, approved!, out var rows),
            "summary-only approval could not stage observations");
        OcrReviewService.ApplyEditsToEntities(report, detail, 7, true, detail, approved);
        var output = OcrReviewService.BuildReviewerApprovalOutput(report, detail, detail, rows, approved);
        Check(output is not null, "approved integrated summary did not produce local FHIR");
        using var fhir = JsonDocument.Parse(output!.Value.Fhir);
        Check(fhir.RootElement.GetProperty("entry").EnumerateArray().All(entry =>
            entry.GetProperty("resource").GetProperty("resourceType").GetString() != "Observation"),
            "raw summary source became a standalone FHIR Observation");
        Check(output.Value.Structured.Contains("SYNTAX score was 22", StringComparison.Ordinal) &&
            output.Value.Fhir.Contains("SYNTAX score was 22", StringComparison.Ordinal),
            "approved summary was omitted from structured and FHIR output");

        EditSummary(detail, $"【GPT 摘要】{CardiacSummary}\n【原報告結論】SYNTAX score was 22.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single() is
            { Code: "conclusion_claim_unverified", FieldKey: "case_summary" }, "findings were accepted as the explicit conclusion");
        return Task.CompletedTask;
    }

    private static Task IntegratedOtherSummary()
    {
        var detail = SummaryFixture("心臟超音波報告", "左心室射出分率為 58%。", null,
            "Findings: LVEF: 58%.", "Summary: LVEF was 58%.");
        Check(detail.Observations.Count == 0 && ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Count == 0,
            "sourced non-cardiac summary with null conclusion should pass");
        EditSummary(detail, "【GPT 摘要】左心室射出分率為 58%。\n【原報告結論】LVEF was 58%.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "conclusion_claim_unverified",
            "a Summary heading was accepted as a Conclusion");
        Field(detail, "case_summary").Value = "【GPT 摘要】LVEF: 58%.";
        Check(!ReviewerDecisionPolicy.ValidDraft(detail), "stale confirmation survived summary edit");
        detail.ReviewedSummary = null;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "summary_unconfirmed",
            "edited summary did not require new confirmation");
        return Task.CompletedTask;
    }

    private static Task IntegratedSummarySafety()
    {
        var detail = SummaryFixture("心導管檢查報告", CardiacSummary, null,
            "Findings: Coronary angiography found 80% LAD stenosis.",
            "Procedural outcome: Residual LAD stenosis was 10% after PCI.",
            "Results: SYNTAX score: 22.");
        foreach (var claim in new[]
        {
            "Coronary angiography identified 90% LAD stenosis.",
            "Coronary angiography identified 80% RCA stenosis.",
            "Coronary angiography identified 80 mm LAD stenosis.",
            "Coronary angiography found no LAD stenosis.",
            "Residual LAD stenosis was 10% before PCI.",
            "Residual LAD stenosis was 80% after PCI.",
            "Coronary angiography identified 80% LAD stenosis, and heart failure was diagnosed.",
            "【自行標籤】SYNTAX score was 22."
        })
        {
            EditSummary(detail, $"【GPT 摘要】{claim}");
            Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single() is
                { Code: "summary_claim_unverified", FieldKey: "case_summary" }, $"unsupported claim passed: {claim}");
        }
        detail.ImportantResults.Add(new()
        {
            Key = "rejected", Source = "synthetic", SourcePage = 1, SourceLineKey = "line-0",
            Title = "Coronary angiography found 80% LAD stenosis.", Rejected = true
        });
        EditSummary(detail, "【GPT 摘要】Coronary angiography identified 80% left anterior descending artery stenosis.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Message.Contains("不採用"),
            "rejected finding alias passed");
        detail.ImportantResults.Clear();
        EditSummary(detail, "【GPT 摘要】SYNTAX score was 22.");
        detail.SummaryEvidence = new ReviewerOcrSourceIndex("different-publication", detail.OcrAttemptId, new Dictionary<(int, string), ReviewOcrSourceDto>
        {
            [(1, "b2")] = new(1, "b2", [0, 40, 300, 52], "line-2") { Text = "Results: SYNTAX score: 22." }
        });
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "stale publication evidence passed");
        return Task.CompletedTask;
    }

    private static Task IntegratedSummaryDraft()
    {
        var original = SummaryFixture("心臟超音波報告", "LVEF was 58%.", null, "Findings: LVEF: 58%.");
        var submitted = Copy(original);
        EditSummary(submitted, "【GPT 摘要】Left ventricular ejection fraction was 58%.");
        var snapshot = OcrReviewService.CreateReviewerDraft(original, submitted, 42, 7, 1, fullDraft: true);
        var reloaded = Copy(original);
        reloaded.SummaryEvidence = original.SummaryEvidence;
        Check(OcrReviewService.TryApplyReviewerDraft(reloaded, 42, 7, 1, JsonSerializer.Serialize(snapshot, Json)) &&
            ReviewerDecisionPolicy.ApprovalBlocks(reloaded, reloaded, out _).Count == 0,
            "saved summary edit failed against rebuilt server evidence");
        var withoutServerEvidence = Copy(reloaded);
        Check(ReviewerDecisionPolicy.ApprovalBlocks(withoutServerEvidence, withoutServerEvidence, out _).Single().Code ==
            "summary_claim_unverified", "the serialized draft replaced server evidence");

        var ambiguous = SummaryFixture("心臟超音波報告", "LVEF was 58%.", null,
            "Findings: LVEF: 58%.", "Results: Left ventricular ejection fraction: 45%.");
        Check(ReviewerDecisionPolicy.ApprovalBlocks(ambiguous, ambiguous, out _).Single() is
            { Code: "summary_claim_unverified", Message: var message } && message.Contains("多個可能的讀值"),
            "a matching value was selected from ambiguous OCR evidence");
        return Task.CompletedTask;
    }

    private static CaseReviewDetailDto SummaryFixture(string reportType, string summary, string? conclusion, params string[] lines)
    {
        var detail = new CaseReviewDetailDto
        {
            CaseId = "42", MaskedMrn = "synthetic", ReportType = reportType, ReviewDraftVerified = true,
            OcrAttemptId = Guid.NewGuid(), PublicationVersion = "synthetic-publication",
            RequiredFields = [new() { Key = "case_summary", Label = "摘要", Value = "" },
                new() { Key = "reportType", Label = "報告類型", Value = reportType, Options = [reportType] }],
            Pages = [new(1, lines.Select((line, i) => new ReviewDocLineDto(line, $"line-{i}")).ToArray())]
        };
        var blocks = lines.Select((text, i) => new ReviewOcrSourceDto(1, $"b{i}", [0, 20 * i, 500, 20 * i + 12], $"line-{i}")
        {
            Text = text
        }).ToDictionary(block => (block.Page, block.BlockId));
        var index = new ReviewerOcrSourceIndex(detail.PublicationVersion, detail.OcrAttemptId, blocks);
        detail.SummaryEvidence = index;
        var output = JsonSerializer.Deserialize<AiReportOutput>(JsonSerializer.Serialize(new
        {
            report_type = reportType, summary, conclusion, observations = Array.Empty<object>(),
            key_findings = Array.Empty<object>(), requires_human_review = true
        }))!;
        var candidate = new AiReviewCandidateMapper().Map(output, new Dictionary<string, AiEvidenceLocation>());
        OcrReviewService.ProjectAiCandidate(detail, candidate, index);
        detail.ReviewedSummary = ReviewerDecisionPolicy.Summary(detail);
        return detail;
    }

    private static Task SummaryPageReview()
    {
        const string original = "Vital signs and measurements are recorded in the report.";
        var detail = SummaryFixture("胸部 X 光檢查報告", original, null, "Findings: Temperature 36.7 °C.");
        detail.DevelopmentManualReview = true;
        foreach (var prose in new[]
        {
            "The available report presents the examination results alongside the measurements.",
            "本次檢查報告記錄量測結果與生命徵象。",
            "本次報告呈現 SpO2 與 BP 量測結果。",
            "The bedside chart and the accompanying narrative give an overview of the encounter.",
            "綜觀原始圖表，現場記錄保留了觀察過程與背景脈絡。",
            "就本次訪視而言，the bedside chart provides supplementary context。"
        })
        {
            EditSummary(detail, $"【GPT 摘要】{prose}");
            var precheck = OcrReviewService.EvaluateReviewerApproval(detail, detail, out var approval);
            Check(precheck.Count == 0 && approval?.Warnings is [{ Code: "summary_source_alignment_incomplete" }],
                "confirmed objective overview was blocked");
            Check(OcrReviewService.EvaluateReviewerApproval(detail, Copy(detail), out _).Count == 0,
                "serialized Submit and reload policy disagreed");
            var report = new ClinicalReport { ReportId = 42 };
            OcrReviewService.ApplyEditsToEntities(report, detail, 7, true, detail, approval);
            var output = OcrReviewService.BuildReviewerApprovalOutput(report, detail, detail, [], approval)!.Value;
            using var audit = JsonDocument.Parse(OcrReviewService.AttachManualReview(output.Structured, detail, approval!,
                42, 7, DateTimeOffset.UnixEpoch));
            var review = audit.RootElement.GetProperty("manualReview");
            var summary = review.GetProperty("summary");
            var source = review.GetProperty("items")[0].GetProperty("sources")[0];
            Check(summary.GetProperty("originalAiText").GetString() == $"【GPT 摘要】{original}" &&
                summary.GetProperty("adoptedText").GetString()!.Contains(prose, StringComparison.Ordinal) &&
                summary.GetProperty("corrected").GetBoolean() && summary.GetProperty("confirmed").GetBoolean() &&
                source.GetProperty("page").GetInt32() == 1 && source.GetProperty("blockId").ValueKind == JsonValueKind.Null &&
                output.Fhir.Contains("\"Bundle\"", StringComparison.Ordinal), "audit or FHIR lost manual provenance");
        }
        detail.ReviewedSummary = null;
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "summary_unconfirmed",
            "unchecked summary was accepted");
        detail.ReviewedSummary = detail.RequiredFields[0].Value;
        detail.RequiredFields[0].Value += "檢查記錄。";
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "invalid_review_decisions",
            "edited summary kept its old confirmation");
        foreach (var unsafeClaim in new[] { "The report shows lung cancer.", "The report recommends aspirin.", "Administer insulin.",
                     "報告記載肺癌。", "檢查結果顯示 BP 180 mmHg。", "【原報告結論】No pneumothorax." })
        {
            EditSummary(detail, unsafeClaim);
            Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Count > 0, "unsupported clinical claim passed");
        }
        EditSummary(detail, "The accompanying chart gives context. The patient was diagnosed with pneumonia. The report recommends medication.\n【原報告結論】No effusion.");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Select(block => block.Code)
            .SequenceEqual(["summary_claim_unverified", "summary_claim_unverified", "conclusion_claim_unverified"]),
            "a single summary failure hid other high-risk claims");
        detail.Pages[0] = new(1, [new("Findings: Temperature 36.7 °C.")]);
        EditSummary(detail, "temperature 36.7 °c");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out var pageOnly).Count == 0 &&
            pageOnly?.Warnings is [{ Code: "summary_source_alignment_incomplete" }],
            "a published measurement statement was blocked solely because its OCR line could not be located");
        EditSummary(detail, "temperature 37.6 °c");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Count > 0,
            "page-level fallback accepted a changed reading");
        EditSummary(detail, original);
        detail.DevelopmentManualReview = false;
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "summary_claim_unverified",
            "strict policy accepted page-only overview");
        return Task.CompletedTask;
    }

    private static Task SplitConclusionReview()
    {
        var detail = SummaryFixture("胸部 X 光檢查報告", "", "No pneumothorax.", "Impression: No pneumothorax.");
        var first = new ReviewOcrSourceDto(1, "heading", [1, 4, 92, 19], "line-0") { Text = "Impression:" };
        var second = new ReviewOcrSourceDto(1, "text", [100, 4, 225, 19], "line-0") { Text = "No pneumothorax." };
        detail.SummaryEvidence = new(detail.PublicationVersion!, detail.OcrAttemptId,
            new Dictionary<(int, string), ReviewOcrSourceDto> { [(1, first.BlockId)] = first, [(1, second.BlockId)] = second });
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "conclusion_claim_unverified",
            "strict mode accepted split conclusion evidence");
        detail.DevelopmentManualReview = true;
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out var approval).Count == 0 &&
            approval?.Warnings is [{ Code: "conclusion_claim_unverified" }] &&
            OcrReviewService.ManualReviewItems(detail, approval).Single().Sources.Count == 2,
            "explicit split conclusion did not use the shared manual warning path");
        EditSummary(detail, "【原報告結論】Pneumothorax.");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "conclusion_claim_unverified",
            "negation conflict was accepted as a manual warning");
        EditSummary(detail, "【原報告結論】NO PNEUMOTHORAX");
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out var pageReview).Count == 0 &&
            pageReview?.Warnings is [{ Code: "conclusion_source_alignment_incomplete" }] &&
            OcrReviewService.ManualReviewItems(detail, pageReview).Single().Sources is [{ Page: 1, BlockId: null }],
            "format-only difference could not use the original conclusion page");
        return Task.CompletedTask;
    }

    private static void EditSummary(CaseReviewDetailDto detail, string value)
    {
        Field(detail, "case_summary").Value = value;
        detail.ReviewedSummary = value;
    }

    private static Task DecisionRoundTrip()
    {
        var original = Detail();
        var submitted = Copy(original);
        var number = submitted.Observations[0];
        number.Value = "70";
        number.Confirmed = true;
        number.ReviewedValue = number.Value;
        submitted.Observations[1].Rejected = true;
        submitted.ImportantResults[0].Confirmed = true;
        submitted.ImportantResults[0].Title = "HR 70 BPM";
        submitted.ImportantResults[0].ReviewedTitle = "HR 70 BPM";
        submitted.ImportantResults[1].Rejected = true;
        submitted.RequiredFields[0].Value = "";
        submitted.ReviewedSummary = "";
        Check(ReviewerDecisionPolicy.ValidDraft(submitted) &&
            ReviewerDecisionPolicy.ValidateApproval(original, submitted, out _) is not null, "unpersisted approval");
        var snapshot = OcrReviewService.CreateReviewerDraft(original, submitted, 42, 7, 1, fullDraft: true);
        var reloaded = Copy(original);
        Check(OcrReviewService.TryApplyReviewerDraft(reloaded, 42, 7, 1, JsonSerializer.Serialize(snapshot, Json)) &&
            reloaded.ReviewDraftVerified && reloaded.ReviewedSummary == "" &&
            reloaded.RequiredFields[0].Value == "" && reloaded.Observations[1].Rejected &&
            reloaded.Observations[0].OriginalValue == "71", "draft round trip");
        var forged = Copy(reloaded);
        forged.Observations[0] = forged.Observations[0] with { SourceLineKey = "forged" };
        Check(!OcrReviewService.CanApplyReviewerEdits(reloaded, forged), "forged source accepted");
        forged = Copy(reloaded);
        forged.Observations[0].Value = "75";
        Check(!ReviewerDecisionPolicy.ValidDraft(forged), "confirmation survived a value edit");
        Check(ReviewerDecisionPolicy.ValidateApproval(reloaded, reloaded, out var approved) is null &&
            approved is not null && approved.Observations.Count == 1, "valid saved approval");
        var rewritten = Copy(reloaded);
        Field(rewritten, "case_summary").Value = "Pulse was 70 BPM.";
        rewritten.ReviewedSummary = Field(rewritten, "case_summary").Value;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(rewritten, rewritten, out _).Count == 0,
            "a faithful rewrite of the accepted value must not be blocked by a rejected value with the same name");
        Field(rewritten, "case_summary").Value = "Pulse was 89 BPM.";
        rewritten.ReviewedSummary = Field(rewritten, "case_summary").Value;
        Check(ReviewerDecisionPolicy.ApprovalBlocks(rewritten, rewritten, out _).Single() is
            { Code: "summary_claim_unverified", FieldKey: "case_summary" }, "alias reintroduced rejected value");
        var untraceable = Copy(reloaded);
        Field(untraceable, "case_summary").Value = "Pulse eighty-nine per minute";
        untraceable.ReviewedSummary = Field(untraceable, "case_summary").Value;
        Check(ReviewerDecisionPolicy.ValidateApproval(untraceable, untraceable, out _)?.StartsWith("摘要／結論") == true,
            "untraceable summary should have its own blocker");
        untraceable = Copy(reloaded);
        untraceable.Comment = "HR 89 BPM";
        Check(ReviewerDecisionPolicy.ValidateApproval(untraceable, untraceable, out _)?.StartsWith("審核意見") == true,
            "untraceable review comment should have its own blocker");
        Field(untraceable, "case_summary").Value = "HR 89 BPM";
        untraceable.ReviewedSummary = Field(untraceable, "case_summary").Value;
        Check(ReviewerDecisionPolicy.ValidateApproval(untraceable, untraceable, out _)?.Split('\n') is [var summaryError, var commentError] &&
            summaryError.StartsWith("摘要／結論") && commentError.StartsWith("審核意見"),
            "summary and comment blockers should both be available");
        var missingSource = Copy(reloaded);
        missingSource.OcrSources.Remove("first");
        Check(ReviewerDecisionPolicy.ValidateApproval(missingSource, missingSource, out _)?.Contains("可核對來源") == true,
            "unverified observation source passed approval");
        var report = new ClinicalReport { ReportId = 42 };
        Check(OcrReviewService.TryApplyApprovedObservations(report, reloaded.Observations, approved!, out var reviewed),
            "clinical observation staging");
        OcrReviewService.ApplyEditsToEntities(report, reloaded, 7, true, reloaded, approved);
        var output = OcrReviewService.BuildReviewerApprovalOutput(report, reloaded, reloaded, reviewed, approved);
        Check(output is not null, "approval output was not generated");
        var (structured, fhirJson) = output!.Value;
        using var fhir = JsonDocument.Parse(fhirJson);
        var observationCode = fhir.RootElement.GetProperty("entry").EnumerateArray().Select(entry => entry.GetProperty("resource"))
            .Single(resource => resource.GetProperty("resourceType").GetString() == "Observation").GetProperty("code");
        Check(report.ObservationResults.Single().ValueText == "70" && report.ObservationResults.Single().TestCode is null &&
            report.ObservationResults.Single().ReferenceLow is null && report.ObservationResults.Single().ReferenceHigh is null &&
            report.ObservationResults.Single().AbnormalFlag is null &&
            report.CaseResults.Single().ClinicalSignificance is null &&
            !structured.Contains("89 BPM", StringComparison.Ordinal) && !fhirJson.Contains("89 BPM", StringComparison.Ordinal) &&
            !structured.Contains("Unused finding", StringComparison.Ordinal) && !fhirJson.Contains("Unused finding", StringComparison.Ordinal) &&
            observationCode.GetProperty("text").GetString() == "HR" && !observationCode.TryGetProperty("coding", out _),
            "clinical, snapshot or FHIR output mismatch");
        return Task.CompletedTask;
    }

    private static Task NonCardiacEvidence()
    {
        var detail = new CaseReviewDetailDto
        {
            CaseId = "43", MaskedMrn = "synthetic",
            ReportType = "胸部 X 光檢查報告", ReviewDraftVerified = true, ReviewedSummary = "右肺結節。",
            RequiredFields = [new() { Key = "case_summary", Label = "摘要", Value = "右肺結節。" }],
            Pages = [new(1, [new("右肺結節", "l1")])],
            ImportantResults = [new()
            {
                Key = "finding", Title = "右肺結節。", OriginalTitle = "左肺結節", Source = "GPT",
                ProjectionOnly = true, EvidenceReviewed = true, Confirmed = true, ReviewedTitle = "右肺結節。",
                EvidenceNote = "來源需要核對", SourcePage = 1, SourceLineKey = "l1"
            }]
        };
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single() is
            { Code: "source_missing", RowKey: "finding" }, "approval without source");
        detail.OcrSources["finding"] = new([2], [new(2, "b1", [0, 0, 1, 1], "l1")]);
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single() is
            { Code: "source_location_mismatch", RowKey: "finding" }, "approval against a different page");
        detail.OcrSources["finding"] = new([1], [new(1, "b1", [0, 0, 1, 1], "l1")]);
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out var approved).Count == 0 &&
            approved?.Results.Single().Title == "右肺結節。", "non-cardiac source-backed correction should pass");
        detail.ImportantResults[0].Title = detail.ImportantResults[0].ReviewedTitle = "左肺結節。";
        Check(ReviewerDecisionPolicy.ApprovalBlocks(detail, detail, out _).Single() is
            { Code: "finding_claim_unverified", RowKey: "finding" }, "location change accepted without evidence");
        return Task.CompletedTask;
    }

    private static async Task IsolatedPostgres()
    {
        var fixture = Environment.GetEnvironmentVariable("PHASE53BC_FIXTURE_DIR")
            ?? throw new InvalidOperationException("An isolated fixture directory is required.");
        var port = int.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "port.txt")));
        if (port < 49152 || !Directory.Exists(Path.Combine(fixture, "data")) ||
            !File.Exists(Path.Combine(fixture, "test-password.txt")))
            throw new InvalidOperationException("Refusing a connection outside the isolated fixture.");
        var connection = new Npgsql.NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = port, Database = "postgres", Username = "phase53bc_fixture",
            Password = (await File.ReadAllTextAsync(Path.Combine(fixture, "test-password.txt"))).Trim(),
            Pooling = false, Timeout = 4
        };
        var options = new DbContextOptionsBuilder<ImagingAiDbContext>().UseNpgsql(connection.ConnectionString).Options;
        ImagingAiDbContext Open() => new(options);
        var cfg = new ConfigurationBuilder().Build();
        var root = Path.Combine(fixture, "application");
        var env = new TestEnvironment(root);
        var ai = new AutoAiStore(env, new EphemeralDataProtectionProvider(), null!, cfg, TimeProvider.System);
        OcrReviewService Review(ImagingAiDbContext db) => new(db, cfg, env, new ReviewService(db, env))
            { AiCandidates = ai };
        var now = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);
        var attempt = Guid.NewGuid();
        var upload = new ClinicalReport
        {
            ReportType = "心導管檢查報告", FileName = "synthetic.pdf", Sha256Hash = new string('a', 64),
            StorageUri = "isolated", UploadedAt = now, ProcessingStatus = "PENDING_REVIEW", DeidStatus = "AUTO_REDACTED_PENDING_REVIEW"
        };
        await using (var db = Open())
        {
            Check(await db.Database.EnsureCreatedAsync(), "expected a fresh isolated PostgreSQL cluster");
            var role = new Role { RoleCode = "MEDICAL_REVIEWER", RoleName = "Synthetic Reviewer" };
            var user = new UserAccount { Username = "phase53bc", PasswordHash = "fixture", Role = role, CreatedAt = DateTime.UtcNow, IsActive = true };
            upload.UploadedByNavigation = user;
            db.ClinicalReports.Add(upload);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE system.ocr_candidate_batch (
                    report_id bigint NOT NULL, ocr_attempt_id uuid NOT NULL, created_at timestamptz NOT NULL,
                    schema_version text NOT NULL, review_status text NOT NULL, mrn_validation text NOT NULL,
                    candidates_json jsonb NOT NULL)
                """);
            const string emptyFields = "{}";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO system.ocr_candidate_batch VALUES
                ({upload.ReportId}, {attempt}, {DateTimeOffset.UtcNow}, 'ocr_extracted_fields/v1', 'UNVERIFIED', 'MATCH', CAST({emptyFields} AS jsonb))
                """);
            db.ProcessingLogs.Add(new ProcessingLog { ReportId = upload.ReportId, Status = "AI_DONE_COMBINED", StartedAt = now });
            await db.SaveChangesAsync();
        }

        var reportId = upload.ReportId;
        var actor = Actor(upload.UploadedBy);
        var scope = new ReviewerCaseScope();
        var reportPath = Path.Combine(root, "PrivateUploads", "ocr", reportId.ToString());
        var deid = Path.Combine(reportPath, attempt.ToString("N"), "deid");
        var run = Guid.NewGuid().ToString("N");
        var publicationPath = Path.Combine(deid, run);
        var pngs = Path.Combine(publicationPath, "result_deidentified_pages");
        Directory.CreateDirectory(pngs);
        await File.WriteAllTextAsync(Path.Combine(reportPath, "current.txt"), attempt.ToString("N"));
        await File.WriteAllTextAsync(Path.Combine(deid, "current.txt"), run);
        var verification = new { passed_automated_checks = true };
        await File.WriteAllTextAsync(Path.Combine(publicationPath, "result_deidentified.json"), JsonSerializer.Serialize(new
        {
            schema_version = "deid_ocr/v1", deid_status = "AUTO_REDACTED_PENDING_REVIEW", review_status = "PENDING_REVIEW",
            cloud_upload_allowed = false, page_count = 1, verification,
            pages = new[] { new { page = 1, image_file = "page_001.png", image_size = new { width = 1, height = 1 }, verification } },
            blocks = new[] { Block("temp", "Temperature 36.7 °C"), Block("rr", "RR 20 per min") }
        }));
        await File.WriteAllBytesAsync(Path.Combine(pngs, "page_001.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aUp0AAAAASUVORK5CYII="));
        await using (var db = Open())
        {
            var publication = (await new ReviewService(db, env).ReadReviewerPublicationAsync(reportId, default))!;
            var candidate = new AiReviewCandidate(null, new("Synthetic source", null),
                [new("Temperature", "36.7", "°C", Ref("temp")), new("RR", "20", "per min", Ref("rr"))],
                [new("Temperature 36.7 °C", Ref("temp")), new("Unused respiratory finding", Ref("rr"))], true);
            var raw = new AiReportOutput { ReportType = null, Summary = null, Conclusion = null, Observations = [], KeyFindings = [], RequiresHumanReview = true };
            await ai.SaveCandidateAsync(new(reportId, actor.UserId, attempt, publication.Version, "combined", "combined",
                "fixture", "fixture", "fixture", "fixture", DateTimeOffset.UtcNow, "VALIDATED", raw, candidate, null, null),
                publication.Directory, default);
            Check(await Review(db).GetReviewerDetailAsync(reportId, scope, Actor(actor.UserId + 1), default) is null, "case scope");
        }

        var input = await Read();
        Check(input.Observations.Count == 2 && input.ImportantResults.Count == 2, "trusted fixture projection");
        Field(input, "study_number").Value = "EX-123";
        Check(!(await Submit(input)).Succeeded, "undecided direct submit succeeded");
        var accepted = input.Observations.Single(row => row.Item == "Temperature");
        accepted.Confirmed = true;
        accepted.ReviewedValue = accepted.Value;
        input.Observations.Single(row => row.Item == "RR").Rejected = true;
        var important = input.ImportantResults.Single(row => row.MeasurementKey == accepted.MeasurementKey);
        important.Title = ReviewerDecisionPolicy.MeasurementText(accepted);
        important.ReviewedTitle = important.Title;
        important.Confirmed = true;
        input.ImportantResults.Single(row => row.Key != important.Key).Rejected = true;
        Field(input, "case_summary").Value = "RR 20 per min";
        input.ReviewedSummary = Field(input, "case_summary").Value;
        Check((await Save(input)).Succeeded, "draft should accept provisional decisions");
        input = await Read();
        Check(input.ReviewDraftVerified && input.Observations.Count(row => row.Rejected) == 1 &&
            input.Observations.Count(row => row.Confirmed) == 1 &&
            Field(input, "case_summary").Value == "RR 20 per min", "isolated draft reload");
        await CheckNotApproved();
        Check(input.DecisionApprovalBlock is not null && !(await Submit(input)).Succeeded, "rejected value leaked via summary");

        var stale = Copy(input);
        Field(input, "case_summary").Value = "Temperature 36.7 °C";
        input.ReviewedSummary = Field(input, "case_summary").Value;
        Check((await Save(input)).Succeeded, "corrected draft");
        input = await Read();
        Check(input.DecisionApprovalBlock is null, "saved decision proof should enable submission");
        Check(!(await Submit(stale)).Succeeded, "an earlier saved version was allowed to submit");
        var forge = Copy(input);
        forge.Observations[0] = forge.Observations[0] with { SourceLineKey = "fabricated" };
        Check(!(await Submit(forge)).Succeeded, "forged source submitted");
        var checks = 0;
        Check(!(await Submit(input, _ => Task.FromResult(++checks == 1))).Succeeded && checks == 2,
            "did not reach the post-write session guard");
        await CheckNotApproved();
        var concurrent = await Task.WhenAll(Submit(Copy(input)), Submit(Copy(input)));
        Check(concurrent.Count(result => result.Succeeded) == 1, "concurrent approvals did not serialize");
        await using (var db = Open())
        {
            var stored = await db.StructuredOutputs.SingleAsync();
            var clinical = await db.ClinicalReports.SingleAsync();
            Check(clinical.ProcessingStatus == "COMPLETED" && await db.ObservationResults.CountAsync() == 1 &&
                (await db.CaseResults.SingleAsync()).ClinicalSignificance is null, "clinical result counts and significance");
            using var fhir = JsonDocument.Parse(stored.FhirJson!);
            var observations = fhir.RootElement.GetProperty("entry").EnumerateArray().Select(entry => entry.GetProperty("resource"))
                .Where(resource => resource.GetProperty("resourceType").GetString() == "Observation").ToArray();
            Check(observations.Single().GetProperty("valueString").GetString() == "36.7 °C" &&
                !stored.FhirJson!.Contains("20 per min", StringComparison.Ordinal) &&
                !stored.StructuredJson.Contains("Unused respiratory finding", StringComparison.Ordinal), "rejected output leaked");
        }
        return;

        async Task<CaseReviewDetailDto> Read()
        {
            await using var db = Open();
            return await Review(db).GetReviewerDetailAsync(reportId, scope, actor, default)
                ?? throw new InvalidOperationException("Could not open the isolated review.");
        }
        async Task<ReviewOperationResponse> Submit(CaseReviewDetailDto detail, Func<CancellationToken, Task<bool>>? session = null)
        {
            await using var db = Open();
            return await Review(db).SubmitReviewerAsync(reportId, scope, actor, detail, session ?? (_ => Task.FromResult(true)), default);
        }
        async Task<ReviewOperationResponse> Save(CaseReviewDetailDto detail)
        {
            await using var db = Open();
            return await Review(db).SaveReviewerDraftAsync(reportId, scope, actor, detail, _ => Task.FromResult(true), default);
        }
        async Task CheckNotApproved()
        {
            await using var db = Open();
            Check(await db.ObservationResults.CountAsync() == 0 && await db.CaseResults.CountAsync() == 0 &&
                await db.StructuredOutputs.CountAsync() == 0 && (await db.ClinicalReports.SingleAsync()).ProcessingStatus == "PENDING_REVIEW",
                "draft or rollback left official rows");
        }
        static object Block(string id, string text) => new { page = 1, block_id = id, text, bbox = new[] { 0, 0, 1, 1 } };
        static AiCandidateEvidence Ref(string id) => new([new(id, 1, id, false)], []);
    }

    private static MedicalReviewerAuthorization.Actor Actor(long id) =>
        MedicalReviewerAuthorization.GetActor(new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, id.ToString()), new(AuthRegistration.SessionClaim, "fixture"),
             new(ClaimTypes.Role, "MEDICAL_REVIEWER"), new("amr", "pwd"), new("amr", "email_otp")], AuthRegistration.Scheme)))!;

    private static ReviewExtractedFieldDto Field(CaseReviewDetailDto detail, string name) =>
        detail.RequiredFields.Single(field => field.Key == name);

    private static CaseReviewDetailDto Copy(CaseReviewDetailDto detail) =>
        JsonSerializer.Deserialize<CaseReviewDetailDto>(JsonSerializer.Serialize(detail, Json), Json)!;

    private static CaseReviewDetailDto Detail() => new()
    {
        CaseId = "42", MaskedMrn = "synthetic", PublicationVersion = "verified", FieldSourceVersion = "fields", OcrAttemptId = Guid.NewGuid(),
        RequiredFields = [new() { Key = "case_summary", Label = "摘要", Value = "AI", Kind = ReviewFieldKind.TextArea }],
        Pages = [new(1, [new("HR 71 BPM", "l1"), new("HR 89 BPM", "l2")])],
        Observations =
        [
            new() { Key = "first", Item = "HR", Unit = "BPM", Value = "71", OriginalValue = "71", SourceLineKey = "l1",
                SourcePage = 1, ProjectionOnly = true, MeasurementKey = "same" },
            new() { Key = "second", Item = "HR", Unit = "BPM", Value = "89", OriginalValue = "89", SourceLineKey = "l2",
                SourcePage = 1, ProjectionOnly = true, MeasurementKey = "same" }
        ],
        ImportantResults =
        [
            new() { Key = "finding", Title = "HR 71 BPM", OriginalTitle = "HR 71 BPM", Source = "fixture",
                SourcePage = 1, SourceLineKey = "l1", ProjectionOnly = true, MeasurementKey = "same", Significance = ReviewSignificance.Undetermined },
            new() { Key = "unused", Title = "Unused finding", Source = "fixture", ProjectionOnly = true }
        ],
        OcrSources =
        {
            ["first"] = new([1], [new(1, "b1", [0, 0, 1, 1], "l1")]),
            ["finding"] = new([1], [new(1, "b1", [0, 0, 1, 1], "l1")])
        }
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
