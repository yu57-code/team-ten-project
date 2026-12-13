using System.Text.Json;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using ImagingAI.Api.Controllers;

if (args.Length > 0 && args[0] == "--admin-user-write-live")
    return await AdminUserWriteLiveVerification.RunAsync(args[1..]);

// Dependency-free, isolated tests. No connection string, live PostgreSQL or production files.
var tests = new List<(string Name, Func<Task> Run)>();
void Test(string name, Func<Task> run) => tests.Add((name, run));
Test("Pending review timestamps ignore drafts and use the latest qualifying activity", () =>
{
    var uploaded = new DateTime(2026, 1, 1);
    var reports = new[]
    {
        new ClinicalReport { ReportId = 1, UploadedAt = uploaded },
        new ClinicalReport { ReportId = 2, UploadedAt = uploaded },
        new ClinicalReport { ReportId = 3, UploadedAt = uploaded },
        new ClinicalReport { ReportId = 4, UploadedAt = uploaded }
    }.AsQueryable();
    var reviews = new[]
    {
        new ReviewRecord { ReportId = 1, ReviewStatus = "DRAFT", ReviewedAt = uploaded.AddDays(10) },
        new ReviewRecord { ReportId = 1, ReviewStatus = "DRAFT_SAVED", ReviewedAt = uploaded.AddDays(11) },
        new ReviewRecord { ReportId = 2, ReviewStatus = "MRN_CORRECTION_SAVED", ReviewedAt = uploaded.AddDays(2) },
        new ReviewRecord { ReportId = 3, ReviewStatus = "RETURNED_TO_EXCEPTION", ReviewedAt = uploaded.AddDays(1) },
        new ReviewRecord { ReportId = 4, ReviewStatus = "APPROVED", ReviewedAt = uploaded.AddDays(-1) }
    }.AsQueryable();
    var logs = new[]
    {
        new ProcessingLog { ReportId = 2, Status = "PENDING_REVIEW", StartedAt = uploaded.AddDays(1) },
        new ProcessingLog { ReportId = 3, Status = "PENDING_REVIEW", StartedAt = uploaded.AddDays(2), FinishedAt = uploaded.AddDays(3) },
        new ProcessingLog { ReportId = 4, Status = "PENDING_REVIEW", StartedAt = uploaded.AddDays(1) },
        new ProcessingLog { ReportId = 4, Status = "DEID_PROCESSING", StartedAt = uploaded.AddDays(5) }
    }.AsQueryable();
    var effectiveTimes = OcrReviewService.WithPendingReviewTime(reports, reviews, logs)
        .Select(row => row.EffectiveAt).ToArray();
    if (!effectiveTimes.SequenceEqual(new[] { uploaded, uploaded.AddDays(2), uploaded.AddDays(3), uploaded.AddDays(1) }))
        throw new InvalidOperationException("Incorrect pending review timestamps.");

    using var context = new ImagingAiDbContext(new DbContextOptionsBuilder<ImagingAiDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=offline").Options);
    var query = OcrReviewService.WithPendingReviewTime(context.ClinicalReports, context.ReviewRecords, context.ProcessingLogs)
        .OrderByDescending(row => row.EffectiveAt).ThenByDescending(row => row.Report.ReportId)
        .Select(row => new { row.Report.ReportId, row.EffectiveAt });
    _ = query.ToQueryString();
    return Task.CompletedTask;
});
Test("Reviewer summary low confidence requires a measured value below the threshold", () =>
{
    if (!OcrReviewService.HasLowSummaryConfidence([null, 0.84, 0.85]) ||
        OcrReviewService.HasLowSummaryConfidence([null, double.NaN, -1, 0.85, 1, double.PositiveInfinity]))
        throw new InvalidOperationException("Incorrect reviewer summary confidence classification.");
    return Task.CompletedTask;
});
Test("Verified MATCH and formal MRN summary projection counts the same diagnosis items", async () =>
{
    var missing = new ReviewFieldDto("missing", null, []);
    var evidence = new ReviewFieldsDto(1, Guid.NewGuid(), DateTimeOffset.UnixEpoch,
        "synthetic", "UNVERIFIED", "MATCH", new(missing, missing, missing, missing, missing));
    var service = new OcrReviewService(null!, null!, new TestEnvironment(Path.GetTempPath()), null!);
    static byte[] Manifest(params (string Text, double? Confidence)[] rows) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            blocks = rows.Select((row, index) => new
            {
                page = 1, text = row.Text, confidence = row.Confidence, bbox = new[] { 0, index * 40 }
            })
        });
    foreach (var branch in new[] { evidence, evidence with { MrnValidation = "FORMALLY_REVALIDATED" } })
    {
        var results = await service.ProjectVerifiedSummaryAsync(branch,
            Manifest(("Diagnosis", 0.9), ("One", 0.9), ("Two", 0.84), ("Three", null), ("Four", 0.85)), default);
        var boundary = await service.ProjectVerifiedSummaryAsync(branch,
            Manifest(("Diagnosis", 0.9), ("One", 0.85), ("Two", null)), default);
        var empty = await service.ProjectVerifiedSummaryAsync(branch, Manifest(("Header", 0.9)), default);
        var inline = await service.ProjectVerifiedSummaryAsync(branch,
            Manifest(("Holter Summary：Finding A", 0.849), ("Finding B", null),
                ("Technique: details", 0.1), ("Unrelated body", 0.1)), default);
        var noHeading = await service.ProjectVerifiedSummaryAsync(branch,
            Manifest(("Symptom: example", 0.9), ("Unrelated body", 0.1)), default);
        var unknown = await service.ProjectVerifiedSummaryAsync(branch, "{}"u8.ToArray(), default);
        if (results != (4, true) || boundary != (2, false) || empty != (0, false) ||
            inline != (2, true) || noHeading != (0, false) || unknown is not null)
            throw new InvalidOperationException("Incorrect diagnosis count or confidence projection.");
    }
    if (OcrReviewService.ReadVerifiedStudyDate([(2, 10, 15, "Exam Date：2026.1.3", 0.849)]) != ("2026-01-03", 0.849) ||
        OcrReviewService.ReadVerifiedStudyDate([
            (1, 10, 10, "執行日期：", 0.9), (2, 80, 10, "20260103", 0.9)]).Date is not null)
        throw new InvalidOperationException("Extended study date labels must retain date confidence and page boundaries.");
});
Test("Reviewer projects a unique study number from verified OCR blocks", async () =>
{
    var service = new OcrReviewService(null!, null!, new TestEnvironment(Path.GetTempPath()), null!);

    var sameRow = await Project((1, 10, 40, "Study Number"), (1, 100, 45, "EX-0007/A_1.2"),
        (1, 10, 80, "MRN: 12345"), (1, 10, 120, "Patient ID: 36429"),
        (1, 10, 160, "Study Date: 2026-01-05"));
    if (sameRow is not { StudyNumber: "EX-0007/A_1.2", StudyNumberPage: 1, StudyNumberConf: .93, Specialty: null })
        throw new InvalidOperationException("The same-row study number lost its value or source.");

    var repeated = await Project((1, 10, 40, "Accession No.: 000701"), (2, 10, 40, "study NUMBER：000701"),
        (2, 10, 80, "Department: Cardiology"));
    if (repeated is not { StudyNumber: "000701", Specialty: "Cardiology" })
        throw new InvalidOperationException("Repeated identifiers or explicitly labeled specialty were not projected.");

    foreach (var blocks in new (int, int, int, string)[][]
    {
        [(1, 10, 40, "檢查單號：EX-0007"), (2, 10, 40, "Study Number: EX-0008")],
        [(1, 10, 40, "Study Number"), (1, 110, 45, "MRN:36429")],
        [(1, 10, 40, "Study Number"), (1, 110, 45, "Patient ID"), (1, 200, 45, "36429")],
        [(1, 10, 40, "Study Number"), (1, 110, 45, "Study Date"), (1, 200, 45, "2026-01-05")],
        [(1, 10, 40, "Study Number: 2026-01-05")],
        [(1, 10, 40, "Study Number: [ID]")],
        [(1, 10, 40, "Study Number"), (1, 110, 80, "EX-0007")],
        [(1, 10, 40, "Study Number"), (1, 110, 45, "EX-0007"), (1, 110, 45, "EX-0008")],
        [(1, 10, 40, "MRN: 12345"), (1, 10, 80, "Patient ID: 36429"), (1, 10, 120, "Study Date: 2026-01-05")]
    })
    {
        if (await Project(blocks) is not { StudyNumber: null, StudyNumberConf: null, StudyNumberPage: null })
            throw new InvalidOperationException("An ambiguous or unrelated value was projected as a study number.");
    }

    Task<OcrReviewService.DeidDiskPayload?> Project(params (int Page, int X, int Y, string Text)[] blocks) =>
        service.TryLoadDeidPayloadFromDiskAsync(1, default, JsonSerializer.SerializeToUtf8Bytes(new
        {
            blocks = blocks.Select(b => new { page = b.Page, text = b.Text, confidence = .93, bbox = new[] { b.X, b.Y } })
        }));
});
Test("Reviewer required fields keep the same layout and accept both draft and approval edits", () =>
{
    const long reportId = 42;
    const long reviewerId = 23;
    var attemptId = Guid.NewGuid();
    var missing = new ReviewFieldDto("missing", null, []);
    var candidate = new ReviewFieldCandidateDto("心臟超音波報告", "PADDLEOCR", 2, "p002_b1", [1, 2, 30, 40], .93, "UNVERIFIED");
    var formal = new ReviewCandidateFieldsDto(missing, missing, new("available", "F", []),
        new("available", "2026-01-04", []), new("available", candidate.Value, [candidate]));
    var normal = new ReviewCandidateFieldsDto(missing, missing, missing, missing, missing);
    var payload = new OcrReviewService.DeidDiskPayload(
        Pages: [], MaskedCount: null, OcrQuality: null, ReportHeaderTitle: null, ReportHeaderConfidence: null,
        ReportHeaderPage: null, StudyNumber: "[ID]", StudyNumberConf: .97, StudyNumberPage: 1,
        StudyDate: "2026-01-03", StudyDateConf: .92, StudyDatePage: 2,
        Specialty: "心臟科", SpecialtyConf: .9, SpecialtyPage: 2, ClinicalSummary: null,
        ClinicalSummaryConf: null, DiagnosisItems: [], FallbackMrn: null);
    string[] keys = ["study_number", "studyDate", "reportType", "specialty", "case_summary"];
    string[] labels = ["檢查單號", "檢查日期", "報告類型", "科別", "檢查摘要／結論"];

    foreach (var evidence in new[] { normal, formal })
    {
        var current = CreateDetail(evidence);
        if (!current.RequiredFields.Select(field => field.Key).SequenceEqual(keys) ||
            !current.RequiredFields.Select(field => field.Label).SequenceEqual(labels) ||
            current.RequiredFields[0] is not { Value: "", Confidence: null } ||
            current.RequiredFields[1].Value != "2026-01-03" ||
            current.RequiredFields[2].Value != (evidence == formal ? candidate.Value : "") ||
            current.RequiredFields[3].Value != "心臟科" ||
            current.RequiredFields[4] is not { Value: "", Hint: "請依授權單據補填" })
            throw new InvalidOperationException("Incorrect required field layout or verified prefills.");
        if (!OcrReviewService.CanApplyReviewerEdits(current, CreateDetail(evidence)))
            throw new InvalidOperationException("Empty fields must be accepted.");

        var required = CreateDetail(evidence);
        required.RequiredFields[3].Value = string.Empty;
        foreach (var blank in new[] { string.Empty, "   ", "\t\r\n\u3000" })
        {
            required.RequiredFields[0].Value = blank;
            if (OcrReviewService.HasReviewerStudyNumber(required.RequiredFields))
                throw new InvalidOperationException("A blank study number passed the submission requirement.");
        }
        required.RequiredFields[0].Value = "EX-0007";
        if (!OcrReviewService.HasReviewerStudyNumber(required.RequiredFields) ||
            !OcrReviewService.CanApplyReviewerEdits(current, required))
            throw new InvalidOperationException("A blank specialty prevented an otherwise valid submission.");

        var submitted = CreateDetail(evidence);
        string[] edited = ["EXAM-42", "2026-01-05", "胸部 X 光檢查報告", "放射科", "第一行\n第二行"];
        foreach (var (field, value) in submitted.RequiredFields.Zip(edited))
            field.Value = value;
        if (!OcrReviewService.CanApplyReviewerEdits(current, submitted))
            throw new InvalidOperationException("Expected the five edits to be authorized.");

        foreach (var markConfirmedAsApproved in new[] { false, true })
        {
            var report = new ClinicalReport();
            OcrReviewService.ApplyEditsToEntities(report, submitted, reviewerId, markConfirmedAsApproved, current);
            if (report.StudyNumber != edited[0] || report.StudyDate != new DateOnly(2026, 1, 5) ||
                report.ReportType != edited[2] || report.PhysicianSpecialty != edited[3] || report.CaseSummary != edited[4])
                throw new InvalidOperationException("Reviewer edits were not applied to the record.");
        }

        var snapshot = new OcrReviewService.ReviewerDraftSnapshot(1, reportId, reviewerId, "publication", "fields",
            attemptId, 2, DateTimeOffset.UtcNow, submitted.RequiredFields.ToDictionary(field => field.Key, field => field.Value),
            [], [], string.Empty);
        var reloaded = CreateDetail(evidence);
        if (!LoadDraft(reloaded, snapshot) || !reloaded.RequiredFields.Select(field => field.Value).SequenceEqual(edited))
            throw new InvalidOperationException("The five fields did not survive the draft round trip.");

        foreach (var draftValue in new[] { string.Empty, "MANUAL-0001" })
        {
            var fields = new Dictionary<string, string>(snapshot.Fields) { ["study_number"] = draftValue };
            var withPrefill = CreateDetail(evidence);
            withPrefill.RequiredFields[0].Value = "EX-0007";
            if (!LoadDraft(withPrefill, snapshot with { Fields = fields }) || withPrefill.RequiredFields[0].Value != draftValue)
                throw new InvalidOperationException("A newly projected identifier replaced the reviewer's draft value.");
        }

        var previous = snapshot with
        {
            Fields = evidence == formal
                ? new() { ["gender"] = "F", ["reportDate"] = "2026-01-04", ["reportType"] = edited[2] }
                : snapshot.Fields.Where(field => field.Key != "study_number").ToDictionary()
        };
        var legacy = CreateDetail(evidence);
        if (!LoadDraft(legacy, previous) || legacy.RequiredFields[0].Value != "" ||
            legacy.RequiredFields[2].Value != edited[2] ||
            legacy.RequiredFields[1].Value != (evidence == formal ? "2026-01-03" : edited[1]))
            throw new InvalidOperationException("An earlier draft lost edits or changed the meaning of a date.");

        submitted.RequiredFields[0].Value = new string('9', 81);
        if (OcrReviewService.CanApplyReviewerEdits(current, submitted))
            throw new InvalidOperationException("The study number exceeded its database length.");
    }

    var unmasked = payload with { StudyNumber = "EXAM-7" };
    var maskedType = formal with { ReportType = new("available", "[ID]", [candidate with { Value = "[ID]" }]) };
    var projected = OcrReviewService.BuildReviewerRequiredFields(unmasked, maskedType, []);
    if (projected[0].Value != "EXAM-7" || projected[2].Value != "" || projected[2].Sources.Count != 0)
        throw new InvalidOperationException("Verified unmasked values and masked values were not distinguished.");
    return Task.CompletedTask;

    CaseReviewDetailDto CreateDetail(ReviewCandidateFieldsDto evidence) => new()
    {
        CaseId = "42", MaskedMrn = "未綁定病歷號", Status = ReviewCaseStatus.PendingReview,
        PublicationVersion = "publication", FieldSourceVersion = "fields", OcrAttemptId = attemptId, Version = 2,
        ReportType = "自動辨識",
        RequiredFields = OcrReviewService.BuildReviewerRequiredFields(payload, evidence, ["胸部 X 光檢查報告"])
    };

    bool LoadDraft(CaseReviewDetailDto detail, OcrReviewService.ReviewerDraftSnapshot draft) =>
        OcrReviewService.TryApplyReviewerDraft(detail, reportId, reviewerId, 2,
            JsonSerializer.Serialize(draft, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
});
ReviewerObservationTests.Register(Test);
ReviewerMeasurementProjectionTests.Register(Test);
ReviewerDecisionTests.Register(Test, args);
ReviewerSubmissionTests.Register(Test);
OpenAiResponsesTests.Register(Test);
DevAiParseTests.Register(Test);
AutoAiFlowTests.Register(Test);
AuthServiceTests.Register(Test);
AuthVersionTests.Register(Test);
AuthRoleSelectionTests.Register(Test);
DevAuthTests.Register(Test);
ImagingAI.Api.Tests.EmailOtpTests.Register(Test);
Test("OtpHttp_loopback_https_routes_cookies_csrf_and_business_gate", OtpHttpTests.Run);
GmailSmtpTests.Register(Test);
Test("Phase52_admin_policy_csrf_endpoint_boundary", Phase52AdminSecurityTests.Run);
AdminUserContractTests.Register(Test);
AdminUserReadProjectionTests.Register(Test);
AdminUserReadEndpointTests.Register(Test);
Test("Dashboard retains unresolvable MRN cases and distinguishes pending view from MRN actions", () =>
{
    var cases = new[]
    {
        new ClinicalReport { ReportId = 1, ProcessingStatus = "MRN_REVIEW_REQUIRED",
            ExceptionQueues = [new() { ExceptionCategory = "MRN_MISMATCH", Status = "UNRESOLVABLE" }] },
        new ClinicalReport { ReportId = 2, ProcessingStatus = "MRN_REVIEW_REQUIRED",
            ExceptionQueues = [new() { ExceptionCategory = "MRN_MISMATCH", Status = "UNRESOLVABLE" },
                new() { ExceptionCategory = "OCR_FAILED", Status = "OPEN" }] },
        new ClinicalReport { ReportId = 3, ProcessingStatus = "MRN_REVIEW_REQUIRED",
            ExceptionQueues = [new() { ExceptionCategory = "MRN_MISMATCH", Status = "UNRESOLVABLE" },
                new() { ExceptionId = 9, ExceptionCategory = "MRN_MISMATCH", Status = "FIXED_PENDING_REVALIDATION" }] }
    }.AsQueryable();
    var rows = DashboardService.BuildReviewerCases(cases, null, "Exception", null, null)
        .OrderBy(row => row.ReportId).ToArray();
    if (rows.Length != 3 || rows[0] is not { HasUnresolvableMrn: true, HasPendingException: false } ||
        rows[1] is not { HasPendingException: true, ActionableMrnId: null } ||
        rows[2] is not { HasPendingException: true, ActionableMrnId: 9 } ||
        rows[0] != DashboardService.BuildReviewerCases(cases, null, null, null, 1).Single())
        throw new InvalidOperationException("Unexpected dashboard exception projection.");
    return Task.CompletedTask;
});
ReviewerStructuredOutputTests.Register(Test);
ReviewerActivityTests.Register(Test);
AdminUserWriteTests.Register(Test);
AdminUserStepUpTests.Register(Test);
void Check(bool value) { if (!value) throw new Exception("Assertion failed (sensitive details suppressed)"); }
async Task Reject(int status, Func<Task> run)
{
    try { await run(); } catch (MrnCorrectionException error) when (error.StatusCode == status) { return; }
    throw new Exception("Expected rejection was not observed");
}

foreach (var reason in Enum.GetValues<MrnCorrectionReason>())
    Test($"Save_{reason}", async () =>
    {
        await using var f = new Fixture();
        var request = f.Request with { Reason = reason,
            ConfirmedMrn = reason == MrnCorrectionReason.OCR_RECOGNITION_ERROR ? "SYNTH-0001" : "SYNTH-0002" };
        var result = await f.Save(request);
        Check(result.Success && result.CorrectionVersion == 1 && !result.ResumeQueued && !result.CloudUploadAllowed);
        Check(result.ValidationStatus == "NOT_RUN" && result.ProcessingStatus == "MRN_REVIEW_REQUIRED");
        Check(result.SourceConfirmationRequired == (reason == MrnCorrectionReason.DOCUMENT_CASE_MISMATCH));
        Check(f.Repository.Status == "FIXED_PENDING_REVALIDATION" && f.Repository.Rows.Count == 1);
        var metadata = f.Repository.Rows.Single();
        var ciphertext = await File.ReadAllTextAsync(f.File(metadata));
        Check(!ciphertext.Contains(request.ConfirmedMrn) && !ciphertext.Contains(request.Note));
        var saved = await f.Store.ReadAsync(metadata, default);
        Check(saved.Request.ConfirmedMrn == request.ConfirmedMrn && saved.Request.Note == request.Note);
        var json = JsonSerializer.Serialize(metadata, MrnCorrectionJson.Options);
        Check(!json.Contains(request.ConfirmedMrn) && !json.Contains(request.Note));
    });
Test("Retry_is_idempotent", async () =>
{
    await using var f = new Fixture(); var request = f.Request;
    var first = await f.Save(request); var second = await f.Save(request);
    Check(first == second && f.Repository.Rows.Count == 1 && f.Repository.CommitCount == 1);
    Check(Directory.GetFiles(f.Root, "*.protected", SearchOption.AllDirectories).Length == 1);
});
Test("Retry_different_content_conflicts", async () =>
{
    await using var f = new Fixture(); var request = f.Request; await f.Save(request);
    await Reject(409, () => f.Save(request with { Note = "different fictional reason" }));
    Check(f.Repository.Rows.Count == 1);
});
Test("Stale_version_conflicts", async () =>
{
    await using var f = new Fixture(); await f.Save(f.Request);
    await Reject(409, () => f.Save(f.Request)); Check(f.Repository.Rows.Count == 1);
});
Test("Next_version_appends_without_overwrite", async () =>
{
    await using var f = new Fixture(); await f.Save(f.Request);
    var original = await File.ReadAllBytesAsync(f.File(f.Repository.Rows[0]));
    var result = await f.Save(f.Request with { ExpectedCorrectionVersion = 1 });
    Check(result.CorrectionVersion == 2 && f.Repository.Rows.Count == 2);
    Check(original.SequenceEqual(await File.ReadAllBytesAsync(f.File(f.Repository.Rows[0]))));
});
foreach (var field in new[] { "pdf", "candidate", "attempt", "reference" })
    Test($"Source_conflict_{field}", async () =>
    {
        await using var f = new Fixture(); var request = f.Request;
        request = field switch {
            "pdf" => request with { OriginalSha256 = new string('C',64) },
            "candidate" => request with { CandidateSha256 = new string('C',64) },
            "attempt" => request with { OcrAttemptId = Guid.NewGuid() },
            _ => request with { EvidenceReferences = [new(2,"missing")] }
        };
        await Reject(409, () => f.Save(request)); Check(f.Repository.CommitCount == 0);
    });
Test("No_authorization_does_not_open_transaction", async () =>
{
    await using var f = new Fixture(); f.Access.Allowed = false;
    await Reject(404, () => f.Save(f.Request)); Check(f.Repository.BeginCount == 0);
});
Test("Unallowed_or_missing_case_is_hidden", async () =>
{
    await using var f = new Fixture(); f.Repository.NotFound = true;
    await Reject(404, () => f.Save(f.Request)); Check(f.Repository.CommitCount == 0);
});
Test("Resolved_exception_cannot_be_changed", async () =>
{
    await using var f = new Fixture(); f.Repository.Status = "RESOLVED";
    await Reject(409, () => f.Save(f.Request));
});
Test("Wrong_report_stage_cannot_be_changed", async () =>
{
    await using var f = new Fixture(); f.Repository.ProcessingStatus = "PENDING_REVIEW";
    await Reject(409, () => f.Save(f.Request));
});
Test("Invalid_MRN_is_rejected", async () =>
{
    await using var f = new Fixture();
    foreach (var invalid in new[] { "invalid value", "#001", "AB#001", new string('A', 51) })
        await Reject(400, () => f.Save(f.Request with { ConfirmedMrn = invalid }));
});
Test("Correction_trims_MRN_before_evidence_comparison", async () =>
{
    await using var f = new Fixture();
    var result = await f.Save(f.Request with { ConfirmedMrn = $"  {f.Request.ConfirmedMrn}\t" });
    Check(result.Success);
});
Test("Reason_must_match_source", async () =>
{
    await using var f = new Fixture();
    await Reject(400, () => f.Save(f.Request with { ConfirmedMrn = "SYNTH-9999" }));
});
Test("Unknown_reason_is_rejected", async () =>
{
    await using var f = new Fixture();
    await Reject(400, () => f.Save(f.Request with { Reason = (MrnCorrectionReason)99 }));
});
Test("Empty_request_id_is_rejected", async () =>
{
    await using var f = new Fixture(); await Reject(400, () => f.Save(f.Request with { RequestId = Guid.Empty }));
});
Test("Transaction_failure_does_not_publish_or_mark_fixed", async () =>
{
    await using var f = new Fixture(); f.Repository.FailCommit = true; var request = f.Request;
    try { await f.Save(request); throw new Exception("Failure not injected"); } catch (IOException) { }
    Check(f.Repository.Rows.Count == 0 && f.Repository.Status == "OPEN" && f.Repository.DisposedCount == 1);
    Check(Directory.GetFiles(f.Root, "*.protected", SearchOption.AllDirectories).Length == 1);
    f.Repository.FailCommit = false; await f.Save(request);
    Check(f.Repository.Rows.Count == 1 && f.Repository.CommitCount == 1);
    Check(Directory.GetFiles(f.Root, "*.protected", SearchOption.AllDirectories).Length == 2);
});
Test("Source_change_after_file_write_does_not_commit", async () =>
{
    await using var f = new Fixture(); f.Repository.FailRecheck = true;
    await Reject(409, () => f.Save(f.Request)); Check(f.Repository.Rows.Count == 0);
});
Test("Concurrent_different_requests_get_one_conflict", async () =>
{
    await using var f = new Fixture();
    async Task<int> Save(MrnCorrectionRequest request) {try{await f.Save(request);return 200;}catch(MrnCorrectionException e){return e.StatusCode;}}
    var results = await Task.WhenAll(Save(f.Request), Save(f.Request));
    Check(results.Order().SequenceEqual(new[]{200,409}) && f.Repository.Rows.Count == 1);
});
Test("Concurrent_same_request_commits_once", async () =>
{
    await using var f = new Fixture(); var request=f.Request;
    var results=await Task.WhenAll(f.Save(request),f.Save(request));
    Check(results[0]==results[1] && f.Repository.CommitCount==1);
});
Test("Ciphertext_tampering_is_rejected", async () =>
{
    await using var f = new Fixture(); var request = f.Request; await f.Save(request);
    await File.AppendAllTextAsync(f.File(f.Repository.Rows[0]), "tamper");
    try {await f.Save(request); throw new Exception("Tampering accepted");} catch(InvalidDataException) { }
});
Test("Protected_reference_path_traversal_is_rejected", async () =>
{
    await using var f = new Fixture(); await f.Save(f.Request);
    try {await f.Store.ReadAsync(f.Repository.Rows[0] with {ProtectedReference="../outside"},default);throw new Exception("Traversal accepted");}
    catch(InvalidDataException) { }
});
Test("Corrupted_previous_version_cannot_be_bypassed_by_new_request", async () =>
{
    await using var f=new Fixture();await f.Save(f.Request);
    await File.AppendAllTextAsync(f.File(f.Repository.Rows[0]),"tamper");
    try{await f.Save(f.Request with {ExpectedCorrectionVersion=1});throw new Exception("Corrupt history accepted");}
    catch(InvalidDataException) { }
    Check(f.Repository.Rows.Count==1);
});
Test("MRN_leading_zeros_and_separators_are_preserved", async () =>
{
    await using var f = new Fixture(); var mrn="00Ab-01/2.3_4";
    f.Repository.Evidence=f.Repository.Evidence with {UploadedMrn=mrn};
    await f.Save(f.Request with {Reason=MrnCorrectionReason.OCR_RECOGNITION_ERROR,ConfirmedMrn=mrn});
    Check((await f.Store.ReadAsync(f.Repository.Rows[0],default)).Request.ConfirmedMrn==mrn);
});
Test("Production_disabled_or_wrong_credential_is_denied", () =>
{
    using var db=new ImagingAiDbContext(new DbContextOptionsBuilder<ImagingAiDbContext>().Options);
    var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
        ["MrnReview:Enabled"]="true",["MrnReview:TestCredential"]=new string('X',64)}).Build();
    var env=new TestEnvironment(Path.GetTempPath()){EnvironmentName="Production"};
    var gate=new MrnEvidenceService(db,config,env,new EphemeralDataProtectionProvider());
    Check(!gate.IsAuthorized(new string('X',64))); env.EnvironmentName="Development";
    Check(gate.IsAuthorized(new string('X',64)) && !gate.IsAuthorized(new string('Y',64)));
    config["MrnReview:Enabled"]="false"; Check(!gate.IsAuthorized(new string('X',64)));
    config["MrnReview:Enabled"]="true";config["MrnReview:TestCredential"]="short"; Check(!gate.IsAuthorized("short"));
    return Task.CompletedTask;
});
Test("All_exception_statuses_map_explicitly", () =>
{
    foreach(var pair in new[]{("OPEN",ExceptionStatus.Pending),("FIXED_PENDING_REVALIDATION",ExceptionStatus.FixedPendingRevalidation),
        ("IN_PROGRESS",ExceptionStatus.InProgress),("RESOLVED",ExceptionStatus.Resolved),("UNRESOLVABLE",ExceptionStatus.Unresolvable)})
        Check(ExceptionService.Map(new ImagingAI.Api.Models.Database.ExceptionQueue {
            ExceptionId=1,ReportId=1,ExceptionCategory="MRN_MISMATCH",Status=pair.Item1}).Status==pair.Item2);
    return Task.CompletedTask;
});
Test("Reviewer_return_code_is_preserved_and_unknown_codes_remain_filtered", () =>
{
    Check(ExceptionService.ReviewerCode("REVIEW_RETURNED") == "REVIEW_RETURNED");
    Check(ExceptionService.ReviewerCode("private-code") == "UNKNOWN");
    Check(ExceptionService.ReviewerCode("MRN_MISMATCH") == "MRN_MISMATCH");
    Check(ExceptionService.SafeDescription("REVIEW_RETURNED") != ExceptionService.SafeDescription("UNKNOWN"));
    Check(ExceptionService.MapCategory("REVIEW_RETURNED") == ExceptionCategory.PreParse);
    return Task.CompletedTask;
});
Test("Reviewer_return_reason_is_only_projected_for_return_detail", () =>
{
    const string reason = "<b>synthetic & plain text</b>\nsecond line";
    var fallback = ExceptionService.SafeDescription("REVIEW_RETURNED");
    Check(ExceptionService.ReviewerDescription("REVIEW_RETURNED", true, reason) == reason);
    Check(ExceptionService.ReviewerDescription("REVIEW_RETURNED", false, reason) == fallback);
    Check(ExceptionService.ReviewerDescription("REVIEW_RETURNED", true, " \t") == fallback);
    Check(ExceptionService.ReviewerDescription("MRN_MISMATCH", true, reason) ==
          ExceptionService.SafeDescription("MRN_MISMATCH"));
    return Task.CompletedTask;
});
Test("Reviewer_closure_accepts_only_safe_blocked_states", () =>
{
    Check(ExceptionService.CanClose("OPEN", "EXCEPTION"));
    Check(ExceptionService.CanClose("FIXED_PENDING_REVALIDATION", "MRN_REVIEW_REQUIRED"));
    Check(!ExceptionService.CanClose("UNRESOLVABLE", "MRN_REVIEW_REQUIRED"));
    Check(!ExceptionService.CanClose("RESOLVED", "MRN_REVIEW_REQUIRED"));
    Check(!ExceptionService.CanClose("OPEN", "MRN_REVALIDATED"));
    Check(!ExceptionService.CanClose("OPEN", "MRN_DEID_PROCESSING"));
    Check(!ExceptionService.CanClose("OPEN", "PENDING_REVIEW"));
    return Task.CompletedTask;
});
Test("Controller_resolve_requires_formal_session_and_legacy_service_still_guards_access", async () =>
{
    await using var f=new Fixture();f.Access.Allowed=false;
    using var db=new ImagingAiDbContext(new DbContextOptionsBuilder<ImagingAiDbContext>().Options);
    var controller=new ExceptionsController(new ExceptionService(db),NullLogger<ExceptionsController>.Instance)
        {ControllerContext=new ControllerContext {HttpContext=new DefaultHttpContext()}};
    var service=new MrnCorrectionService(f.Access,f.Repository,f.Store);
    var result=await controller.Resolve("91",f.Request,service,default);
    Check(result is ChallengeResult && f.Repository.BeginCount==0);
    try { await service.SaveAsync(91,f.Request,"test-only",default); throw new Exception("Legacy access was accepted"); }
    catch (MrnCorrectionException error) when (error.StatusCode == 404) { }
    Check(f.Repository.BeginCount==0);
});
Test("Store_failure_does_not_publish_database_changes", async () =>
{
    await using var f=new Fixture();
    var service=new MrnCorrectionService(f.Access,f.Repository,new FailingStore());
    try{await service.SaveAsync(91,f.Request,"test-only",default);throw new Exception("Failure not injected");}
    catch(IOException) { }
    Check(f.Repository.Rows.Count==0 && f.Repository.CommitCount==0 && f.Repository.Status=="OPEN");
});
Test("Missing_reason_is_not_silently_defaulted", () =>
{
    try {JsonSerializer.Deserialize<MrnCorrectionRequest>("{}",MrnCorrectionJson.Options);throw new Exception("Missing reason accepted");}
    catch(JsonException) { }
    return Task.CompletedTask;
});

