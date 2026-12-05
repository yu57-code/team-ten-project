using System.Linq.Expressions;
using ImagingAI.Api.Models.Database;

namespace ImagingAI.Api.Auth;

internal sealed class ReviewerCaseScope
{
    internal IQueryable<ClinicalReport> Reports(IQueryable<ClinicalReport> reports,
        MedicalReviewerAuthorization.Actor actor)
    {
        var ownerId = actor.UserId;
        return reports.Where(report => report.UploadedBy == ownerId && !report.IsDeleted);
    }

    internal IQueryable<T> Dependents<T>(IQueryable<ClinicalReport> reports, IQueryable<T> rows,
        Expression<Func<T, long>> reportId, MedicalReviewerAuthorization.Actor actor) =>
        Reports(reports, actor).Join(rows, report => report.ReportId, reportId, (_, row) => row);
}
