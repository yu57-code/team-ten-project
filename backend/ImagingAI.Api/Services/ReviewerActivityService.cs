using ImagingAI.Api.Auth;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

internal sealed class ReviewerActivityService(ImagingAiDbContext db, ReviewerCaseScope scope)
{
    internal const int PageLimit = 200;
    private static readonly string[] ReviewActions = ["REVIEW_APPROVED_FHIR_GENERATED"];
    private static readonly string[] EditActions = ["REVIEW_DRAFT_SAVED", "MRN_CORRECTION_SAVED"];
    private static readonly string[] ExceptionActions =
        ["REVIEW_RETURNED_TO_EXCEPTION", "MRN_REVALIDATION_PASSED", "MRN_REVALIDATION_FAILED", "EXCEPTION_UNRESOLVABLE"];
    private static readonly string[] AllowedActions = [.. ReviewActions, .. EditActions, .. ExceptionActions];

    internal static IQueryable<ReviewerAuditItem> AuditQuery(ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, IQueryable<ClinicalReport> reports, IQueryable<AuditTrail> events) =>
        from report in scope.Reports(reports, actor)
        join entry in events on (long?)report.ReportId equals entry.ReportId
        where entry.ActorId == actor.UserId && AllowedActions.Contains(entry.Action)
        select new ReviewerAuditItem
        {
            AuditId = entry.AuditId, ReportId = report.ReportId, ActorId = entry.ActorId,
            Time = entry.ActionAt, Action = entry.Action, DataVersion = entry.DataVersion
        };

    private IQueryable<ReviewerAuditItem> AuditFor(MedicalReviewerAuthorization.Actor actor) =>
        AuditQuery(scope, actor, db.ClinicalReports.AsNoTracking(), db.AuditTrails.AsNoTracking());

    internal async Task<ReviewerAuditResponse> AuditAsync(MedicalReviewerAuthorization.Actor actor,
        DateTime? since, CancellationToken token)
    {
        var query = AuditFor(actor);
        if (since is { } start) query = query.Where(row => row.Time >= start);
        var rows = await query.OrderByDescending(row => row.Time).ThenByDescending(row => row.AuditId)
            .Take(PageLimit + 1).ToListAsync(token);
        return new(rows.Take(PageLimit).ToArray(), rows.Count > PageLimit);
    }

    internal Task<ReviewerAuditItem?> AuditDetailAsync(MedicalReviewerAuthorization.Actor actor, long id,
        CancellationToken token) => AuditFor(actor).SingleOrDefaultAsync(row => row.AuditId == id, token);

    internal async Task<ReviewerHistoryResponse> HistoryAsync(MedicalReviewerAuthorization.Actor actor,
        DateTime statsSince, CancellationToken token)
    {
        var query = HistoryQuery(scope, actor, db.ClinicalReports.AsNoTracking(),
            db.ProcessingLogs.AsNoTracking(), db.AuditTrails.AsNoTracking());
        var rows = await query.OrderByDescending(row => row.Time)
            .ThenBy(row => row.Action).ThenByDescending(row => row.EventId)
            .Take(PageLimit + 1).ToListAsync(token);
        var counts = await query.Where(row => row.Time >= statsSince)
            .GroupBy(row => row.Action).Select(group => new { Action = group.Key, Count = group.Count() })
            .ToListAsync(token);
        return new(rows.Take(PageLimit).ToArray(), new(
            counts.Where(row => row.Action == "UPLOADED").Sum(row => row.Count),
            counts.Where(row => ReviewActions.Contains(row.Action)).Sum(row => row.Count),
            counts.Where(row => ExceptionActions.Contains(row.Action)).Sum(row => row.Count),
            counts.Where(row => EditActions.Contains(row.Action)).Sum(row => row.Count)), rows.Count > PageLimit);
    }

    internal static IQueryable<ReviewerHistoryItem> HistoryQuery(ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, IQueryable<ClinicalReport> allReports,
        IQueryable<ProcessingLog> logs, IQueryable<AuditTrail> events)
    {
        var reports = scope.Reports(allReports, actor);
        // Count a recorded upload once per owned report. Background states are not personal actions.
        var uploads = from report in reports
                      join log in logs on report.ReportId equals log.ReportId
                      where log.Status == "UPLOADED" && !logs.Any(other => other.ReportId == log.ReportId &&
                          other.Status == "UPLOADED" && other.ProcessingLogId < log.ProcessingLogId)
                      select new ReviewerHistoryItem
                      {
                          EventId = log.ProcessingLogId, ReportId = report.ReportId, Time = log.StartedAt,
                          Action = log.Status, CaseState = report.ProcessingStatus
                      };
        var audits = from entry in AuditQuery(scope, actor, allReports, events)
                     join report in reports on entry.ReportId equals report.ReportId
                     select new ReviewerHistoryItem
                     {
                         EventId = entry.AuditId, ReportId = entry.ReportId, Time = entry.Time,
                         Action = entry.Action, CaseState = report.ProcessingStatus
                     };
        return uploads.Concat(audits);
    }
}
