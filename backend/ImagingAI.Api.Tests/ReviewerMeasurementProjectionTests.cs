using System.Text.Json;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;

internal static class ReviewerMeasurementProjectionTests
{
    internal static void Register(Action<string, Func<Task>> test)
    {
        test("Cardiac preview binds cells to real rows, deduplicates reliable AI evidence and isolates conflicts", Projection);
        test("Case 59 resumes Vital Signs after a verified unit continuation and approves the sourced readings", SplitRespiratoryUnit);
        test("Case 61 table geometry preserves OCR anchors across scales and rejects ambiguous evidence", TableGeometry);
        test("Development review accepts a complete pressure cell or page citation and audits its real evidence", ManualPressureReading);
        test("Development draft replay treats incomplete pressure alignment as a sourced manual warning", () => ManualPressureRanges());
        test("A manually adopted narrative survives draft reload, submission preflight and local FHIR", () => ManualPressureRanges(reviewNarrative: true));
        test("Development range evidence supports bilingual intervals, MAP, BP and oxygen saturation", ManualRangeFormats);
        test("Case 60 six measurements, eight pressure rows and legacy draft evidence stay compatible", LegacyTableDraft);
        test("Phase 5.3-A preview cannot write clinical results or produce approval output", WriteIsolation);
        test("Phase 5.3-A.1 restores draft-only summaries and findings without changing approval safety", DraftOnlySummary);
        test("Case 60 accepts independently verified Pressure Summary corrections in clinical and FHIR output", async () =>
        {
            try { await CorrectPressureSummary(); }
            catch (Exception error)
            {
                Console.WriteLine(error);
                throw;
            }
        });
    }

    private static Task SplitRespiratoryUnit()
    {
        var blocks = new List<ReviewOcrSourceDto>();
        Add("vital", "title", "Vital Signs", [187, 960, 387, 1007]);
        Add("time-header", "header", "Time", [207, 1008, 279, 1041]);
        Add("spo2-header", "header", "SpO2", [323, 1007, 404, 1044]);
        Add("hr-header", "header", "HR", [433, 1008, 480, 1039]);
        Add("bp-header", "header", "BP", [558, 1008, 604, 1040]);
        Add("co2-header", "header", "Exp CO2", [820, 1008, 943, 1043]);
        Add("rr-header", "header", "RR", [965, 1008, 1015, 1040]);
        Add("temp-header", "header", "Temp (°C)", [1062, 1007, 1191, 1044]);
        Add("spo2-unit", "unit", "(%)", [343, 1037, 389, 1071]);
        Add("hr-unit", "unit", "(BPM)", [421, 1036, 494, 1072]);
        Add("bp-unit", "unit", "(mmHg)", [536, 1038, 625, 1071]);
        Add("rr-unit", "unit", "(per", [964, 1037, 1018, 1072]);
        Add("rr-suffix", "unit-tail", "min)", [965, 1058, 1018, 1090]);
        Add("time", "reading", "17:58", [209, 1091, 283, 1120]);
        Add("spo2", "reading", "96", [372, 1089, 413, 1122]);
        Add("hr", "reading", "71", [460, 1090, 499, 1120]);
        Add("bp", "reading", "144/70/95", [529, 1093, 652, 1118]);
        Add("pressure", "pressure", "Pressure Summary (mmHg)", [188, 1151, 689, 1198]);

        var expected = new[] { ("SpO2", "96", "%", "spo2"), ("HR", "71", "BPM", "hr"), ("BP", "144/70/95", "mmHg", "bp") };
        var attempt = Guid.NewGuid();
        var current = Project(blocks);
        Check(current.Observations.Count == 3 && current.ImportantResults.Count == 3);
        foreach (var (item, value, unit, id) in expected)
        {
            var row = current.Observations.Single(row => row.Item == item);
            Check(row.Value == value && row.Unit == unit && !row.Confirmed && row.SourceLineKey == "reading");
            Check(current.OcrSources[row.Key!].Blocks.Select(block => block.BlockId)
                .SequenceEqual([id, id + "-header", id + "-unit", "time"]));
            var finding = current.ImportantResults.Single(result => result.MeasurementKey == row.MeasurementKey);
            Check(current.OcrSources[finding.Key].Blocks.Single().BlockId == id);
        }

        var unknown = Project(Replace("rr-suffix", block => block with { Text = "See note" }));
        Check(unknown.Observations.Count == 0 && unknown.ImportantResults.All(item => item.MeasurementKey is null));
        Check(Project(Replace("rr-unit", block => block with { Text = "(BPM)" })).Observations.Count == 0);
        // Same header column, but the boxes barely touch horizontally.
        Check(Project(Replace("rr-suffix", block => block with { Bbox = [1017, 1058, 1070, 1090] })).Observations.Count == 0);
        Check(Project([.. blocks, new(1, "unexpected-cell", [206, 1058, 286, 1090], "unit-tail")
            { Text = "See note" }]).Observations.Count == 0);

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var finding in unknown.ImportantResults)
        {
            finding.Confirmed = true;
            finding.EvidenceReviewed = true;
            finding.ReviewedTitle = finding.Title;
        }
        var legacy = OcrReviewService.CreateReviewerDraft(unknown, unknown, 42, 7, current.Version, fullDraft: true);
        var legacyJson = JsonSerializer.Serialize(legacy, json);
        Check(!OcrReviewService.TryApplyReviewerDraft(current, 42, 7, current.Version, legacyJson));
        Check(!current.ReviewDraftVerified && current.Observations.All(row => !row.Confirmed) &&
            current.ImportantResults.All(row => !row.Confirmed && !row.EvidenceReviewed && row.ReviewedTitle is null));
        current.DraftSourceConflict = true;
        Check(OcrReviewService.ReviewerProjectionWriteBlock(current, submitting: true) is not null);

