using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ImagingAI.Api.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ImagingAI.Api.Services;

internal sealed record AiUploadIntent(long CaseId, long Owner, long AuthVersion, string UploadSha,
    string Mode, bool AllowTextFallback, DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt,
    bool ConfirmedSynthetic, bool ConfirmedTransfer);

internal sealed record AiPublicationSeal(long CaseId, Guid Attempt, string Run, string Manifest,
    string PrivateRecord, string[] Pages);

internal sealed record StoredAiCandidate(long CaseId, long Owner, Guid Attempt, string Publication,
    string RequestedMode, string ActualMode, string ContentSha256, string RequestedModel,
    string PromptVersion, string SchemaVersion, DateTimeOffset ParsedAt, string Status,
    AiReportOutput Report, AiReviewCandidate Candidate, AiResponseMetadata? Usage, string? FallbackReason);

internal sealed class AutoAiStore(IWebHostEnvironment environment, IDataProtectionProvider protection,
    IOptionsMonitor<OpenAiOptions> options, IConfiguration configuration, TimeProvider clock)
{
    internal const string ConsentStatus = "AI_CONSENTED";
    internal const string QueuedStatus = "AI_QUEUED";
    internal const string RunningStatus = "AI_PARSING";
    internal const string ValidatingStatus = "VALIDATING";

    internal bool Enabled => environment.IsDevelopment() &&
        configuration.GetValue("Auth:EnableDevelopmentLogin", false) && options.CurrentValue.Enabled;
    internal string Mode => options.CurrentValue.InputMode;
    internal static bool ValidMode(string mode) => mode is "text" or "image" or "combined";

    internal string ProtectIntent(long caseId, long owner, long authVersion, string uploadSha, bool allowFallback)
    {
        var now = clock.GetUtcNow();
        return Convert.ToBase64String(Protect("consent", caseId, new AiUploadIntent(caseId, owner, authVersion,
            uploadSha, Mode, allowFallback, now, now.AddHours(2), true, true)));
    }

    internal AiUploadIntent ReadIntent(long caseId, string reference) =>
        Unprotect<AiUploadIntent>("consent", caseId, Convert.FromBase64String(reference));

    internal bool IsCurrent(AiUploadIntent intent, long caseId, long owner, long authVersion, string uploadSha)
    {
        var now = clock.GetUtcNow();
        return Enabled && intent.CaseId == caseId && intent.Owner == owner && authVersion > 0 &&
            intent.AuthVersion == authVersion && intent.UploadSha == uploadSha &&
            intent.ConfirmedSynthetic && intent.ConfirmedTransfer && ValidMode(intent.Mode) &&
            intent.GrantedAt <= now && intent.ExpiresAt > now;
    }

    // Called from the verified publication paths, before their state transition becomes visible.
    internal async Task<string> StageAsync(NpgsqlConnection connection, long caseId, Guid attempt,
        string directory, CancellationToken token)
    {
        if (!Enabled) return "PENDING_REVIEW";
        await using var consent = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM system.processing_log WHERE report_id=@id AND status='AI_CONSENTED')
            """, connection);
        consent.Parameters.AddWithValue("id", caseId);
        if (await consent.ExecuteScalarAsync(token) is not true) return "PENDING_REVIEW";

        await SealVerifiedAsync(caseId, attempt, directory, token);
        return QueuedStatus;
    }

    internal async Task SealVerifiedAsync(long caseId, Guid attempt, string directory, CancellationToken token)
    {
        var safe = await ReadArtifactsAsync(directory, token);
        var seal = new AiPublicationSeal(caseId, attempt, Path.GetFileName(directory), Digest(safe.Manifest),
            Digest(safe.PrivateRecord), safe.Pages.Select(Digest).ToArray());
        var target = Path.Combine(directory, "ai-publication.v1.protected");
        if (!File.Exists(target)) await WriteOnceAsync(target, Protect("seal", caseId, seal), token);
        var stored = Unprotect<AiPublicationSeal>("seal", caseId,
            await ReviewService.ReadPreviewFileAsync(environment.ContentRootPath, target, 128 * 1024, token));
        if (!Matches(stored, seal)) throw new InvalidDataException();
    }

    internal async Task<(byte[] Manifest, byte[] PrivateRecord, byte[][] Pages)> OpenSealedAsync(long caseId, Guid attempt,
        string directory, CancellationToken token)
    {
        var seal = Unprotect<AiPublicationSeal>("seal", caseId, await ReviewService.ReadPreviewFileAsync(
            environment.ContentRootPath, Path.Combine(directory, "ai-publication.v1.protected"), 128 * 1024, token));
        var current = await ReadArtifactsAsync(directory, token);
        if (!Matches(seal, new(caseId, attempt, Path.GetFileName(directory), Digest(current.Manifest),
                    Digest(current.PrivateRecord), current.Pages.Select(Digest).ToArray())))
            throw new InvalidDataException();
        return current;
    }

    internal Task SaveCandidateAsync(StoredAiCandidate candidate, string directory, CancellationToken token) =>
        WriteOnceAsync(Path.Combine(directory, "ai_candidate.v1.protected"),
            Protect("candidate", candidate.CaseId, candidate), token);

    internal async Task<StoredAiCandidate?> ReadCandidateAsync(long caseId, long owner,
        ReviewService.ReviewerPublication publication, CancellationToken token)
    {
        var path = Path.Combine(publication.Directory, "ai_candidate.v1.protected");
        if (!File.Exists(path)) return null;
        var candidate = Unprotect<StoredAiCandidate>("candidate", caseId, await ReviewService.ReadPreviewFileAsync(
            environment.ContentRootPath, path, 4 * 1024 * 1024, token));
        if (candidate.CaseId != caseId || candidate.Owner != owner || candidate.Attempt != publication.OcrAttemptId ||
            candidate.Publication != publication.Version || candidate.Status != "VALIDATED")
            throw new InvalidDataException();
        return candidate;
    }

    private async Task<(byte[] Manifest, byte[] PrivateRecord, byte[][] Pages)> ReadArtifactsAsync(string directory,
        CancellationToken token)
    {
        var root = environment.ContentRootPath;
        var manifest = await ReviewService.ReadPreviewFileAsync(root,
            Path.Combine(directory, "result_deidentified.json"), 4 * 1024 * 1024, token);
        using var document = JsonDocument.Parse(manifest);
        var count = document.RootElement.GetProperty("page_count").GetInt32();
        if (count < 1 || count > 100) throw new InvalidDataException();
        var pages = new byte[count][];
        long totalBytes = 0;
        for (var i = 0; i < count; i++)
        {
            var filename = "page_" + (i + 1).ToString("D3", CultureInfo.InvariantCulture) + ".png";
            var size = ReviewService.ValidatePreviewManifest(document.RootElement, i + 1, filename)
                ?? throw new InvalidDataException();
            var png = await ReviewService.ReadPreviewFileAsync(root,
                Path.Combine(directory, "result_deidentified_pages", filename), 32 * 1024 * 1024, token);
            totalBytes += png.Length;
            if (totalBytes > 16 * 1024 * 1024 || !ReviewService.IsPreviewPng(png, size.Width, size.Height) ||
                !HasSafePngChunks(png))
                throw new InvalidDataException();
            pages[i] = png;
        }
        var privateRecord = await ReviewService.ReadPreviewFileAsync(root,
            Path.Combine(directory, "private", "result_private_record.json"), 32 * 1024 * 1024, token);
        return (manifest, privateRecord, pages);
    }

    private static bool HasSafePngChunks(ReadOnlySpan<byte> png)
    {
        // The existing PNG validator has checked all chunk boundaries. Only standard image chunks are allowed.
        for (var offset = 8; offset < png.Length;)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png[offset..]);
            var chunk = png.Slice(offset + 4, 4);
            if (!chunk.SequenceEqual("IHDR"u8) && !chunk.SequenceEqual("IDAT"u8) && !chunk.SequenceEqual("IEND"u8) &&
                !chunk.SequenceEqual("PLTE"u8) && !chunk.SequenceEqual("tRNS"u8) &&
                !(length == 9 && chunk.SequenceEqual("pHYs"u8)) &&
                !(length == 1 && chunk.SequenceEqual("sRGB"u8)) &&
                !(length == 4 && chunk.SequenceEqual("gAMA"u8)) &&
                !(length == 32 && chunk.SequenceEqual("cHRM"u8)))
                return false;
            offset += 12 + length;
        }
        return true;
    }

    private static bool Matches(AiPublicationSeal a, AiPublicationSeal b) =>
        a.CaseId == b.CaseId && a.Attempt == b.Attempt && a.Run == b.Run && a.Manifest == b.Manifest &&
        a.PrivateRecord == b.PrivateRecord && a.Pages.SequenceEqual(b.Pages);

    private byte[] Protect<T>(string kind, long id, T value) =>
        Protector(kind, id).Protect(JsonSerializer.SerializeToUtf8Bytes(value));
    private T Unprotect<T>(string kind, long id, byte[] ciphertext) =>
        JsonSerializer.Deserialize<T>(Protector(kind, id).Unprotect(ciphertext)) ?? throw new InvalidDataException();
    private IDataProtector Protector(string kind, long id) =>
        protection.CreateProtector("ImagingAI.AutoAi.v1", kind, id.ToString(CultureInfo.InvariantCulture));
    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task WriteOnceAsync(string path, byte[] bytes, CancellationToken token)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await file.WriteAsync(bytes, token);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: false);
        }
        finally { File.Delete(temporary); }
    }
}
