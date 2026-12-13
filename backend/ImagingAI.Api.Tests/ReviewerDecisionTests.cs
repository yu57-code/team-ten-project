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
