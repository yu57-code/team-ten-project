using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImagingAI.Api.Models;
using Microsoft.AspNetCore.DataProtection;

namespace ImagingAI.Api.Services;

internal sealed record FormalMrnWorkEvent(string Schema, string Status, MrnResumeWork Work, MrnResumeRun? Run);

internal sealed class ProtectedFormalMrnWorkStore(IWebHostEnvironment environment, IDataProtectionProvider protection)
{
    internal const string Schema = "mrn-formal-work/v1";
    internal const string Prefix = "mrn-formal-v1:";
    private const int MaxBytes = 1024 * 1024;

    private IDataProtector Protector(long reportId, long exceptionId, Guid jobId) =>
        protection.CreateProtector("ImagingAI.MrnFormalWork.v1",
            reportId.ToString(CultureInfo.InvariantCulture),
            exceptionId.ToString(CultureInfo.InvariantCulture), jobId.ToString("N"));

    internal async Task<string> WriteAsync(FormalMrnWorkEvent entry, CancellationToken token)
    {
        var work = entry.Work;
        Validate(entry, work.ReportId, work.ExceptionId, work.JobId, work.CorrectionVersion, entry.Status);
        var bytes = Protector(work.ReportId, work.ExceptionId, work.JobId)
            .Protect(JsonSerializer.SerializeToUtf8Bytes(entry, MrnCorrectionJson.Options));
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var directory = DirectoryFor(work.ReportId);
        CheckPath(directory);
        Directory.CreateDirectory(directory);
        CheckPath(directory);
        PrivateJsonFieldsStore.RestrictAttemptDirectory(directory);
        var path = Path.Combine(directory, digest + ".protected");
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
        stream.Flush(flushToDisk: true);
        return Prefix + digest;
    }

    internal async Task<FormalMrnWorkEvent> ReadAsync(long reportId, long exceptionId, Guid jobId,
        int correctionVersion, string status, string reference, CancellationToken token)
    {
        if (reportId <= 0 || !Regex.IsMatch(reference, @"\Amrn-formal-v1:[0-9A-F]{64}\z"))
            throw new InvalidDataException();
        var digest = reference[Prefix.Length..];
        var path = Path.Combine(DirectoryFor(reportId), digest + ".protected");
        CheckPath(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous);
        if (stream.Length is <= 0 or > MaxBytes) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(digest)))
            throw new InvalidDataException();
        var entry = JsonSerializer.Deserialize<FormalMrnWorkEvent>(
            Protector(reportId, exceptionId, jobId).Unprotect(bytes), MrnCorrectionJson.Options)
            ?? throw new InvalidDataException();
        Validate(entry, reportId, exceptionId, jobId, correctionVersion, status);
        return entry;
    }

    private string DirectoryFor(long reportId) => Path.GetFullPath(Path.Combine(environment.ContentRootPath,
        "PrivateUploads", "mrn-formal-work", reportId.ToString(CultureInfo.InvariantCulture)));

    private static void CheckPath(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        }
    }

    private static void Validate(FormalMrnWorkEvent entry, long reportId, long exceptionId, Guid jobId,
        int correctionVersion, string status)
    {
        if (entry.Schema != Schema || entry.Status != status || reportId <= 0 || exceptionId <= 0 ||
            jobId == Guid.Empty || correctionVersion <= 0 || entry.Work is not { } work ||
            work.ReportId != reportId || work.ExceptionId != exceptionId || work.JobId != jobId ||
            work.CorrectionVersion != correctionVersion || work.OcrAttemptId == Guid.Empty ||
            work.CorrectionRequestId == Guid.Empty ||
            (entry.Run is { } run && (run.ReportId != reportId || run.ExceptionId != exceptionId ||
                run.JobId != jobId || run.Version != correctionVersion || run.Status != status ||
                run.RunId == Guid.Empty || run.Sequence <= 0)))
            throw new InvalidDataException();
    }
}