Test("Expected_pii_preserves_distinct_sources_and_original_references", () =>
{
    var attempt = Guid.NewGuid();
    var build = typeof(PdfOcrWorker).GetMethod("BuildExpectedPii",
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
    foreach (var (status, uploaded, confirmed, reason) in new[]
    {
        ("MATCH", (string?)null, (string?)null, MrnCorrectionReason.UPLOAD_MRN_INPUT_ERROR),
        ("MRN_MISMATCH", "OLD007", "0007", MrnCorrectionReason.UPLOAD_MRN_INPUT_ERROR),
        ("MRN_MISMATCH", "FIX007", "FIX007", MrnCorrectionReason.OCR_RECOGNITION_ERROR),
    })
    {
        object Field(string value, string block) => new { candidates = new[] {
            new { value, page = 1, block_id = block, bbox = new[] { 1, 2, 30, 40 },
                  confidence = 0.9, review_status = "UNVERIFIED" }
        }};
        var extraction = JsonSerializer.SerializeToElement(new
        {
            ocr_attempt_id = attempt.ToString("N"), mrn_validation = status,
            fields = new { mrn = Field("0007", "block_0001"), patient_name = Field("Synthetic Person", "block_0002") }
        });
        var request = confirmed is null ? null : new MrnCorrectionRequest(Guid.NewGuid(), 1, attempt, "", "",
            reason, confirmed, [new(1, "block_0001")], "synthetic note excluded");
        var correction = request is null ? null : new ProtectedMrnCorrection(1, 2, 3, 4, DateTimeOffset.UtcNow, request);
        var result = JsonSerializer.SerializeToElement(build.Invoke(null, [extraction, uploaded, correction]));
        Check(result.GetProperty("schema_version").GetString() == "expected_pii/v1");
        Check(result.GetProperty("ocr_attempt_id").GetString() == attempt.ToString("N"));
        var evidence = result.GetProperty("evidence").EnumerateArray().ToDictionary(e => e.GetProperty("source").GetString()!);
        Check(evidence["UPLOAD_MRN"].GetProperty("value").GetString() == (uploaded ?? "0007"));
        Check(evidence["OCR_MRN_CANDIDATE"].GetProperty("review_status").GetString() == "UNVERIFIED");
        Check(evidence["OCR_PATIENT_NAME_CANDIDATE"].GetProperty("bbox").GetArrayLength() == 4);
        Check(result.GetProperty("known_values").EnumerateArray().Count(e => e.GetProperty("value").GetString() == "0007") == 1);
        if (request is not null)
        {
            var human = evidence["MANUAL_CONFIRMED_MRN"];
            Check(human.GetProperty("references")[0].GetProperty("block_id").GetString() == "block_0001");
            Check(human.GetProperty("correction_request_id").GetGuid() == request.RequestId);
            Check(!human.TryGetProperty("bbox", out _) && !human.TryGetProperty("note", out _));
        }
    }
    return Task.CompletedTask;
});

Test("Expected_pii_temporary_file_is_removed_on_success_failure_and_cancellation", async () =>
{
    var run = typeof(PdfOcrWorker).GetMethod("WithExpectedPiiAsync",
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
    var directory = Directory.CreateTempSubdirectory("expected-pii-fixture-");
    try
    {
        foreach (var outcome in new[] { 0, 2, -1 })
        {
            Task<int> Execute(string path)
            {
                Check(File.Exists(path));
                return outcome < 0 ? Task.FromCanceled<int>(new CancellationToken(true)) : Task.FromResult(outcome);
            }
            var task = (Task<int>)run.Invoke(null, [directory.FullName, new { known_values = Array.Empty<object>() },
                (Func<string, Task<int>>)Execute, (Action)(() => Check(false)), CancellationToken.None])!;
            if (outcome < 0)
            {
                try { await task; Check(false); } catch (OperationCanceledException) { }
            }
            else Check(await task == outcome);
            Check(!File.Exists(Path.Combine(directory.FullName, "expected_pii.json")));
        }
    }
    finally { directory.Delete(); }
});

if (args.Contains("--isolated-postgres", StringComparer.Ordinal))
{
    const string fixture = "Host=127.0.0.1;Port=55484;Database=postgres;Username=isolated_mrn;Pooling=false;Timeout=5";

    Test("postgres_legacy_oid_cast_returns_42846", async () =>
    {
        await using var connection = new Npgsql.NpgsqlConnection(fixture);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT classid::numeric FROM pg_locks", connection);
        try { await command.ExecuteScalarAsync(); }
        catch (Npgsql.PostgresException error) when (error.SqlState == "42846") { return; }
        throw new Exception("Expected oid conversion error");
    });

    foreach (var key in new[] { long.MinValue, -1L, 1L, long.MaxValue })
    {
        Test($"postgres_lock_round_trip_{key}", async () =>
        {
            await using var first = new Npgsql.NpgsqlConnection(fixture);
            await using var second = new Npgsql.NpgsqlConnection(fixture);
            await first.OpenAsync();
            await second.OpenAsync();
            async Task<bool> Advisory(Npgsql.NpgsqlConnection connection, string sql)
            {
                await using var command = new Npgsql.NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("key", key);
                return await command.ExecuteScalarAsync() is true;
            }
            Check(await Advisory(first, "SELECT pg_try_advisory_lock(@key)"));
            Check(!await Advisory(second, "SELECT pg_try_advisory_lock(@key)"));
            await using (var transaction = await first.BeginTransactionAsync())
            {
                await PdfOcrWorker.CheckResumeLeaseAsync(first, key, null, default);
                await transaction.CommitAsync();
            }
            for (var i = 0; i < 3; i++)
                await PdfOcrWorker.CheckResumeLeaseAsync(first, key, null, default);
            Check(await Advisory(first, "SELECT pg_advisory_unlock(@key)"));
            await ExpectLeaseFailure(first, key, "LockMissing");
            Check(await Advisory(second, "SELECT pg_try_advisory_lock(@key)"));
            await second.CloseAsync();
            await ExpectLeaseFailure(second, key, "ConnectionError");
            Check(await Advisory(first, "SELECT pg_try_advisory_lock(@key)"));
        });
    }

    Test("postgres_lease_sql_error_reports_sqlstate", async () =>
    {
        await using var connection = new Npgsql.NpgsqlConnection(fixture);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT 1/0", connection, transaction);
        try { await command.ExecuteScalarAsync(); }
        catch (Npgsql.PostgresException error) when (error.SqlState == "22012") { }
        await ExpectLeaseFailure(connection, 1, "SqlError", "25P02");
        await transaction.RollbackAsync();
    });

    static async Task ExpectLeaseFailure(Npgsql.NpgsqlConnection connection, long key, string kind, string? state = null)
    {
        var runId = Guid.NewGuid();
        try { await PdfOcrWorker.CheckResumeLeaseAsync(connection, key, runId, default); }
        catch (MrnResumeLeaseLostException error) when (error.Kind == kind && error.RunId == runId && error.SqlState == state)
        { return; }
        throw new Exception("Expected classified lease failure");
    }
}

var failures=0;
foreach(var test in tests)
{
    try {await test.Run();Console.WriteLine($"PASS {test.Name}");}
    catch(Exception error){failures++;Console.WriteLine($"FAIL {test.Name} ({error.GetType().Name})");}
}
var workflowTests = await MrnWorkflowIsolationTests.RunAsync();
failures += workflowTests.Failed;
var totalTests = tests.Count + workflowTests.Total;
Console.WriteLine($"Tests={totalTests} Passed={totalTests-failures} Failed={failures}; LiveDatabaseWrites=0");
return failures==0?0:1;

sealed class Fixture : IAsyncDisposable
{
    public string Root {get;}=Path.Combine(Path.GetTempPath(),"ImagingAI-MrnCorrectionTests",Guid.NewGuid().ToString("N"));
    public Access Access {get;}=new();
    public FakeRepository Repository {get;}=new();
    public ProtectedMrnCorrectionStore Store {get;}
    private readonly MrnCorrectionService service;
    public Fixture(){Directory.CreateDirectory(Root);Store=new(new TestEnvironment(Root),new EphemeralDataProtectionProvider());service=new(Access,Repository,Store);}
    public MrnCorrectionRequest Request=>new(Guid.NewGuid(),0,Repository.Evidence.OcrAttemptId,
        Repository.Evidence.OriginalSha256,Repository.Evidence.CandidateSha256,
        MrnCorrectionReason.UPLOAD_MRN_INPUT_ERROR,"SYNTH-0002",[new(1,"block_1")],"fictional correction explanation");
    public Task<MrnCorrectionResponse> Save(MrnCorrectionRequest request)=>service.SaveAsync(91,request,"test-only",default);
    public string File(MrnCorrectionMetadata metadata)=>Path.Combine(Root,"PrivateUploads","mrn-corrections","901","91",metadata.ProtectedReference);
    public ValueTask DisposeAsync()
    {
        var parent=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"ImagingAI-MrnCorrectionTests"));
        var target=Path.GetFullPath(Root);
        if(Path.GetDirectoryName(target)!=parent || !Guid.TryParseExact(Path.GetFileName(target),"N",out _))
            throw new InvalidOperationException("Unexpected test cleanup path");
        Directory.Delete(target,true);return ValueTask.CompletedTask;
    }
}
sealed class FailingStore : IProtectedMrnCorrectionStore
{
    public Task<(string Reference,string Sha256)> WriteAsync(ProtectedMrnCorrection correction,CancellationToken token)
        =>throw new IOException("simulated storage failure");
    public Task<ProtectedMrnCorrection> ReadAsync(MrnCorrectionMetadata metadata,CancellationToken token)
        =>throw new IOException("simulated storage failure");
}
sealed class Access : IMrnCorrectionAccess {public bool Allowed=true;public bool IsAuthorized(string credential)=>Allowed;}
sealed class FakeRepository : IMrnCorrectionRepository
{
    public MrnEvidence Evidence=new("91","901",1,Guid.NewGuid(),new string('A',64),new string('B',64),
        "SYNTH-0001",[new("SYNTH-0002",1,"block_1",[1,2,30,40],0.99,"UNVERIFIED")]);
    public readonly List<MrnCorrectionMetadata> Rows=[];
    public string Status="OPEN",ProcessingStatus="MRN_REVIEW_REQUIRED";
    public bool FailCommit,FailRecheck,NotFound;
    public int BeginCount,CommitCount,DisposedCount;
    private readonly SemaphoreSlim mutex=new(1,1);
    public async Task<IMrnCorrectionSession?> BeginAsync(long id,CancellationToken token)
    {
        BeginCount++;await mutex.WaitAsync(token);
        if(NotFound){mutex.Release();return null;}return new Session(this);
    }
    sealed class Session(FakeRepository owner):IMrnCorrectionSession
    {
        public MrnEvidence Evidence=>owner.Evidence;
        public string ExceptionStatus=>owner.Status;
        public string ProcessingStatus=>owner.ProcessingStatus;
        public IReadOnlyList<MrnCorrectionMetadata> Corrections=>owner.Rows;
        public Task RecheckEvidenceAsync(CancellationToken token)=>owner.FailRecheck
            ?Task.FromException(new MrnCorrectionException(409,"source changed")):Task.CompletedTask;
        public Task CommitAsync(MrnCorrectionMetadata metadata,CancellationToken token)
        {
            if(owner.FailCommit)throw new IOException("simulated transaction failure");
            owner.Rows.Add(metadata);owner.Status="FIXED_PENDING_REVALIDATION";owner.CommitCount++;return Task.CompletedTask;
        }
        public ValueTask DisposeAsync(){owner.DisposedCount++;owner.mutex.Release();return ValueTask.CompletedTask;}
    }
}
sealed class TestEnvironment(string root):IWebHostEnvironment
{
    public string EnvironmentName {get;set;}="Development";
    public string ApplicationName {get;set;}="ImagingAI.Api.Tests";
    public string ContentRootPath {get;set;}=root;
    public IFileProvider ContentRootFileProvider {get;set;}=new NullFileProvider();
    public string WebRootPath {get;set;}="";
    public IFileProvider WebRootFileProvider {get;set;}=new NullFileProvider();
}
