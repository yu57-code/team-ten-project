using System.Security.Claims;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;

internal static class ReviewerActivityTests
{
    internal static void Register(Action<string, Func<Task>> register)
    {
        register("Reviewer_activity_requires_owned_case_and_own_actor_and_omits_private_data", () =>
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "7"), new Claim(ClaimTypes.Role, "MEDICAL_REVIEWER"),
                new Claim(AuthRegistration.SessionClaim, "synthetic"), new Claim("amr", "pwd"), new Claim("amr", "email_otp")
            ], AuthRegistration.Scheme));
            var actor = MedicalReviewerAuthorization.GetActor(principal)!;
            var scope = new ReviewerCaseScope();
            var reports = new[]
            {
                new ClinicalReport { ReportId = 1, UploadedBy = 7, ProcessingStatus = "COMPLETED" },
                new ClinicalReport { ReportId = 2, UploadedBy = 8 },
                new ClinicalReport { ReportId = 3, UploadedBy = 7, IsDeleted = true }
            }.AsQueryable();
            var events = new[]
            {
                Event(1, 1, 7, "REVIEW_APPROVED_FHIR_GENERATED"), Event(2, 1, 8, "REVIEW_DRAFT_SAVED"),
                Event(3, 2, 7, "REVIEW_DRAFT_SAVED"), Event(4, 3, 7, "REVIEW_DRAFT_SAVED"),
                Event(5, null, 7, "LOGIN_SUCCESS"), Event(6, 1, 7, "UNRECOGNIZED_PRIVATE_ACTION")
            }.AsQueryable();
            var logs = new[]
            {
                Log(1, 1, "UPLOADED"), Log(2, 1, "UPLOADED"), Log(3, 1, "OCR_COMPLETED"),
                Log(4, 1, "COMPLETED"), Log(5, 2, "UPLOADED"), Log(6, 3, "UPLOADED")
            }.AsQueryable();
            var audit = ReviewerActivityService.AuditQuery(scope, actor, reports, events).Single();
            var history = ReviewerActivityService.HistoryQuery(scope, actor, reports, logs, events).ToArray();
            if (audit.AuditId != 1 || history.Length != 2 ||
                !history.Any(row => row.Action == "UPLOADED" && row.EventId == 1) ||
                JsonSerializer.Serialize(new { audit, history }).Contains("synthetic-private"))
                throw new InvalidOperationException("Reviewer activity projection assertion failed.");
            return Task.CompletedTask;
        });
    }

    private static AuditTrail Event(long id, long? report, long actor, string action) => new()
    {
        AuditId = id, ReportId = report, ActorId = actor, Action = action,
        BeforeJson = "synthetic-private-before", AfterJson = "synthetic-private-after"
    };

    private static ProcessingLog Log(long id, long report, string status) => new()
    {
        ProcessingLogId = id, ReportId = report, Status = status, ErrorMessage = "synthetic-private-error"
    };
}
