using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

internal sealed class ReviewerStructuredOutputService(ImagingAiDbContext db, ReviewerCaseScope scope)
{
    internal sealed record ApprovedOutput
    {
        public long ReportId { get; init; }
        public int Version { get; init; }
        public DateTime CreatedAt { get; init; }
        public long ReviewerId { get; init; }
        public DateTime? ReviewedAt { get; init; }
        public required string StructuredJson { get; init; }
        public string? FhirJson { get; init; }
        public string? PatientMrn { get; init; }
        public string? ReviewerDisplayName { get; init; }
    }

    internal static IQueryable<ApprovedOutput> Query(ReviewerCaseScope scope,
        MedicalReviewerAuthorization.Actor actor, IQueryable<ClinicalReport> reports,
        IQueryable<StructuredOutput> outputs, IQueryable<ReviewRecord> reviews) =>
        from report in scope.Reports(reports, actor)
        where report.ProcessingStatus == "COMPLETED"
        join output in outputs on report.ReportId equals output.ReportId
        join review in reviews on new { output.ReportId, Version = output.VersionNo }
            equals new { review.ReportId, Version = review.DataVersion }
        // Phase 7 writes both approval records at the same version in one transaction.
        // A newer unmatched approval is an inconsistency, so never fall back to an older pair.
        where output.VersionNo > 0 && output.ApprovalStatus == "APPROVED" && review.ReviewStatus == "APPROVED"
            && !outputs.Any(o => o.ReportId == report.ReportId && o.ApprovalStatus == "APPROVED"
                && o.VersionNo > output.VersionNo)
            && !reviews.Any(r => r.ReportId == report.ReportId && r.ReviewStatus == "APPROVED"
                && r.DataVersion > output.VersionNo)
            && outputs.Count(o => o.ReportId == report.ReportId && o.VersionNo == output.VersionNo) == 1
            && reviews.Count(r => r.ReportId == report.ReportId && r.DataVersion == output.VersionNo
                && r.ReviewStatus == "APPROVED") == 1
        select new ApprovedOutput
        {
            ReportId = report.ReportId, Version = output.VersionNo, CreatedAt = output.CreatedAt,
            ReviewerId = review.ReviewerId, ReviewedAt = review.ReviewedAt,
            StructuredJson = output.StructuredJson, FhirJson = output.FhirJson,
            PatientMrn = report.Patient == null ? null : report.Patient.Mrn,
            ReviewerDisplayName = review.Reviewer == null ? null : review.Reviewer.DisplayName
        };

    private IQueryable<ApprovedOutput> ForActor(MedicalReviewerAuthorization.Actor actor) =>
        Query(scope, actor, db.ClinicalReports.AsNoTracking(), db.StructuredOutputs.AsNoTracking(),
            db.ReviewRecords.AsNoTracking());

    internal async Task<IReadOnlyList<ReviewerStructuredSummary>> ListAsync(
        MedicalReviewerAuthorization.Actor actor, CancellationToken token)
    {
        var rows = await ForActor(actor).OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.ReportId).ToListAsync(token);
        return rows.Select(Describe).OfType<ReviewerStructuredDetail>().Select(item => item.Summary).ToArray();
    }

    internal async Task<ReviewerStructuredDetail?> DetailAsync(MedicalReviewerAuthorization.Actor actor,
        long reportId, CancellationToken token) =>
        Describe(await ForActor(actor).SingleOrDefaultAsync(row => row.ReportId == reportId, token));

    internal async Task<string?> FhirAsync(MedicalReviewerAuthorization.Actor actor,
        long reportId, int version, CancellationToken token)
    {
        var row = await ForActor(actor).SingleOrDefaultAsync(
            item => item.ReportId == reportId && item.Version == version, token);
        return Describe(row)?.Fhir.BasicBundleFormatValid == true ? row!.FhirJson : null;
    }

    internal static ReviewerStructuredDetail? Describe(ApprovedOutput? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.StructuredJson)) return null;
        try
        {
            using var snapshot = JsonDocument.Parse(row.StructuredJson);
            var root = snapshot.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("reportId", out var id) ||
                id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var reportId) || reportId != row.ReportId)
                return null;
            var type = root.TryGetProperty("reportType", out var label) && label.ValueKind == JsonValueKind.String
                ? label.GetString() : null;
            var fhir = new ReviewerFhirState(!string.IsNullOrWhiteSpace(row.FhirJson),
                IsBasicBundle(row.FhirJson), "unconfirmed", "unconfirmed");
            return new(new(row.ReportId, row.Version, row.CreatedAt, row.ReviewerId, row.ReviewedAt, type, fhir,
                    MaskMrn(row.PatientMrn), string.IsNullOrWhiteSpace(row.ReviewerDisplayName) ? "—" : row.ReviewerDisplayName),
                root.Clone(), fhir);
        }
        catch (JsonException) { return null; }
    }

    private static string MaskMrn(string? mrn)
    {
        if (string.IsNullOrWhiteSpace(mrn)) return "—";
        var trimmed = mrn.Trim();
        // Match the existing formal dashboard and review mask: hide short values entirely.
        if (trimmed.Length <= 4) return new string('•', trimmed.Length);
        return $"{trimmed[..3]}{new string('•', trimmed.Length - 4)}{trimmed[^1]}";
    }

    private static bool IsBasicBundle(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("resourceType", out var resource) && resource.ValueKind == JsonValueKind.String &&
                resource.GetString() == "Bundle" &&
                root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(type.GetString()) &&
                root.TryGetProperty("entry", out var entries) && entries.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException) { return false; }
    }
}