        var submitted = JsonSerializer.Deserialize<CaseReviewDetailDto>(JsonSerializer.Serialize(current, json), json)!;
        foreach (var row in submitted.Observations)
        {
            row.Confirmed = true;
            row.ReviewedValue = row.Value;
            var finding = submitted.ImportantResults.Single(item => item.MeasurementKey == row.MeasurementKey);
            finding.Title = finding.ReviewedTitle = ReviewerDecisionPolicy.MeasurementText(row);
            finding.Confirmed = true;
        }
        submitted.ReviewedSummary = "";
        Check(OcrReviewService.CanApplyReviewerEdits(current, submitted));
        var draft = OcrReviewService.CreateReviewerDraft(current, submitted, 42, 7, current.Version + 1, fullDraft: true);
        var draftJson = JsonSerializer.Serialize(draft, json);
        current = Project(blocks);
        current.Version = draft.Version;
        Check(legacy.Version + 1 == draft.Version && JsonSerializer.Serialize(legacy, json) == legacyJson);
        Check(!OcrReviewService.TryApplyReviewerDraft(current, 42, 7, current.Version, legacyJson));
        Check(OcrReviewService.TryApplyReviewerDraft(current, 42, 7, current.Version, draftJson) &&
            current.ReviewDraftVerified && !current.DraftSourceConflict);
        submitted.Version = draft.Version;
        submitted.DraftSourceConflict = false;
        Check(ReviewerDecisionPolicy.ValidateApproval(current, submitted, out var approval) is null &&
            approval is { Observations.Count: 3, Results.Count: 3 });
        var report = new ClinicalReport { ReportId = 42 };
        Check(OcrReviewService.TryApplyApprovedObservations(report, current.Observations, approval!, out var reviewed));
        OcrReviewService.ApplyEditsToEntities(report, submitted, 7, true, current, approval);
        var (structured, fhir) = OcrReviewService.BuildReviewerApprovalOutput(report, current, submitted, reviewed, approval)!.Value;
        using var snapshot = JsonDocument.Parse(structured);
        Check(snapshot.RootElement.GetProperty("importantResults").GetArrayLength() == 3);
        using var bundle = JsonDocument.Parse(fhir);
        Check(bundle.RootElement.GetProperty("entry").EnumerateArray().Count(entry =>
            entry.GetProperty("resource").GetProperty("resourceType").GetString() == "Observation") == 3);
        return Task.CompletedTask;

        IEnumerable<ReviewOcrSourceDto> Replace(string id, Func<ReviewOcrSourceDto, ReviewOcrSourceDto> edit) =>
            blocks.Select(block => block.BlockId == id ? edit(block) : block);

        CaseReviewDetailDto Project(IEnumerable<ReviewOcrSourceDto> input)
        {
            var detail = Detail(attempt);
            detail.RequiredFields.Single(field => field.Key == "case_summary").Value = "";
            var index = Index(detail, input);
            var projection = OcrReviewService.ProjectOcrMeasurements(detail, index)!;
            var findings = expected.Select((row, n) => new AiFindingCandidate($"{row.Item1}: {row.Item2} {row.Item3}",
                new([new($"T{49 + n}", 1, row.Item4, false)], []))).ToArray();
            OcrReviewService.ProjectAiCandidate(detail, new(null, new(null, null), [], findings, true), index, projection);
            foreach (var item in detail.ImportantResults) item.OriginalTitle = item.Title;
            foreach (var row in detail.Observations) row.OriginalValue = row.Value;
            return detail;
        }

