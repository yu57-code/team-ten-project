using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models;
using Microsoft.Extensions.Options;

namespace ImagingAI.Api.Services;

internal sealed class DevAiParseService(IWebHostEnvironment environment, IOptionsMonitor<OpenAiOptions> options,
    IDevAiCaseSource source, AiParseService parser)
{
    internal const string Blocked = "CLOUD_UPLOAD_BLOCKED";
    private const string TextMode = "text";

    internal async Task<(int Status, string? Code, AiParseResult? Parsed)> ParseAsync(long caseId,
        ClaimsPrincipal principal, bool confirmSyntheticCase, Func<Task<bool>> revalidateSession, CancellationToken token)
    {
        if (!environment.IsDevelopment()) return (404, "not_found", null);
        if (principal.Identity?.IsAuthenticated != true) return (401, "unauthorized", null);
        if (MedicalReviewerAuthorization.GetActor(principal) is not { } actor) return (403, "forbidden", null);
        if (!options.CurrentValue.Enabled || !confirmSyntheticCase) return (409, Blocked, null);

        try
        {
            if (!await revalidateSession()) return (401, "unauthorized", null);
            var (owned, publication) = await source.ReadAsync(caseId, actor, token);
            if (!owned) return (404, "not_found", null);
            if (publication is null || Prepare(caseId, actor.UserId, publication) is not { } approved)
                return (409, Blocked, null);

            // This grant lives only in this request and is consumed before the HTTP client can send.
            var grant = new OneUseGrant(approved.Binding);
            var (stillOwned, current) = await source.ReadAsync(caseId, actor, token);
            if (!stillOwned) return (404, "not_found", null);
            if (current is null || Prepare(caseId, actor.UserId, current) is not { } latest)
                return (409, Blocked, null);
            if (!await revalidateSession()) return (401, "unauthorized", null);

            token.ThrowIfCancellationRequested();
            if (!environment.IsDevelopment() || !options.CurrentValue.Enabled || !grant.TryConsume(latest.Binding) ||
                approved.Binding.ContentSha256 != OpenAiResponsesClient.TextPayloadDigest(approved.Input.Text))
                return (409, Blocked, null);

            var parsed = await parser.ParseAsync(approved.Input, token);
            if (parsed.Report is { } report && ContainsKnownPii(ReportText(report), latest.NormalizedIdentifiers))
                return (422, "AI_CONTENT_CONFLICT", null);
            return parsed.Error switch
            {
                null => (200, null, parsed),
                AiParseError.Refusal => (422, "AI_REFUSAL", null),
                AiParseError.Incomplete => (422, "AI_INCOMPLETE", null),
                AiParseError.InvalidJson => (422, "AI_INVALID_JSON", null),
                AiParseError.Timeout => (504, "AI_TIMEOUT", null),
                AiParseError.Cancelled => (499, "AI_CANCELLED", null),
                AiParseError.Disabled or AiParseError.InvalidInput => (409, Blocked, null),
                AiParseError.MissingConfiguration => (503, "AI_CONFIGURATION_REQUIRED", null),
                _ => (502, "AI_API_ERROR", null)
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return (499, "AI_CANCELLED", null);
        }
        catch (Exception error) when (error is System.Data.Common.DbException or TimeoutException)
        {
            return (503, Blocked, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException or
            CryptographicException or MrnWorkflowException or ArgumentException)
        {
            return (409, Blocked, null);
        }
    }

    internal static PreparedText? Prepare(long caseId, long actorId, DevAiPublication publication)
    {
        var parts = publication.Version.Split('.');
        if (publication.AttemptId == Guid.Empty || string.IsNullOrWhiteSpace(publication.FieldSourceVersion) ||
            publication.MrnValidation is not ("MATCH" or "FORMALLY_REVALIDATED") ||
            parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var runId) || runId == Guid.Empty ||
            parts[1] != Convert.ToHexString(SHA256.HashData(publication.Manifest)))
            return null;

        using var manifest = JsonDocument.Parse(publication.Manifest);
        var root = manifest.RootElement;
        if (root.GetProperty("schema_version").GetString() != "deid_ocr/v1" ||
            root.GetProperty("deid_status").GetString() != "AUTO_REDACTED_PENDING_REVIEW" ||
            root.GetProperty("review_status").GetString() != "PENDING_REVIEW" ||
            root.GetProperty("cloud_upload_allowed").ValueKind != JsonValueKind.False ||
            !Verified(root.GetProperty("verification"), "all_pages_passed_automated_checks", "no_known_pii_across_pages"))
            return null;

        using var privateDocument = JsonDocument.Parse(publication.PrivateRecord);
        var privateRoot = privateDocument.RootElement;
        if (privateRoot.GetProperty("schema_version").GetString() != "deid_private_record/v1" ||
            !ChecksPass(privateRoot.GetProperty("cross_page_checks"), "all_pages_passed_automated_checks",
                "no_known_pii_across_pages", "no_known_pii_in_merged_json"))
            return null;

        var count = root.GetProperty("page_count").GetInt32();
        var pages = root.GetProperty("pages");
        var privatePages = privateRoot.GetProperty("pages");
        if (count < 1 || pages.GetArrayLength() != count || privatePages.GetArrayLength() != count) return null;
        var known = new List<string>(publication.KnownIdentifiers);
        for (var i = 0; i < count; i++)
        {
            var page = pages[i];
            var privatePage = privatePages[i];
            if (page.GetProperty("page").GetInt32() != i + 1 || privatePage.GetProperty("page").GetInt32() != i + 1 ||
                page.GetProperty("image_file").GetString() != "page_" + (i + 1).ToString("D3", CultureInfo.InvariantCulture) + ".png" ||
                !PageVerified(page.GetProperty("verification")) ||
                !PageVerified(privatePage.GetProperty("verification_report")))
                return null;

            known.AddRange(privatePage.GetProperty("mask_plan").GetProperty("known_values").EnumerateArray()
                .Select(item => item.GetProperty("value").GetString() ?? throw new InvalidDataException()));
        }

        var text = new List<AiTextEvidence>();
        var sourceIds = new HashSet<(int Page, string Id)>();
        var seenPages = new HashSet<int>();
        foreach (var block in root.GetProperty("blocks").EnumerateArray())
        {
            var page = block.GetProperty("page").GetInt32();
            var blockId = block.GetProperty("block_id").GetString();
            var value = block.GetProperty("text").GetString();
            if (page < 1 || page > count || string.IsNullOrWhiteSpace(blockId) || value is null ||
                !sourceIds.Add((page, blockId))) return null;
            if (string.IsNullOrWhiteSpace(value)) continue;
            seenPages.Add(page);
            text.Add(new("T" + (text.Count + 1).ToString(CultureInfo.InvariantCulture), page, blockId, value));
        }

        var identifiers = known.Select(NormalizeIdentifier).Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (text.Count == 0 || seenPages.Count != count || identifiers.Length == 0 ||
            ContainsKnownPii(text.Select(item => item.Text), identifiers))
            return null;

        var snapshot = Array.AsReadOnly(text.ToArray());
        var binding = new Binding(caseId, actorId, publication.AttemptId, publication.Version,
            publication.FieldSourceVersion, TextMode, OpenAiResponsesClient.TextPayloadDigest(snapshot),
            Convert.ToHexString(SHA256.HashData(publication.PrivateRecord)), ConfirmedSyntheticCase: true);
        return new(binding, new(snapshot, []) { ConfirmedSyntheticCase = binding.ConfirmedSyntheticCase }, identifiers);
    }

    private static bool PageVerified(JsonElement verification) => Verified(verification, "image_redaction_checks",
        "no_known_pii_in_reocr_text", "no_text_inside_masked_regions", "no_pii_detected_on_rescan");

    private static bool Verified(JsonElement verification, params string[] checks) =>
        verification.GetProperty("passed_automated_checks").ValueKind == JsonValueKind.True &&
        ChecksPass(verification.GetProperty("checks"), checks);

    private static bool ChecksPass(JsonElement checks, params string[] required)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in checks.EnumerateArray())
        {
            if (item.GetProperty("name").GetString() is not { Length: > 0 } name ||
                !names.Add(name) || item.GetProperty("passed").ValueKind != JsonValueKind.True)
                return false;
        }
        return required.All(names.Contains);
    }

    private static readonly Regex EmailOrNationalId = new(
        @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}|(?<![A-Z0-9])[A-Z][12][0-9]{8}(?![A-Z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static bool ContainsKnownPii(IEnumerable<string> values, IReadOnlyList<string> identifiers)
    {
        var joined = string.Join(' ', values);
        var normalized = NormalizeIdentifier(joined);
        return EmailOrNationalId.IsMatch(joined) ||
            identifiers.Any(identifier => normalized.Contains(identifier, StringComparison.Ordinal));
    }

    private static string NormalizeIdentifier(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormKC).ToUpperInvariant().EnumerateRunes()
            .Where(Rune.IsLetterOrDigit));

    internal static IEnumerable<string> ReportText(AiReportOutput report) =>
        new[] { report.ReportType, report.Summary, report.Conclusion }.OfType<string>()
            .Concat(report.Observations.SelectMany(row => new[] { row.Item, row.Value, row.Unit }.OfType<string>()))
            .Concat(report.KeyFindings.Select(row => row.Text));

    internal sealed record Binding(long CaseId, long ActorId, Guid AttemptId, string PublicationVersion,
        string FieldSourceVersion, string Mode, string ContentSha256, string PrivateVerificationSha256,
        bool ConfirmedSyntheticCase, string? Model = null, string? PromptVersion = null, string? SchemaVersion = null);

    internal sealed class OneUseGrant(Binding issued)
    {
        private Binding? unused = issued;

        internal bool TryConsume(Binding current) =>
            Interlocked.Exchange(ref unused, null) is { } granted && granted == current;
    }

    internal sealed record PreparedText(Binding Binding, AiParseInput Input, string[] NormalizedIdentifiers);
}
