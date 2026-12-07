using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

internal interface IDevAiCaseSource
{
    // Resolve only a case in the current reviewer's scope. A null publication means it cannot be sent.
    Task<(bool Owned, DevAiPublication? Publication)> ReadAsync(long caseId,
        MedicalReviewerAuthorization.Actor actor, CancellationToken token);
}

internal sealed record DevAiPublication(Guid AttemptId, string Version, string FieldSourceVersion, string MrnValidation,
    byte[] Manifest, byte[] PrivateRecord, IReadOnlyList<string> KnownIdentifiers, string? Directory = null);

internal sealed class DevAiCaseSource(ImagingAiDbContext db, ReviewService review, ReviewerCaseScope scope,
    MrnSourceCheckpoint paths, IWebHostEnvironment environment, IDataProtectionProvider protection,
    IProtectedMrnCorrectionStore corrections) : IDevAiCaseSource
{
    public Task<(bool Owned, DevAiPublication? Publication)> ReadAsync(long caseId,
        MedicalReviewerAuthorization.Actor actor, CancellationToken token) =>
        ReadCoreAsync(caseId, actor.UserId, scope.Reports(db.ClinicalReports.AsNoTracking(), actor), false, token);

    internal Task<(bool Owned, DevAiPublication? Publication)> ReadForBackgroundAsync(long caseId, long owner,
        CancellationToken token) =>
        ReadCoreAsync(caseId, owner, db.ClinicalReports.AsNoTracking().Where(row => row.UploadedBy == owner &&
            !row.IsDeleted), true, token);

    private async Task<(bool Owned, DevAiPublication? Publication)> ReadCoreAsync(long caseId, long owner,
        IQueryable<Models.Database.ClinicalReport> reports, bool forAi, CancellationToken token)
    {
        var eligible = reports.Where(report =>
            report.ProcessingStatus == (forAi ? AutoAiStore.RunningStatus : "PENDING_REVIEW") &&
            report.DeidStatus == "AUTO_REDACTED_PENDING_REVIEW" &&
            !db.ExceptionQueues.Any(item => item.ReportId == report.ReportId && item.Status != "RESOLVED") &&
            !db.ReviewRecords.Any(item => item.ReportId == report.ReportId && item.ReviewStatus == "CONFIRMED"));
        var owned = await reports
            .Where(row => row.ReportId == caseId)
            .Select(row => new
            {
                Mrn = row.Patient == null ? null : row.Patient.Mrn,
                Name = row.Patient == null ? null : row.Patient.PatientName,
                NationalId = row.Patient == null ? null : row.Patient.NationalId,
                BirthDate = row.Patient == null ? null : row.Patient.BirthDate
            })
            .SingleOrDefaultAsync(token);
        if (owned is null) return (false, null);
        if (!await eligible.AnyAsync(report => report.ReportId == caseId, token)) return (true, null);

        var fields = await review.GetFieldsAsync(caseId, token, forAi);
        var publication = await review.ReadReviewerPublicationAsync(caseId, token, forAi);
        if (fields.Data is not { } values || publication is null || publication.OcrAttemptId == Guid.Empty ||
            publication.OcrAttemptId != values.OcrAttemptId ||
            (values.MrnValidation == "FORMALLY_REVALIDATED") != (publication.FormalFields is not null) ||
            (publication.FormalFields is not null && (fields.FormalPublicationKey is not { } formal ||
                !formal.StartsWith(publication.Version + ".", StringComparison.Ordinal))))
            return (true, null);

        var id = caseId.ToString(CultureInfo.InvariantCulture);
        var attemptText = Encoding.UTF8.GetString(await ReadBoundedAsync(paths.Resolve($"PrivateUploads/ocr/{id}/current.txt"),
            128, token)).TrimStart('\uFEFF').Trim();
        if (!Guid.TryParseExact(attemptText, "N", out var attempt) || attempt != publication.OcrAttemptId ||
            (await review.GetPreviewAsync(caseId, 1, token, publication.Version, forAi: forAi)).Status != ReviewPreviewStatus.Success)
            return (true, null);

        var privatePath = paths.Resolve(Path.GetRelativePath(environment.ContentRootPath,
            Path.Combine(publication.Directory, "private", "result_private_record.json")));
        var privateRecord = await ReadBoundedAsync(privatePath, 32 * 1024 * 1024, token);
        var uploadedMrn = protection.CreateProtector("ImagingAI.Upload.Mrn.v1").Unprotect(
            Encoding.UTF8.GetString(await ReadBoundedAsync(paths.Resolve($"PrivateUploads/{id}.mrn.protected"),
                4096, token))).Trim();
        if (string.IsNullOrWhiteSpace(uploadedMrn)) return (true, null);
        if (values.MrnValidation == "MATCH" && !values.Fields.Mrn.Candidates.Select(item => item.Value.Trim())
                .Distinct(StringComparer.Ordinal).SequenceEqual([uploadedMrn], StringComparer.Ordinal))
            return (true, null);

        var known = new List<string> { uploadedMrn };
        known.AddRange(new[] { owned.Mrn, owned.Name, owned.NationalId,
            owned.BirthDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }.OfType<string>());
        if (publication.FormalFields is not null)
        {
            var correction = await db.ReviewRecords.AsNoTracking()
                .Where(row => row.ReportId == caseId && row.ReviewStatus == "MRN_CORRECTION_SAVED")
                .OrderByDescending(row => row.DataVersion)
                .Select(row => row.ReviewComment).FirstOrDefaultAsync(token);
            if (correction is null ||
                JsonSerializer.Deserialize<MrnCorrectionMetadata>(correction, MrnCorrectionJson.Options) is not { } metadata ||
                metadata.ReportId != caseId || metadata.ReviewerId != owner || metadata.OcrAttemptId != attempt)
                return (true, null);
            var saved = await corrections.ReadAsync(metadata, token);
            known.Add(saved.Request.ConfirmedMrn);
        }

        // Expected OCR identifiers are rechecked locally. The private evidence never enters the request model.
        var extracted = paths.Resolve($"PrivateUploads/ocr/{id}/{attempt:N}/extracted_fields.json");
        using var extractedJson = JsonDocument.Parse(await ReadBoundedAsync(extracted, 4 * 1024 * 1024, token));
        var root = extractedJson.RootElement;
        var extraction = OcrCandidateBatch.Read(root, caseId, attempt.ToString("N"));
        if (extraction.MrnValidation != (publication.FormalFields is null ? "MATCH" : "MRN_MISMATCH"))
            return (true, null);
        var extractedFields = root.GetProperty("fields");
        foreach (var name in new[] { "mrn", "patient_name" })
        {
            known.AddRange(extractedFields.GetProperty(name).GetProperty("candidates").EnumerateArray()
                .Select(item => item.GetProperty("value").GetString()).OfType<string>());
        }

        // Recheck scope after waiting on the artifact and protected evidence reads.
        if (!await eligible.AnyAsync(row => row.ReportId == caseId, token))
            return (true, null);
        return (true, new(attempt, publication.Version, ReviewService.CreateFieldSourceVersion(publication.Version, values),
            values.MrnValidation, publication.Manifest, privateRecord, known, publication.Directory));
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, int limit, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length is <= 0 || file.Length > limit) throw new InvalidDataException();
        var bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, token);
        if (file.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }
}