        void Add(string id, string line, string text, int[] bbox) => blocks.Add(new(1, id, bbox, line) { Text = text });
    }

    private static Task TableGeometry()
    {
        foreach (var scale in new[] { 0.75, 1.0, 2.5 })
        {
            var blocks = TableFixture(compact: true, scale);
            var detail = Detail();
            var index = Index(detail, blocks);
            var projection = OcrReviewService.ProjectOcrMeasurements(detail, index)!;
            Check(projection.HasCardiacLayout && projection.Local.Count == 3);
            Check(projection.PressureRowsComplete && projection.PressureRows.Count == 8);
            Check(projection.PressureRows[1].Time.Text == projection.PressureRows[2].Time.Text &&
                projection.PressureRows[1].Site!.Text != projection.PressureRows[2].Site!.Text &&
                projection.PressureRows[2].Mean!.Text == "96");
            foreach (var (item, value, unit, cell) in new[]
            {
                ("SpO2", "96", "%", 1), ("HR", "71", "BPM", 2), ("BP", "144/70/95", "mmHg", 3)
            })
            {
                var row = detail.Observations.Single(row => row.Item == item);
                Check(row.Value == value && row.Unit == unit && !row.Confirmed && row.SourcePage == 1);
                var evidence = detail.OcrSources[row.Key!].Blocks;
                Check(evidence.Select(block => block.BlockId).SequenceEqual(
                    [$"value-{cell}", $"header-{cell}", $"unit-{cell}", "value-0"]));
                Check(evidence[0] == blocks.Single(block => block.BlockId == $"value-{cell}"));
            }

            var candidate = new AiReviewCandidate(null, new(null, null),
            [
                new("BP", "143/70/95", "mmHg", Ref("value-3")),
                new("HR", "71", "BPM", Ref("header-2")),
                new("HR", "71", "BPM", Ref("value-2", "pressure-0-0")),
                new("HR", "71", "BPM", Ref("unknown")),
                new("HR", "71", "BPM", new([new("P1", 1, null, true)], []))
            ], [], true);
            OcrReviewService.ProjectAiCandidate(detail, candidate, index, projection);
            Check(detail.Observations.Count == 4 && detail.Observations.All(row => !row.Confirmed));
            Check(detail.Observations.Single(row => row.Value == "143/70/95").MeasurementKey ==
                detail.Observations.Single(row => row.Value == "144/70/95").MeasurementKey);
            Check(detail.AiSuggestions.Count == 4);
        }

        var original = TableFixture(compact: true, scale: 1);
        var missingHeader = ProjectWithout("header-3");
        Check(!missingHeader.HasCardiacLayout && missingHeader.Local.Count == 0 &&
            missingHeader.PressureRowsComplete && missingHeader.PressureRows.Count == 8);
        var missingCells = ProjectWithout("unit-1", "value-2", "pressure-4-3");
        Check(missingCells.Local.Single().Item == "BP" && !missingCells.PressureRowsComplete &&
            missingCells.PressureRows.Count == 7);
        var missingPressureHeader = ProjectWithout("pressure-header-2");
        Check(missingPressureHeader.Local.Count == 3 && missingPressureHeader.PressureRows.Count == 0);
        return Task.CompletedTask;

        ReviewerMeasurementProjection ProjectWithout(params string[] excluded)
        {
            var detail = Detail();
            return OcrReviewService.ProjectOcrMeasurements(detail, Index(detail,
                original.Where(block => !excluded.Contains(block.BlockId))))!;
        }

        static AiCandidateEvidence Ref(params string[] ids) =>
            new(ids.Select(id => new AiEvidenceLocation("T-" + id, 1, id, false)).ToArray(), []);
    }

    private static Task ManualPressureRanges(bool reviewNarrative = false)
    {
        string[] ranges = ["Systolic pressure ranges from 124 to 159 mmHg", "Diastolic pressure ranged from 64 to 69 mmHg",
            "Mean arterial pressure ranges from 65 to 99mmHg"];
        // A site label crosses the inferred column boundary. Keep the verified numeric cells.
        var blocks = TableFixture(compact: true, scale: 1).Select(block => block.Text == "AO"
            ? block with { Bbox = [198, block.Bbox[1], 223, block.Bbox[3]] } : block).ToArray();
        var detail = Detail();
        detail.RequiredFields.Add(new() { Key = "study_number", Label = "檢查單號", Value = "SYNTH-456" });
        detail.DevelopmentManualReview = true;
        detail.RequiredFields.Single(field => field.Key == "case_summary").Value = "";
        var sources = Index(detail, blocks);
        detail.SummaryEvidence = sources;
        var projection = OcrReviewService.ProjectOcrMeasurements(detail, sources, omitAnthropometrics: true)!;
        Check(!projection.PressureRowsComplete && projection.PressureRows.Count == 8);
        var evidence = new AiCandidateEvidence([new("T1", 1, "pressure-0-2", false)], []);
        string[] proposed = [ranges[0], ranges[1], "Mean arterial pressure ranges from 84 to 96 mmHg"];
        OcrReviewService.ProjectAiCandidate(detail, new(null, new(string.Join("; ", ranges), null), [],
            proposed.Select(range => new AiFindingCandidate(range, evidence)).ToArray(), true), sources, projection);
        foreach (var row in detail.Observations)
        {
            row.OriginalValue = row.Value;
            row.Confirmed = true;
            row.ReviewedValue = row.Value;
        }
        foreach (var (finding, index) in detail.ImportantResults.Select((finding, index) => (finding, index)))
        {
            finding.OriginalTitle = finding.Title;
            finding.Title = ranges[index];
            finding.Confirmed = finding.EvidenceReviewed = true;
            finding.ReviewedTitle = finding.Title;
        }
        detail.ReviewedSummary = ReviewerDecisionPolicy.Summary(detail);
        detail.ReviewDraftVerified = true;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        if (reviewNarrative)
        {
            var field = detail.RequiredFields.Single(item => item.Key == "case_summary");
            field.Value = detail.ReviewedSummary =
                "The accompanying narrative describes the context of a catheterization encounter. " +
                "Vital signs recorded show an oxygen saturation of 96% and a heart rate of 71 BPM, with blood pressure at 144/70 mmHg. " +
                "The pressure summary indicates systolic pressures ranging from 124 to 159 mmHg across different anatomical sites. " +
                "附表以圖表補足檢查過程與背景脈絡。";
            var snapshot = OcrReviewService.CreateReviewerDraft(detail, detail, 42, 7, detail.Version, fullDraft: true);
            detail.ReviewedSummary = null;
            Check(OcrReviewService.TryApplyReviewerDraft(detail, 42, 7, detail.Version, JsonSerializer.Serialize(snapshot, json)));
            var request = JsonSerializer.Deserialize<CaseReviewDetailDto>(JsonSerializer.Serialize(detail, json), json)!;
            Check(OcrReviewService.HasReviewerStudyNumber(request.RequiredFields) && OcrReviewService.CanApplyReviewerEdits(detail, request));
            var reloadBlocks = OcrReviewService.EvaluateReviewerApproval(detail, detail, out var reload);
            var submitBlocks = OcrReviewService.EvaluateReviewerApproval(detail, request, out var submittedApproval);
            Check(reloadBlocks.Count == 0 && submitBlocks.Count == 0 &&
                reload!.Warnings.Any(warning => warning.Code == "summary_source_alignment_incomplete"));
            var webJson = new JsonSerializerOptions(json)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            var web = JsonSerializer.Deserialize<ImagingAI.Web.Models.CaseReviewDetail>(JsonSerializer.Serialize(detail, json), webJson)!;
            var browser = new ImagingAI.Web.Services.ReviewerSubmission();
            browser.Reset(web);
            Check(browser.GetBlockers(web, formal: true).Count == 0);
            var staged = new ClinicalReport { ReportId = 42 };
            Check(OcrReviewService.TryApplyApprovedObservations(staged, detail.Observations, submittedApproval!, out var rows));
            OcrReviewService.ApplyEditsToEntities(staged, request, 7, true, detail, submittedApproval);
            var result = OcrReviewService.BuildReviewerApprovalOutput(staged, detail, request, rows, submittedApproval)!.Value;
            var audit = OcrReviewService.AttachManualReview(result.Structured, detail, submittedApproval!, 42, 7, DateTimeOffset.UnixEpoch);
            Check(audit.Contains("summary_source_alignment_incomplete", StringComparison.Ordinal) &&
                audit.Contains("originalAiText", StringComparison.Ordinal) && result.Fhir.Contains("\"Bundle\"", StringComparison.Ordinal));
            request.ReviewedSummary = null;
            Check(OcrReviewService.EvaluateReviewerApproval(detail, request, out _).Single().Code == "summary_unconfirmed");
            Check(!OcrReviewService.TryApplyReviewerDraft(detail, 42, 7, detail.Version,
                JsonSerializer.Serialize(snapshot with { PublicationVersion = "changed" }, json)));
            return Task.CompletedTask;
        }
        var preflight = OcrReviewService.EvaluateReviewerApproval(detail, detail, out var approval);
        var submitted = JsonSerializer.Deserialize<CaseReviewDetailDto>(JsonSerializer.Serialize(detail, json), json)!;
        Check(preflight.Count == 0 && OcrReviewService.EvaluateReviewerApproval(detail, submitted, out _).Count == 0);
        Check(approval!.Warnings.Count(warning => warning.Code == "pressure_evidence_incomplete") == 3 &&
            approval.Warnings.Count(warning => warning.Code == "summary_manual_review") == 3);
        Check(OcrReviewService.ManualReviewItems(detail, approval).All(item => item.Sources.Count > 0));
        var report = new ClinicalReport { ReportId = 68 };
        Check(OcrReviewService.TryApplyApprovedObservations(report, detail.Observations, approval, out var observations));
        OcrReviewService.ApplyEditsToEntities(report, submitted, 7, true, detail, approval);
        var output = OcrReviewService.BuildReviewerApprovalOutput(report, detail, submitted, observations, approval)!.Value;
        using var bundle = JsonDocument.Parse(output.Fhir);
        var resources = bundle.RootElement.GetProperty("entry").EnumerateArray().Select(entry => entry.GetProperty("resource")).ToArray();
        var conclusion = resources.Single(resource => resource.GetProperty("resourceType").GetString() == "DiagnosticReport")
            .GetProperty("conclusion").GetString()!;
        Check(ranges.All(range => conclusion.Contains(range, StringComparison.Ordinal)) &&
            resources.Count(resource => resource.GetProperty("resourceType").GetString() == "Observation") == 3);
        var audited = OcrReviewService.AttachManualReview(output.Structured, detail, approval, 68, 7, DateTimeOffset.UnixEpoch);
        Check(audited.Contains("manually_adopted", StringComparison.Ordinal) &&
            audited.Contains("pressure_evidence_incomplete", StringComparison.Ordinal));
        var summary = detail.RequiredFields.Single(field => field.Key == "case_summary");
        var originalSummary = summary.Value;
        summary.Value = detail.ReviewedSummary =
            "Vital signs recorded show an oxygen saturation of 96% and a heart rate of 71 BPM, with blood pressure at 144/70 mmHg.";
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out var concise).Count == 0 &&
            concise!.SummaryWarningSources.Count == 3);
        summary.Value = detail.ReviewedSummary = "Blood pressure: 145/70 mmHg";
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "summary_claim_unverified");
        summary.Value = detail.ReviewedSummary = originalSummary;

        var first = detail.ImportantResults[0];
        first.Title = "Systolic pressure range: 124–160 mmHg";
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Count > 0);
        first.ReviewedTitle = first.Title;
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _)
            .Single().Code == "measurement_range_conflict");
        foreach (var invalid in new[] { "Systolic pressure range: 124–159 BPM", "AO systolic pressure range: 124–159 mmHg",
                     "No systolic pressure range: 124–159 mmHg", "Systolic pressure range: 124–159 mmHg, recommend treatment" })
        {
            first.Title = first.ReviewedTitle = invalid;
            Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Count > 0);
        }
        first.Title = first.ReviewedTitle = ranges[0];
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Count == 0);
        var mean = detail.ImportantResults[2];
        mean.Title = mean.ReviewedTitle = "Mean arterial pressure ranges from 84 to 99mmHg";
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "measurement_range_conflict");
        mean.Title = mean.ReviewedTitle = ranges[2];
        first.Confirmed = first.EvidenceReviewed = false;
        first.ReviewedTitle = null;
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _).Single().Code == "finding_unconfirmed");
        first.Confirmed = first.EvidenceReviewed = true;
        first.ReviewedTitle = first.Title;
        detail.DevelopmentManualReview = false;
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out _)
            .Count(block => block.Code == "pressure_evidence_incomplete") == 3);
        return Task.CompletedTask;
    }

    private static Task ManualRangeFormats()
    {
        var detail = Detail();
        var index = Index(detail, TableFixture(compact: true, scale: 2));
        var projection = OcrReviewService.ProjectOcrMeasurements(detail, index)!;
        var anchor = index.Blocks.Single(block => block.BlockId == "pressure");
        foreach (var title in new[]
        {
            "Systolic pressure range from 124 to 159 mmHg", "Sys ranges between 124 and 159mmHg",
            "收縮壓範圍：124～159 mmHg", "舒張壓 64 至 69 mmHg", "MAP 65−99 mmHg", "Mean 65-99 mmHg",
            "平均動脈壓：65—99 mmHg", "Heart rate range: 61–75 BPM"
        })
            Check(projection.FindManualPressureRangeEvidence(title, [1], [anchor], out var covered, out var conflict).Count > 0 &&
                !covered && !conflict);
        foreach (var title in new[] { "SpO2 range: 96–96%", "BP range: 144/70/95–144/70/95 mmHg" })
            Check(projection.FindManualPressureRangeEvidence(title, [1], [], out _, out _).Count > 0);
        foreach (var title in new[] { "AO Sys range: 124–159 mmHg", "No Sys range: 124–159 mmHg", "Sys 124–159 mmHg at 18:33" })
            Check(projection.FindManualPressureRangeEvidence(title, [1], [anchor], out _, out _).Count == 0);
        var incompleteIndex = Index(detail, index.Blocks.Where(block => block.BlockId != "pressure-4-2"));
        var incomplete = OcrReviewService.ProjectOcrMeasurements(detail, incompleteIndex)!;
        var recovered = incomplete.FindManualPressureRangeEvidence("Sys 124–159 mmHg", [1], [anchor], out var complete, out var contradicted);
        Check(!complete && !contradicted && recovered.Any(block => block.BlockId == "pressure-4-0") &&
            recovered.All(block => block.BlockId != "pressure-4-2"));
        Check(incomplete.FindManualPressureRangeEvidence("Sys 124–158 mmHg", [1], [anchor], out _, out contradicted).Count == 0 &&
            contradicted);
        return Task.CompletedTask;
    }

    private static Task ManualPressureReading()
    {
        const string reading = "AO systolic pressure: 145 mmHg";
        var local = TableFixture(compact: true, scale: 1);
        var exact = new AiCandidateEvidence([new("T1", 1, "pressure-5-2", false)], []);
        var page = new AiCandidateEvidence([new("P1", 1, null, true)], []);

        var detail = Reviewed(reading, exact, development: true);
        Check(OcrReviewService.EvaluateReviewerApproval(detail, detail, out var approval).Count == 0 &&
            approval?.Warnings is [{ Code: "finding_manual_review" }]);
        Check(approval!.FindingWarningSources.Values.Single().Any(block => block.BlockId == "pressure-header-2"));
        var report = new ClinicalReport { ReportId = 60 };
        Check(OcrReviewService.TryApplyApprovedObservations(report, detail.Observations, approval, out var rows));
        OcrReviewService.ApplyEditsToEntities(report, detail, 7, true, detail, approval);
        var output = OcrReviewService.BuildReviewerApprovalOutput(report, detail, detail, rows, approval)!.Value;
        Check(output.Structured.Contains(reading, StringComparison.Ordinal));
        using var fhir = JsonDocument.Parse(output.Fhir);
        Check(fhir.RootElement.GetProperty("entry").EnumerateArray().Count(entry =>
            entry.GetProperty("resource").GetProperty("resourceType").GetString() == "Observation") == 3);

        var pageDetail = Reviewed(reading, page, development: true);
        Check(OcrReviewService.EvaluateReviewerApproval(pageDetail, pageDetail, out var pageApproval).Count == 0);
        var audited = OcrReviewService.ManualReviewItems(pageDetail, pageApproval!).Single().Sources;
        Check(audited is [{ Page: 1, BlockId: null, LineKey: null }]);

        var strict = Reviewed(reading, exact, development: false);
        Check(OcrReviewService.EvaluateReviewerApproval(strict, strict, out _).Single().Code == "finding_claim_unverified");
        foreach (var wrong in new[] { "AO systolic pressure: 146 mmHg", "RRA systolic pressure: 145 mmHg",
                     "AO systolic pressure: 145 kPa", "AO systolic pressure at 18:31: 145 mmHg",
                     "No AO systolic pressure: 145 mmHg" })
        {
            var invalid = Reviewed(wrong, exact, development: true);
            Check(OcrReviewService.EvaluateReviewerApproval(invalid, invalid, out _).Single().Code == "finding_claim_unverified");
        }
        var crossRow = Reviewed(reading, new([new("T1", 1, "pressure-5-2", false),
            new("T2", 1, "pressure-4-1", false)], []), development: true);
        Check(OcrReviewService.EvaluateReviewerApproval(crossRow, crossRow, out _).Single().Code == "finding_claim_unverified");
        pageDetail.ImportantResults.Single().Confirmed = false;
        Check(OcrReviewService.EvaluateReviewerApproval(pageDetail, pageDetail, out _).Single().Code == "invalid_review_decisions");
        return Task.CompletedTask;

        CaseReviewDetailDto Reviewed(string claim, AiCandidateEvidence evidence, bool development)
        {
            var review = Detail();
            review.RequiredFields.Single(field => field.Key == "case_summary").Value = "";
            review.DevelopmentManualReview = development;
            var index = Index(review, local);
            review.SummaryEvidence = index;
            var projection = OcrReviewService.ProjectOcrMeasurements(review, index, omitAnthropometrics: true);
            OcrReviewService.ProjectAiCandidate(review, new(null, new(null, null), [], [new(claim, evidence)], true), index, projection);
            foreach (var observation in review.Observations)
            {
                observation.Confirmed = true;
                observation.ReviewedValue = observation.Value;
            }
            var finding = review.ImportantResults.Single();
            finding.Confirmed = finding.EvidenceReviewed = true;
            finding.ReviewedTitle = finding.Title;
            review.ReviewedSummary = ReviewerDecisionPolicy.Summary(review);
            review.ReviewDraftVerified = true;
            return review;
        }
    }

    private static Task LegacyTableDraft()
    {
        var blocks = TableFixture(compact: false, scale: 1);
        var detail = Detail();
        var legacy = Detail(detail.OcrAttemptId);
        // Construct the pre-change evidence ordering and keys independently of the new projection.
        foreach (var (item, value, unit, ids) in new (string, string, string, string[])[]
        {
            ("Height", "170", "cm", ["body-0-1", "body-0-0"]),
            ("Weight", "72", "kg", ["body-1-1", "body-1-0"]),
            ("BSA", "1.85", "m²", ["body-2-1", "body-2-0"]),
            ("SpO2", "96", "%", ["value-1", "header-1", "unit-1", "value-0"]),
            ("HR", "71", "BPM", ["value-2", "header-2", "unit-2", "value-0"]),
            ("BP", "144/70/95", "mmHg", ["value-3", "header-3", "unit-3", "value-0"])
        })
        {
            var evidence = ids.Select(id => blocks.Single(block => block.BlockId == id)).ToArray();
            var key = $"measurement:{legacy.OcrAttemptId:N}:1:{ids[0]}:{item.ToUpperInvariant()}";
            legacy.Observations.Add(new()
            {
                Key = key, MeasurementKey = key, Item = item, Unit = unit, Value = value, OriginalValue = value,
                SourcePage = 1, SourceLineKey = evidence[0].LineKey, ProjectionOnly = true,
                Confirmed = true, ReviewedValue = value
            });
            legacy.OcrSources[key] = new([1], evidence);
        }
        var projection = OcrReviewService.ProjectOcrMeasurements(detail, Index(detail, blocks))!;
        Check(projection.Local.Count == 6 && projection.PressureRowsComplete && projection.PressureRows.Count == 8);
        Check(projection.CompareAggregate("HR range 61–75 BPM", []).Blocks.Length == 32);
        foreach (var row in detail.Observations) row.OriginalValue = row.Value;
        legacy.ReviewedSummary = ReviewerDecisionPolicy.Summary(legacy);
        var draft = OcrReviewService.CreateReviewerDraft(legacy, legacy, 60, 7, detail.Version, fullDraft: true);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Check(!OcrReviewService.TryApplyReviewerDraft(detail, 60, 7, detail.Version,
            JsonSerializer.Serialize(draft with { PublicationVersion = "different" }, json)));
        Check(!OcrReviewService.TryApplyReviewerDraft(detail, 60, 7, detail.Version,
            JsonSerializer.Serialize(draft with { OcrAttemptId = Guid.NewGuid() }, json)));
        Check(!OcrReviewService.TryApplyReviewerDraft(detail, 60, 7, detail.Version,
            JsonSerializer.Serialize(draft with { FieldSourceVersion = "different" }, json)));
        Check(detail.Observations.All(row => !row.Confirmed));
        Check(OcrReviewService.TryApplyReviewerDraft(detail, 60, 7, detail.Version, JsonSerializer.Serialize(draft, json)));
        Check(detail.Observations.All(row => row.Confirmed && row.ReviewedValue == row.OriginalValue));
        return Task.CompletedTask;
    }

    private static ReviewerOcrSourceIndex Index(CaseReviewDetailDto detail, IEnumerable<ReviewOcrSourceDto> blocks) =>
        new(detail.PublicationVersion!, detail.OcrAttemptId, blocks.ToDictionary(block => (block.Page, block.BlockId)));

    private static List<ReviewOcrSourceDto> TableFixture(bool compact, double scale)
    {
        var blocks = new List<ReviewOcrSourceDto>();
        if (!compact)
        {
            AddRow("body-0", "body0", 16, [10, 100], ["Height", "170 cm"]);
            AddRow("body-1", "body1", 36, [10, 100], ["Weight", "72 kg"]);
            AddRow("body-2", "body2", 56, [10, 100], ["BSA", "1.85 m²"]);
        }
        Add("vital", "title", 64, 392, 71, 19, "Vital Signs");
        var headerY = compact ? 411 : 423;
        Add("header-0", "header", 70, headerY, 28, 15, "Time");
        Add("header-1", "header", 110, headerY, 32, 15, "SpO2");
        Add("header-2", "header", 148, headerY + 1, 22, 14, "HR");
        Add("header-3", compact ? "title" : "header", 191, headerY - 1, 20, 16, "BP");
        Add("header-4", "header", 231, headerY, 47, 14, "Insp CO2");
        Add("unit-1", compact ? "header" : "units", 116, headerY + (compact ? 11 : 20), 21, 17, "(%)");
        Add("unit-2", compact ? "header" : "units", 145, headerY + (compact ? 12 : 20), 28, 15, "(BPM)");
        Add("unit-3", compact ? "header" : "units", 184, headerY + (compact ? 12 : 20), 35, 15, "(mmHg)");
        var valueY = compact ? 444 : 466;
        Add("value-0", "value", 70, valueY, 30, 15, "17:58");
        Add("value-1", "value", 128, valueY + 1, 16, 13, "96");
        Add("value-2", "value", 157, valueY + 1, 17, 13, "71");
        Add("value-3", "value", 182, valueY + 2, 45, 11, "144/70/95");
        var pressureY = compact ? 472 : 500;
        Add("pressure", "pressure", 65, pressureY, 173, 17, "Pressure Summary (mmHg)");
        int[] x = [79, 159, 234, 281, 357, 525];
        AddRow("pressure-header", "pressure-header", pressureY + 29, x, ["Time", "Site", "Sys", "Dias", "Mean", "HR"]);
        Add("pressure-bpm", "pressure-header-units", 525, pressureY + 41, 25, 12, "(BPM)");
        string[][] rows =
        [
            ["18:04", "RRA", "159", "69", "95", "69"],
            ["18:06", "AO", "131", "66", "84", "66"],
            ["18:06", compact ? "LV" : "AO", "134", "65", "96", "61"],
            ["18:20", "AO", "142", "65", "65", "71"],
            ["18:31", "AO", "124", "67", "91", "66"],
            ["18:33", "AO", "145", "66", "99", "72"],
            ["18:37", "AO", "135", "64", "94", "73"],
            ["18:40", "AO", "126", "65", "92", "75"]
        ];
        for (var i = 0; i < rows.Length; i++) AddRow($"pressure-{i}", $"pressure-{i}", pressureY + 56 + i * 15, x, rows[i]);
        Add("supplies", "supplies", 65, pressureY + 180, 150, 17, "Supplies Summary");
        AddRow("supplies-row", "supplies-row", pressureY + 204, x, ["18:45", "Sheath", "999", "999", "999", "999"]);
        return blocks;

        void AddRow(string id, string line, int y, int[] columns, string[] values)
        {
            for (var i = 0; i < values.Length; i++) Add($"{id}-{i}", line, columns[i], y, 28, 13, values[i]);
        }
        void Add(string id, string line, int x, int y, int width, int height, string text) =>
            blocks.Add(new(1, id, [Scaled(x), Scaled(y), Scaled(x + width), Scaled(y + height)], line) { Text = text });
        int Scaled(int value) => (int)Math.Round(value * scale);
    }

    private static Task CorrectPressureSummary()
    {
        const string wrong = "收縮壓範圍 124–159 mmHg，舒張壓範圍 60–69 mmHg，心率範圍 61–79 BPM";
        const string corrected = "收縮壓範圍 124–159 mmHg，舒張壓範圍 64–69 mmHg，心率範圍 61–75 BPM";
        var blocks = new Dictionary<(int, string), ReviewOcrSourceDto>();
        AddLine(0, "Vital Signs");
        AddLine(1, "Time", "SpO2", "HR", "BP");
        AddLine(2, "Time", "%", "BPM", "mmHg");
        AddLine(3, "09:30", "95", "70", "120/70");
        AddLine(4, "09:40", "96", "72", "122/72");
        AddLine(5, "Pressure Summary (mmHg)");
        AddLine(6, "Time", "Site", "Sys", "Dias", "HR");
        AddLine(7, "09:50", "A", "124", "66", "75");
        AddLine(8, "09:55", "A", "159", "64", "65");
        AddLine(9, "10:00", "A", "138", "69", "61");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var attempt = Guid.NewGuid();
        var evidence = new AiCandidateEvidence([new("T1", 1, "b7-2", false)], []);
        var candidate = new AiReviewCandidate(null, new(wrong, null), [], [new(wrong, evidence), new("HR range 1–99 BPM", evidence)], true);
        var source = Project();
        Check(source.Observations.Count == 6);
        var submitted = JsonSerializer.Deserialize<CaseReviewDetailDto>(JsonSerializer.Serialize(source, json), json)!;
        submitted.ImportantResults[1].Rejected = true;
        foreach (var row in submitted.Observations)
        {
            row.Confirmed = true;
            row.ReviewedValue = row.Value;
        }
        var wrongDraft = Reload(wrong, reviewed: true);
        Check(ReviewerDecisionPolicy.ValidateApproval(wrongDraft, submitted, out _)?.StartsWith("請先核對原文") == true);
        var uncheckedDraft = Reload(corrected, reviewed: false);
        Check(ReviewerDecisionPolicy.ValidateApproval(uncheckedDraft, submitted, out _) is not null);
        var ready = Reload(corrected, reviewed: true);
        Check(ReviewerDecisionPolicy.ValidateApproval(wrongDraft, submitted, out _)?.StartsWith("請先儲存") == true);
        Check(OcrReviewService.CanApplyReviewerEdits(ready, submitted));
        Check(ReviewerDecisionPolicy.ValidateApproval(ready, submitted, out var finalApproval) is null);
        var report = new ClinicalReport { ReportId = 60 };
        Check(OcrReviewService.TryApplyApprovedObservations(report, ready.Observations, finalApproval!, out var rows));
        OcrReviewService.ApplyEditsToEntities(report, submitted, 7, true, ready, finalApproval);
        var (structured, fhir) = OcrReviewService.BuildReviewerApprovalOutput(report, ready, submitted, rows, finalApproval)!.Value;
        using var snapshot = JsonDocument.Parse(structured);
        var finding = snapshot.RootElement.GetProperty("importantResults").EnumerateArray().Single();
        Check(finding.GetProperty("title").GetString() == corrected && finding.GetProperty("originalTitle").GetString() == wrong &&
            snapshot.RootElement.GetProperty("sources").GetProperty("ai-finding-1:comparison").GetProperty("blocks").GetArrayLength() == 12 &&
            report.CaseResults.Single().ResultText == corrected && report.CaseResults.Single().ReviewedBy == 7);
        using var bundle = JsonDocument.Parse(fhir);
        var resources = bundle.RootElement.GetProperty("entry").EnumerateArray().Select(entry => entry.GetProperty("resource")).ToArray();
        Check(resources.Count(resource => resource.GetProperty("resourceType").GetString() == "Observation") == 6 &&
            resources.Single(resource => resource.GetProperty("resourceType").GetString() == "DiagnosticReport")
                .GetProperty("conclusion").GetString() == corrected && !fhir.Contains("1–99", StringComparison.Ordinal));
        ready.OcrSources.Remove("ai-finding-1:comparison");
        Check(ReviewerDecisionPolicy.ValidateApproval(ready, submitted, out _) is not null);
        var incomplete = Project(blocks.Where(pair => pair.Key.Item2 != "b8-3").ToDictionary());
        Check(incomplete.PressureEvidence is { PressureRowsComplete: false });
        Check(incomplete.PressureEvidence!.SupportsPressureRanges(corrected,
            incomplete.OcrSources["ai-finding-1:comparison"].Blocks) == false);
        return Task.CompletedTask;

        CaseReviewDetailDto Project(IReadOnlyDictionary<(int, string), ReviewOcrSourceDto>? sourceBlocks = null)
        {
            var detail = new CaseReviewDetailDto
            {
                CaseId = "60", MaskedMrn = "synthetic", PublicationVersion = "verified", FieldSourceVersion = "fields",
                OcrAttemptId = attempt, Pages = [new(1, [])],
                RequiredFields = [new() { Key = "study_number", Label = "檢查單號", Value = "CASE-60-TEST" },
                    new() { Key = "reportType", Label = "報告類型" },
                    new() { Key = "case_summary", Label = "摘要", Kind = ReviewFieldKind.TextArea }]
            };
            var index = new ReviewerOcrSourceIndex(detail.PublicationVersion, attempt, sourceBlocks ?? blocks);
            OcrReviewService.ProjectAiCandidate(detail, candidate, index, OcrReviewService.ProjectOcrMeasurements(detail, index));
            foreach (var item in detail.ImportantResults) item.OriginalTitle = item.Title;
            foreach (var row in detail.Observations) row.OriginalValue = row.Value;
            return detail;
        }

        CaseReviewDetailDto Reload(string title, bool reviewed)
        {
            submitted.ImportantResults[0].Title = title;
            submitted.ImportantResults[0].ReviewedTitle = title;
            submitted.ImportantResults[0].Confirmed = true;
            submitted.ImportantResults[0].EvidenceReviewed = reviewed;
            submitted.RequiredFields.Single(field => field.Key == "case_summary").Value = title;
            submitted.ReviewedSummary = title;
            var draft = OcrReviewService.CreateReviewerDraft(source, submitted, 60, 7, 1, fullDraft: true);
            var reloaded = Project();
            Check(OcrReviewService.TryApplyReviewerDraft(reloaded, 60, 7, 1, JsonSerializer.Serialize(draft, json)));
            return reloaded;
        }

        void AddLine(int row, params string[] cells)
        {
            for (var col = 0; col < cells.Length; col++)
            {
                var key = $"b{row}-{col}";
                blocks.Add((1, key), new(1, key, [col * 100, row * 40, col * 100 + 55, row * 40 + 22], $"row-{row}")
                    { Text = cells[col] });
            }
        }
    }

    private static Task Projection()
    {
        var detail = Detail();
        var sources = new List<ReviewOcrSourceDto>();
        AddLine(0, (20, "Other field"), (180, "Height"), (260, "182 cm"));
        AddLine(1, (20, "Other field"), (180, "Weight"), (260, "81 kg"));
        AddLine(2, (20, "Other field"), (180, "BSA"), (260, "2.02 m²"));
        AddLine(3, (20, "Vital Signs"));
        AddLine(4, (20, "Time"), (150, "SpO2"), (250, "HR"), (350, "BP"), (460, "LOC"));
        AddLine(5, (150, "(%)"), (250, "(BPM)"), (350, "(mmHg)"));
        AddLine(6, (20, "09:41"), (150, "95"), (250, "77"), (350, "121/69/85"));
        AddLine(7, (20, "09:44"), (150, "94"), (250, "75"), (350, "125/67/90"));
        AddLine(8, (20, "Pressure Summary (mmHg)"));
        AddLine(9, (20, "Time"), (120, "Site"), (220, "Sys"), (320, "Dias"), (420, "HR"));
        AddLine(10, (20, "09:50"), (120, "A"), (220, "135"), (320, "63"), (420, "62"));
        AddLine(11, (20, "09:55"), (180, "catheter"), (220, "143"), (320, "73"), (420, "66"));
        AddLine(12, (20, "Temperature: 36.7 °C"));
        detail.ImportantResults.Add(new() { Key = "old-title", Title = "Vital Signs", Source = "OCR" });
        detail.ImportantResults.Add(new() { Key = "old-null", Title = "LOC: null", Source = "OCR" });
        detail.ImportantResults.Add(new() { Key = "old-valid", Title = "Verified local finding", Source = "OCR" });

        var index = new ReviewerOcrSourceIndex(detail.PublicationVersion!, detail.OcrAttemptId,
            sources.ToDictionary(block => (block.Page, block.BlockId)));
        var projection = OcrReviewService.ProjectOcrMeasurements(detail, index)!;
        Check(projection.HasCardiacLayout && projection.PressureRows.Count == 2 && detail.Observations.Count == 9);
        var firstHr = detail.Observations.Single(row => row.Item == "HR" && row.Value == "77");
        var laterHr = detail.Observations.Single(row => row.Item == "HR" && row.Value == "75");
        Check(firstHr.MeasurementKey != laterHr.MeasurementKey && firstHr.SourceLineKey == "deid-p1-r6");
        Check(detail.Observations.Single(row => row.Value == "121/69/85") is
            { Unit: "mmHg", ReferenceRange: "—", CodeMapped: false, Flag: ReviewObservationFlag.None, ProjectionOnly: true });

        var ai = new AiReviewCandidate("cardiac_report", new("HR range 66–77 BPM", null),
        [
            new("HR", "77", "BPM", Ref("b6-2")),
            new("BP", "123/69/85", "mmHg", Ref("b6-3")),
            new("Temperature", "36.7", "°C", Ref("b12-0")),
            new("SpO2", "94", "%", new([new("P1", 1, null, true)], [])),
            new("HR", "80", "BPM", Ref("b6-2", "b7-2")),
            new("LOC", null, null, Ref("b4-4")),
            new("Age", "50", "Years", Ref("b0-1"))
        ],
        [
            new("Vital Signs", Ref("b3-0")), new("LOC: null", Ref("b4-4")),
            new("HR 77 BPM", Ref("b6-2")),
            new("BP and HR range 66–77 BPM", Ref("b6-2", "b8-0"))
        ], true);
        OcrReviewService.ProjectAiCandidate(detail, ai, index, projection);

        Check(detail.Observations.Single(row => row.Key == firstHr.Key).AiSourceNote!.Contains("一致"));
        var conflict = detail.Observations.Single(row => row.Value == "123/69/85");
        Check(conflict.ProjectionOnly && conflict.AiSourceNote!.Contains("121/69/85") &&
            conflict.MeasurementKey == detail.Observations.Single(row => row.Value == "121/69/85").MeasurementKey);
        Check(detail.Observations.Single(row => row.Item == "Temperature") is { Value: "36.7", ProjectionOnly: true } &&
            detail.Observations.Count == 11 && detail.AiSuggestions.Any(item => item.Text == "LOC") &&
            !detail.AiSuggestions.Any(item => item.Text.Contains("Age")));
        Check(detail.ImportantResults.Count == 3 && detail.ImportantResults.Single(item => item.Key == "ai-finding-3") is
            { MeasurementKey: not null, Significance: ReviewSignificance.Undetermined, Confirmed: false });
        var aggregate = detail.ImportantResults.Single(item => item.Key == "ai-finding-4");
        Check(aggregate.SourceLineKey == "deid-p1-r6" && aggregate.ProjectionOnly &&
            aggregate.EvidenceNote!.Contains("來源證據不足，請人工核對完整表格") && aggregate.EvidenceNote.Contains("63 mmHg") &&
            aggregate.EvidenceNote.Contains("62 BPM") && detail.OcrSources[aggregate.ComparisonSourceKey!].Blocks.Count == 8);
        var fullCoverage = projection.CompareAggregate("HR range 66–77 BPM", projection.PressureRows.Select(row => row.Hr).ToArray());
        Check(fullCoverage.Note.Contains("引用完整涵蓋 2 列") && fullCoverage.Note.Contains("來源證據不足"));
        Check(detail.AggregateSummaryPending && detail.RequiredFields.Single(field => field.Key == "case_summary").Value == "Original OCR conclusion");
        return Task.CompletedTask;

        static AiCandidateEvidence Ref(params string[] blocks) => new(blocks.Select(block => new AiEvidenceLocation("T-" + block, 1, block, false)).ToArray(), []);
        void AddLine(int row, params (int X, string Text)[] blocks)
        {
            var lineKey = $"deid-p1-r{row}";
            foreach (var (block, column) in blocks.Select((block, column) => (block, column)))
                sources.Add(new(1, $"b{row}-{column}", [block.X, row * 40, block.X + 55, row * 40 + 22], lineKey) { Text = block.Text });
        }
    }

    private static Task WriteIsolation()
    {
        var current = Detail();
        var submitted = Detail();
        var row = new ReviewObservationRowDto { Key = "ai-observation-1", MeasurementKey = "test", Item = "HR", Unit = "BPM", Value = "77", ProjectionOnly = true };
        current.Observations.Add(row);
        submitted.Observations.Add(row with { ProjectionOnly = false });
        submitted.ImportantResults.Add(new() { Key = "ai-finding-1", Title = "Unverified", Source = "GPT",
            Significance = ReviewSignificance.Undetermined, Confirmed = true, ProjectionOnly = true });
        Check(OcrReviewService.ReviewerProjectionWriteBlock(current, submitting: true) is not null &&
            OcrReviewService.ReviewerProjectionWriteBlock(current, submitting: false) is null);
        var report = new ClinicalReport();
        Check(!OcrReviewService.TryApplyReviewerObservations(report, current.Observations, submitted.Observations, out var reviewed) &&
            reviewed.Count == 0 && report.ObservationResults.Count == 0);
        OcrReviewService.ApplyEditsToEntities(report, submitted, 7, markConfirmedAsApproved: false, current);
        Check(report.CaseResults.Count == 0 && OcrReviewService.BuildReviewerApprovalOutput(report, current, submitted, reviewed) is null);

        var prior = new OcrReviewService.ReviewerDraftSnapshot(1, 42, 7, "verified", "fields", current.OcrAttemptId,
            current.Version, DateTimeOffset.UtcNow, new() { ["reportType"] = "", ["case_summary"] = "Manual" }, [], [], "review notes");
        Check(OcrReviewService.TryApplyReviewerDraft(current, 42, 7, current.Version,
            JsonSerializer.Serialize(prior, new JsonSerializerOptions(JsonSerializerDefaults.Web))) &&
            current.Comment == "review notes" && current.Observations.Single().ProjectionOnly);
        current.ImportantResults.Add(new() { Key = "ai-finding-1", Title = "Original", Source = "GPT", ProjectionOnly = true,
            Significance = ReviewSignificance.Undetermined });
        var previouslyConfirmed = prior with { Results = [new("ai-finding-1", "Human edit", true)] };
        Check(OcrReviewService.TryApplyReviewerDraft(current, 42, 7, current.Version,
            JsonSerializer.Serialize(previouslyConfirmed, new JsonSerializerOptions(JsonSerializerDefaults.Web))) &&
            current.ImportantResults.Single() is { Title: "Human edit", Confirmed: true, ProjectionOnly: true });
        var unmapped = prior with { Results = [new("filtered-old-result", "Keep my original", true)] };
        Check(!OcrReviewService.TryApplyReviewerDraft(current, 42, 7, current.Version,
            JsonSerializer.Serialize(unmapped, new JsonSerializerOptions(JsonSerializerDefaults.Web))) &&
            current.ImportantResults.Single().Title == "Human edit");
        current.DraftSourceConflict = true;
        Check(OcrReviewService.ReviewerProjectionWriteBlock(current, submitting: false) is not null);
        return Task.CompletedTask;
    }

    private static Task DraftOnlySummary()
    {
        const string original = "HR range 66–77 BPM";
        var candidate = new AiReviewCandidate(null, new(original, null), [],
            [new("HR range 66–77 BPM", new([new("P1", 1, null, true)], []))], true);
        var current = Detail();
        var field = Summary(current);
        field.Value = string.Empty;
        OcrReviewService.ProjectAiCandidate(current, candidate);
        Check(Summary(current) is { Value: "【GPT 摘要】HR range 66–77 BPM", Kind: ReviewFieldKind.TextArea,
                Hint: "僅供草稿覆核，來源證據不足" } && current.AggregateSummaryPending &&
            current.ImportantResults.Single() is { ProjectionOnly: true, Confirmed: false });

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var submitted = JsonSerializer.Deserialize<CaseReviewDetailDto>(JsonSerializer.Serialize(current, json), json)!;
        Summary(submitted).Value = "人工草稿摘要";
        var finding = submitted.ImportantResults.Single();
        finding.Title = "人工修正結果";
        finding.Confirmed = true;
        Check(OcrReviewService.CanApplyReviewerEdits(current, submitted) &&
            OcrReviewService.ReviewerProjectionWriteBlock(current, submitting: false) is null &&
            OcrReviewService.ReviewerProjectionWriteBlock(current, submitting: true) is not null);
        var report = new ClinicalReport { CaseSummary = "Existing clinical summary" };
        OcrReviewService.ApplyEditsToEntities(report, submitted, 7, markConfirmedAsApproved: false, current);
        Check(report.CaseSummary == "Existing clinical summary" && report.CaseResults.Count == 0 &&
            report.ObservationResults.Count == 0 && OcrReviewService.BuildReviewerApprovalOutput(report, current, submitted, []) is null);

        foreach (var savedSummary in new[] { Summary(submitted).Value, string.Empty })
        {
            var draft = new OcrReviewService.ReviewerDraftSnapshot(1, 42, 7, "verified", "fields", current.OcrAttemptId,
                current.Version, DateTimeOffset.UtcNow, new() { ["reportType"] = "", ["case_summary"] = savedSummary },
                [new(finding.Key, finding.Title, finding.Confirmed)], [], "");
            Check(OcrReviewService.TryApplyReviewerDraft(current, 42, 7, current.Version, JsonSerializer.Serialize(draft, json)) &&
                Summary(current).Value == savedSummary && Summary(current).Hint == "僅供草稿覆核，來源證據不足" &&
                current.ImportantResults.Single() is { Title: "人工修正結果", Confirmed: true, ProjectionOnly: true });
        }

        var tooLong = Detail();
        Summary(tooLong).Value = string.Empty;
        OcrReviewService.ProjectAiCandidate(tooLong, candidate with { CaseSummary = new(original + new string('x', 2000), null) });
        Check(Summary(tooLong).Value.Length == 0 && tooLong.AggregateSummaryPending &&
            tooLong.AiSuggestions.Any(suggestion => suggestion.SourceNote.Contains("篇幅超過現有欄位限制")));

        var invalid = Detail();
        Summary(invalid).Value = string.Empty;
        OcrReviewService.ProjectAiCandidate(invalid, candidate with { CaseSummary = new(original + '\0', null) });
        Check(Summary(invalid).Value.Length == 0 && !invalid.AiSuggestions.Any(suggestion => suggestion.Label == "GPT 摘要／結論"));
        return Task.CompletedTask;

        static ReviewExtractedFieldDto Summary(CaseReviewDetailDto detail) =>
            detail.RequiredFields.Single(field => field.Key == "case_summary");
    }

    private static CaseReviewDetailDto Detail(Guid? attempt = null) => new()
    {
        CaseId = "42", MaskedMrn = "synthetic", PublicationVersion = "verified", FieldSourceVersion = "fields", OcrAttemptId = attempt ?? Guid.NewGuid(),
        Pages = [new(1, [])], RequiredFields = [new() { Key = "reportType", Label = "報告類型" },
            new() { Key = "case_summary", Label = "摘要", Value = "Original OCR conclusion" }]
    };

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (condition) return;
        Console.WriteLine($"Measurement assertion failed: {expression}");
        throw new InvalidOperationException(expression);
    }
}
