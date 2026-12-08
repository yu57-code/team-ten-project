using System.Text.Json;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;

internal static class ReviewerMeasurementProjectionTests
{
    internal static void Register(Action<string, Func<Task>> test)
    {
        test("Cardiac preview binds cells to real rows, deduplicates reliable AI evidence and isolates conflicts", Projection);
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

    private static CaseReviewDetailDto Detail() => new()
    {
        CaseId = "42", MaskedMrn = "synthetic", PublicationVersion = "verified", FieldSourceVersion = "fields", OcrAttemptId = Guid.NewGuid(),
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
