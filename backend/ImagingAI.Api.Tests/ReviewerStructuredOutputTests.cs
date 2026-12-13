using System.Security.Claims;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;

internal static class ReviewerStructuredOutputTests
{
    internal static void Register(Action<string, Func<Task>> register)
    {
        register("FHIR progress distinguishes waiting, unverifiable output and local completion", () =>
        {
            Check(DashboardService.MapFhirProgress("PENDING_REVIEW", null).State == "Todo");
            Check(DashboardService.MapFhirProgress("COMPLETED", null).State == "Failed");
            var output = new ReviewerStructuredOutputService.ApprovedOutput
            {
                ReportId = 1, Version = 2, StructuredJson = """{"reportId":1}"""
            };
            foreach (var invalid in new string?[] { null, "not JSON", """{"resourceType":"Bundle","type":"transaction","entry":{}}""" })
            {
                var detail = ReviewerStructuredOutputService.Describe(output with { FhirJson = invalid });
                Check(DashboardService.MapFhirProgress("COMPLETED", detail?.Fhir).State == "Failed");
            }
            var valid = output with { FhirJson = """{"resourceType":"Bundle","type":"transaction","entry":[]}""" };
            var fhir = ReviewerStructuredOutputService.Describe(valid)?.Fhir;
            var (state, note) = DashboardService.MapFhirProgress("COMPLETED", fhir);
            Check(state == "Partial" && note.Contains("已保存至本機") && note.Contains("Bundle 基本格式驗證通過") &&
                note.Contains("TW Core 驗證未確認") && note.Contains("Server 尚未寫入"));
            Check(DashboardService.MapFhirProgress("PENDING_REVIEW", fhir).State == "Todo");
            Check(DashboardService.MapFhirProgress("COMPLETED",
                ReviewerStructuredOutputService.Describe(valid with { ReportId = 2 })?.Fhir).State == "Failed");
            return Task.CompletedTask;
        });
        register("Structured_output_scope_and_paired_approval_selection", () =>
        {
            var reports = new[]
            {
                Report(1), Report(2, owner: 8), Report(3, deleted: true),
                Report(4, status: "PENDING_REVIEW"), Report(5, status: "EXCEPTION"),
                Report(6), Report(7), Report(8), Report(9), Report(10)
            }.AsQueryable();
            var outputs = new[]
            {
                Output(1, 1), Output(1, 2), Output(1, 3, "DRAFT"),
                Output(2, 1), Output(3, 1), Output(4, 1), Output(5, 1),
                Output(6, 1, "DRAFT"), Output(7, 2), Output(8, 1), Output(8, 1),
                Output(9, 1), Output(10, 1), Output(10, 2)
            }.AsQueryable();
            var reviews = new[]
            {
                Review(1, 1, displayName: "Old reviewer"), Review(1, 2, displayName: "Approved reviewer"),
                Review(1, 3, "DRAFT_SAVED", "Draft reviewer"),
                Review(2, 1), Review(3, 1), Review(4, 1), Review(5, 1), Review(6, 1),
                Review(7, 1), Review(8, 1), Review(9, 1), Review(9, 1), Review(10, 1)
            }.AsQueryable();
            var query = ReviewerStructuredOutputService.Query(new ReviewerCaseScope(), Actor(), reports, outputs, reviews);
            var selected = query.Single();
            Check(selected.ReportId == 1 && selected.Version == 2);
            Check(selected.ReviewerDisplayName == "Approved reviewer");
            Check(!query.Any(row => row.ReportId == 2 || row.Version == 1));
            return Task.CompletedTask;
        });
        register("Structured_output_masks_patient_mrn_and_returns_only_the_reviewer_display_name", () =>
        {
            var row = new ReviewerStructuredOutputService.ApprovedOutput
            {
                ReportId = 1, Version = 2, StructuredJson = """{"reportId":1}""",
                PatientMrn = "  ABC456789  ", ReviewerDisplayName = "Synthetic reviewer"
            };
            var detail = ReviewerStructuredOutputService.Describe(row)!;
            Check(detail.Summary.MaskedMrn == "ABC•••••9" &&
                detail.Summary.ReviewerDisplayName == "Synthetic reviewer");
            Check(ReviewerStructuredOutputService.Describe(row with { PatientMrn = "1234" })!.Summary.MaskedMrn == "••••");
            var missing = ReviewerStructuredOutputService.Describe(row with { PatientMrn = null, ReviewerDisplayName = " " })!;
            Check(missing.Summary.MaskedMrn == "—" && missing.Summary.ReviewerDisplayName == "—");
            Check(!System.Text.Json.JsonSerializer.Serialize(detail).Contains("ABC456789"));
            return Task.CompletedTask;
        });
        register("Structured_output_snapshot_and_fhir_flags_fail_closed", () =>
        {
            var row = new ReviewerStructuredOutputService.ApprovedOutput
            {
                ReportId = 1, Version = 2, StructuredJson = """{"reportId":1,"reportType":"Synthetic"}"""
            };
            var missing = ReviewerStructuredOutputService.Describe(row)!;
            Check(missing.Summary.Version == 2 && missing.Summary.ReportType == "Synthetic" &&
                !missing.Fhir.SavedLocally && !missing.Fhir.BasicBundleFormatValid);
            var invalid = ReviewerStructuredOutputService.Describe(row with { FhirJson = "{}" })!;
            Check(invalid.Fhir.SavedLocally && !invalid.Fhir.BasicBundleFormatValid);
            var valid = ReviewerStructuredOutputService.Describe(row with
            {
                FhirJson = """{"resourceType":"Bundle","type":"transaction","entry":[]}"""
            })!;
            Check(valid.Fhir.BasicBundleFormatValid && valid.Fhir.TwCoreValidation == "unconfirmed" &&
                valid.Fhir.ExternalSynchronization == "unconfirmed");
            Check(valid.Summary.Fhir == valid.Fhir && missing.Summary.Fhir == missing.Fhir &&
                invalid.Summary.Fhir == invalid.Fhir);
            Check(ReviewerStructuredOutputService.Describe(row with { StructuredJson = """{"reportId":2}""" }) is null);
            Check(ReviewerStructuredOutputService.Describe(row with { StructuredJson = "invalid" }) is null);
            return Task.CompletedTask;
        });
    }

    private static MedicalReviewerAuthorization.Actor Actor() =>
        MedicalReviewerAuthorization.GetActor(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "7"), new Claim(ClaimTypes.Role, "MEDICAL_REVIEWER"),
            new Claim(AuthRegistration.SessionClaim, "synthetic"), new Claim("amr", "pwd"), new Claim("amr", "email_otp")
        ], AuthRegistration.Scheme)))!;

    private static ClinicalReport Report(long id, long owner = 7, bool deleted = false, string status = "COMPLETED") =>
        new() { ReportId = id, UploadedBy = owner, IsDeleted = deleted, ProcessingStatus = status };

    private static StructuredOutput Output(long id, int version, string status = "APPROVED") =>
        new() { ReportId = id, VersionNo = version, ApprovalStatus = status, StructuredJson = "{}" };

    private static ReviewRecord Review(long id, int version, string status = "APPROVED", string? displayName = null) =>
        new()
        {
            ReportId = id, DataVersion = version, ReviewStatus = status, ReviewerId = 7,
            Reviewer = new UserAccount { UserId = 7, DisplayName = displayName }
        };

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Structured output isolation assertion failed.");
    }
}
