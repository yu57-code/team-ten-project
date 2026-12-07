using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ImagingAI.Api.Services;

internal sealed class AutoAiWorker(IServiceScopeFactory scopes, ILogger<AutoAiWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AutoAiProcessor>().ProcessNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error) when (error is DbException or IOException or InvalidOperationException or
                TimeoutException or JsonException or CryptographicException or UnauthorizedAccessException)
            {
                logger.LogWarning("Automatic AI processing unavailable ({ErrorType})", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal sealed class AutoAiProcessor(ImagingAiDbContext db, AutoAiStore store, DevAiCaseSource source,
    AiParseService parser, IOptions<OpenAiOptions> options, MrnSourceCheckpoint paths, TimeProvider clock)
{
    private const string Blocked = DevAiParseService.Blocked;
    private const string Unknown = "AI_REQUEST_OUTCOME_UNKNOWN";
    private const string SaveFailed = "AI_CANDIDATE_SAVE_FAILED";

    internal async Task ProcessNextAsync(CancellationToken token)
    {
        var cases = await db.ClinicalReports.AsNoTracking()
            .Where(row => !row.IsDeleted && (row.ProcessingStatus == AutoAiStore.QueuedStatus ||
                row.ProcessingStatus == AutoAiStore.RunningStatus))
            .OrderBy(row => row.ReportId).Select(row => row.ReportId).Take(20).ToListAsync(token);
        if (cases.Count == 0) return;

        // A separate lease connection holds only a session advisory lock. No transaction or row lock spans HTTP.
        await using var lease = new NpgsqlConnection(db.Database.GetConnectionString());
        await lease.OpenAsync(token);
        foreach (var caseId in cases)
        {
            await using var claim = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@key, 0))", lease);
            claim.Parameters.AddWithValue("key", FormattableString.Invariant($"AUTO-AI:{caseId}"));
            if (await claim.ExecuteScalarAsync(token) is not true) continue;
            try { await ProcessCaseAsync(caseId, token); }
            finally
            {
                if (lease.State == System.Data.ConnectionState.Open)
                {
                    await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@key, 0))", lease);
                    release.Parameters.AddWithValue("key", FormattableString.Invariant($"AUTO-AI:{caseId}"));
                    await release.ExecuteScalarAsync(CancellationToken.None);
                }
            }
            return;
        }
    }

    private async Task ProcessCaseAsync(long caseId, CancellationToken token)
    {
        var report = await db.ClinicalReports.AsNoTracking().SingleOrDefaultAsync(row => row.ReportId == caseId &&
            !row.IsDeleted, token);
        if (report is null || report.ProcessingStatus is not (AutoAiStore.QueuedStatus or AutoAiStore.RunningStatus))
            return;

        if (report.ProcessingStatus == AutoAiStore.RunningStatus)
        {
            // Once claimed, a crash is treated conservatively even if no bytes actually left the server.
            try
            {
                var recovered = await PrepareAsync(report, token);
                var saved = recovered is null ? null : await ReadCandidateAsync(report, recovered, token);
                if (saved is not null && IsSavedFor(saved, recovered!))
                {
                    await TransitionAsync(report, AutoAiStore.RunningStatus, "PENDING_REVIEW", Completion(saved), null, token);
                    return;
                }
            }
            catch (Exception error) when (ArtifactFailure(error)) { }
            await FailAsync(report, Unknown, token);
            return;
        }

        if (!store.Enabled)
        {
            await TransitionAsync(report, AutoAiStore.QueuedStatus, "PENDING_REVIEW", "AI_SKIPPED", null, token);
            return;
        }
        if (!await TransitionAsync(report, AutoAiStore.QueuedStatus, AutoAiStore.RunningStatus,
                AutoAiStore.RunningStatus, null, token)) return;

        var failureCode = Blocked;
        try
        {
            var initial = await PrepareAsync(report, token);
            if (initial is null)
            {
                await FailAsync(report, Blocked, token);
                return;
            }

            var prior = await ReadCandidateAsync(report, initial, token);
            if (prior is not null)
            {
                if (!IsSavedFor(prior, initial)) await FailAsync(report, Unknown, token);
                else await TransitionAsync(report, AutoAiStore.RunningStatus, "PENDING_REVIEW", Completion(prior), null, token);
                return;
            }

            var ready = await PrepareAsync(report, token, initial.Mode);
            if (ready is null || ready.Binding != initial.Binding || ready.Intent != initial.Intent ||
                !await LogAsync(report.ReportId, "AI_REQUEST_AUTHORIZED", token))
            {
                await FailAsync(report, Blocked, token);
                return;
            }

            failureCode = Unknown;
            var parsed = await SendOnceAsync(initial, ready, token);
            string? fallback = null;
            if (CanFallback(parsed.Error, initial.Intent.AllowTextFallback, initial.Mode))
            {
                fallback = "AI_IMAGE_INPUT_UNSUPPORTED";
                await LogAsync(report.ReportId, fallback, token);
                failureCode = Blocked;
                var text = await PrepareAsync(report, token, "text");
                var latestText = await PrepareAsync(report, token, "text");
                if (text is null || latestText is null || text.Intent != initial.Intent ||
                    text.Binding != latestText.Binding || text.Intent != latestText.Intent ||
                    !SamePublication(text.Binding, initial.Binding) ||
                    !await LogAsync(report.ReportId, "AI_TEXT_FALLBACK_AUTHORIZED", token))
                {
                    await FailAsync(report, Blocked, token);
                    return;
                }
                failureCode = Unknown;
                parsed = await SendOnceAsync(text, latestText, token);
                ready = latestText;
            }

            token.ThrowIfCancellationRequested();
            if (parsed.Report is not { } output || parsed.Candidate is not { } candidate)
            {
                await FailAsync(report, ErrorCode(parsed.Error), token);
                return;
            }

            failureCode = SaveFailed;
            await LogAsync(report.ReportId, "AI_SCHEMA_VALIDATED", token);
            if (DevAiParseService.ContainsKnownPii(DevAiParseService.ReportText(output), ready.Text.NormalizedIdentifiers))
            {
                await FailAsync(report, "AI_SOURCE_CONFLICT", token);
                return;
            }
            await LogAsync(report.ReportId, "AI_MAPPING_COMPLETE", token);
            var current = await PrepareAsync(report, token, ready.Mode);
            if (current is null || current.Intent != ready.Intent || current.Binding != ready.Binding)
            {
                await FailAsync(report, Blocked, token);
                return;
            }

            var stored = new StoredAiCandidate(report.ReportId, report.UploadedBy, ready.Binding.AttemptId,
                ready.Binding.PublicationVersion, initial.Intent.Mode, ready.Mode, ready.Binding.ContentSha256,
                ready.Binding.Model!, OpenAiResponsesClient.PromptVersion, OpenAiResponsesClient.SchemaVersion,
                clock.GetUtcNow(), "VALIDATED", output, candidate, parsed.Metadata, fallback);
            await LogAsync(report.ReportId, "AI_CANDIDATE_SAVING", token);
            await store.SaveCandidateAsync(stored, ready.Publication.Directory!, token);
            var savedCandidate = await ReadCandidateAsync(report, ready, token);
            if (savedCandidate is null || !IsSavedFor(savedCandidate, ready)) throw new InvalidDataException();
            await TransitionAsync(report, AutoAiStore.RunningStatus, "PENDING_REVIEW", Completion(stored), null, token);
        }
        catch (Exception error) when (ArtifactFailure(error) && !token.IsCancellationRequested)
        {
            await FailAsync(report, failureCode, token);
        }
    }

    private async Task<Prepared?> PrepareAsync(ClinicalReport report, CancellationToken token, string? modeOverride = null)
    {
        if (!store.Enabled || options.Value.Model?.Trim() is not { Length: > 0 } model) return null;
        var owner = await ReadReviewerVersionAsync(report.UploadedBy, token);
        var consent = await db.ProcessingLogs.AsNoTracking()
            .Where(row => row.ReportId == report.ReportId && row.Status == AutoAiStore.ConsentStatus)
            .Select(row => row.ErrorMessage).SingleOrDefaultAsync(token);
        var liveSource = await db.ClinicalReports.AsNoTracking()
            .Where(row => row.ReportId == report.ReportId && row.UploadedBy == report.UploadedBy &&
                row.ProcessingStatus == AutoAiStore.RunningStatus && !row.IsDeleted)
            .Select(row => new { row.Sha256Hash, row.StorageUri }).SingleOrDefaultAsync(token);
        if (owner is null || consent is null || liveSource is null || liveSource.Sha256Hash != report.Sha256Hash ||
            liveSource.StorageUri != report.StorageUri) return null;
        var intent = store.ReadIntent(report.ReportId, consent);
        if (!store.IsCurrent(intent, report.ReportId, report.UploadedBy, owner.Value, report.Sha256Hash)) return null;
        var mode = modeOverride ?? intent.Mode;
        if (mode != intent.Mode && !(mode == "text" && intent.AllowTextFallback)) return null;
        await using (var original = File.OpenRead(paths.Resolve(report.StorageUri)))
            if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(original, token)), intent.UploadSha,
                StringComparison.OrdinalIgnoreCase)) return null;

        var (_, publication) = await source.ReadForBackgroundAsync(report.ReportId, report.UploadedBy, token);
        if (publication?.Directory is not { } directory ||
            DevAiParseService.Prepare(report.ReportId, report.UploadedBy, publication) is not { } text) return null;
        var verified = await store.OpenSealedAsync(report.ReportId, publication.AttemptId, directory, token);
        if (!verified.Manifest.AsSpan().SequenceEqual(publication.Manifest) ||
            !verified.PrivateRecord.AsSpan().SequenceEqual(publication.PrivateRecord)) return null;

        var input = BuildInput(mode, text.Input.Text, verified.Pages);
        if (await ReadReviewerVersionAsync(report.UploadedBy, token) != owner ||
            !await db.ClinicalReports.AsNoTracking().AnyAsync(row => row.ReportId == report.ReportId &&
                row.UploadedBy == report.UploadedBy && !row.IsDeleted &&
                row.ProcessingStatus == AutoAiStore.RunningStatus && row.Sha256Hash == report.Sha256Hash &&
                row.StorageUri == report.StorageUri &&
                !db.ExceptionQueues.Any(item => item.ReportId == row.ReportId && item.Status != "RESOLVED"), token))
            return null;
        var binding = text.Binding with
        {
            Mode = mode, ContentSha256 = OpenAiResponsesClient.PayloadDigest(input), Model = model,
            PromptVersion = OpenAiResponsesClient.PromptVersion, SchemaVersion = OpenAiResponsesClient.SchemaVersion
        };
        return new(intent, publication, input, binding, text, mode);
    }

    private Task<long?> ReadReviewerVersionAsync(long owner, CancellationToken token) =>
        db.UserAccounts.AsNoTracking().Where(row => row.UserId == owner &&
                row.IsActive && row.EmailVerifiedAt != null && row.Email != null &&
                (row.Role.RoleCode == "MEDICAL_REVIEWER" ||
                 (row.SecondaryRole != null && row.SecondaryRole.RoleCode == "MEDICAL_REVIEWER")))
            .Select(row => (long?)row.AuthVersion).SingleOrDefaultAsync(token);

    internal static AiParseInput BuildInput(string mode, IReadOnlyList<AiTextEvidence> text, byte[][] png)
    {
        var images = mode == "text" ? Array.Empty<AiPngEvidence>() : png.Select((page, index) =>
            new AiPngEvidence(FormattableString.Invariant($"P{index + 1}"), index + 1, page)).ToArray();
        return new(mode == "image" ? [] : text, Array.AsReadOnly(images)) { ConfirmedSyntheticCase = true };
    }

    internal static bool CanFallback(AiParseError? error, bool allowed, string mode) =>
        error == AiParseError.ImageInputUnsupported && allowed && mode is "image" or "combined";

    private async Task<AiParseResult> SendOnceAsync(Prepared approved, Prepared latest, CancellationToken token)
    {
        var grant = new DevAiParseService.OneUseGrant(approved.Binding);
        if (!store.Enabled || approved.Intent.ExpiresAt <= clock.GetUtcNow() || !grant.TryConsume(latest.Binding) ||
            approved.Binding.ContentSha256 != OpenAiResponsesClient.PayloadDigest(approved.Input))
            return AiParseResult.Failure(AiParseError.Disabled);
        return await parser.ParseAsync(approved.Input, token,
            async (stage, cancellation) => await LogAsync(approved.Intent.CaseId, stage, cancellation));
    }

    private Task<StoredAiCandidate?> ReadCandidateAsync(ClinicalReport report, Prepared prepared, CancellationToken token) =>
        store.ReadCandidateAsync(report.ReportId, report.UploadedBy, new(prepared.Publication.Directory!,
            prepared.Publication.Version, prepared.Publication.AttemptId, prepared.Publication.Manifest, null), token);

    private bool IsSavedFor(StoredAiCandidate candidate, Prepared prepared) =>
        candidate.RequestedMode == prepared.Intent.Mode && candidate.PromptVersion == OpenAiResponsesClient.PromptVersion &&
        candidate.SchemaVersion == OpenAiResponsesClient.SchemaVersion && candidate.RequestedModel == options.Value.Model?.Trim() &&
        ((candidate.ActualMode == prepared.Mode && candidate.ContentSha256 == prepared.Binding.ContentSha256) ||
         (candidate.ActualMode == "text" && prepared.Intent.AllowTextFallback &&
          candidate.FallbackReason == "AI_IMAGE_INPUT_UNSUPPORTED" &&
          candidate.ContentSha256 == OpenAiResponsesClient.TextPayloadDigest(prepared.Text.Input.Text)));

    private static bool SamePublication(DevAiParseService.Binding a, DevAiParseService.Binding b) =>
        a with { Mode = b.Mode, ContentSha256 = b.ContentSha256 } == b;

    private static string Completion(StoredAiCandidate candidate) => candidate.FallbackReason is not null
        ? "AI_DONE_TEXT_FALLBACK" : "AI_DONE_" + candidate.ActualMode.ToUpperInvariant();

    private Task<bool> FailAsync(ClinicalReport report, string code, CancellationToken token) =>
        TransitionAsync(report, AutoAiStore.RunningStatus, "EXCEPTION", code, code, token);

    private async Task<bool> TransitionAsync(ClinicalReport report, string previous, string target, string logStatus,
        string? exception, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var reports = db.ClinicalReports.Where(row => row.ReportId == report.ReportId && !row.IsDeleted &&
            row.UploadedBy == report.UploadedBy && row.ProcessingStatus == previous);
        if (target == "PENDING_REVIEW" && logStatus != "AI_SKIPPED")
            reports = reports.Where(row => !db.ExceptionQueues.Any(item => item.ReportId == row.ReportId &&
                item.Status != "RESOLVED"));
        if (await reports.ExecuteUpdateAsync(update => update.SetProperty(row => row.ProcessingStatus, target), token) != 1)
            return false;
        db.ProcessingLogs.Add(new() { ReportId = report.ReportId, Status = logStatus, FinishedAt = DateTime.Now });
        if (exception is not null)
            db.ExceptionQueues.Add(new() { ReportId = report.ReportId, ExceptionCategory = exception,
                Description = ExceptionService.SafeDescription(exception), Status = "OPEN" });
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }

    private async Task<bool> LogAsync(long caseId, string status, CancellationToken token)
    {
        db.ProcessingLogs.Add(new() { ReportId = caseId, Status = status, FinishedAt = DateTime.Now });
        return await db.SaveChangesAsync(token) == 1;
    }

    private static bool ArtifactFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException or
        CryptographicException or MrnWorkflowException or ArgumentException;

    private static string ErrorCode(AiParseError? error) => error switch
    {
        AiParseError.Refusal => "AI_REFUSAL",
        AiParseError.Incomplete => "AI_INCOMPLETE",
        AiParseError.InvalidJson => "AI_INVALID_JSON",
        AiParseError.Timeout => "AI_TIMEOUT",
        AiParseError.Cancelled => Unknown,
        AiParseError.Disabled or AiParseError.InvalidInput => Blocked,
        _ => "AI_API_ERROR"
    };

    private sealed record Prepared(AiUploadIntent Intent, DevAiPublication Publication, AiParseInput Input,
        DevAiParseService.Binding Binding, DevAiParseService.PreparedText Text, string Mode);
}
