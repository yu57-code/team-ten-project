using System.Text.Json;
using ImagingAI.Api.Models;
using Microsoft.Extensions.Options;

namespace ImagingAI.Api.Services;

internal sealed class AiParseService(
    OpenAiResponsesClient client, AiReviewCandidateMapper mapper, IOptions<OpenAiOptions> options)
{
    public async Task<AiParseResult> ParseAsync(AiParseInput input, CancellationToken token,
        Func<string, CancellationToken, Task>? onValidationStage = null)
    {
        if (token.IsCancellationRequested) return AiParseResult.Failure(AiParseError.Cancelled);
        if (!options.Value.Enabled) return AiParseResult.Failure(AiParseError.Disabled);
        if (!TryIndexEvidence(input, out var evidence)) return AiParseResult.Failure(AiParseError.InvalidInput);

        var (json, error, metadata) = await client.SendAsync(input, token);
        if (token.IsCancellationRequested) return AiParseResult.Failure(AiParseError.Cancelled);
        if (error is { } failure) return AiParseResult.Failure(failure);

        if (onValidationStage is not null) await onValidationStage("AI_SCHEMA_VALIDATING", token);
        var report = ReadReport(json!);
        if (report is null) return AiParseResult.Failure(AiParseError.InvalidJson);

        if (onValidationStage is not null) await onValidationStage("AI_MAPPING", token);
        var candidate = mapper.Map(report, evidence);
        return token.IsCancellationRequested
            ? AiParseResult.Failure(AiParseError.Cancelled)
            : new(candidate, null) { Report = report, Metadata = metadata };
    }

    private static bool TryIndexEvidence(AiParseInput input, out Dictionary<string, AiEvidenceLocation> evidence)
    {
        evidence = new(StringComparer.Ordinal);
        if (input is null || input.Text is null || input.Images is null ||
            (input.Text.Count == 0 && input.Images.Count == 0)) return false;

        foreach (var text in input.Text)
        {
            if (text is null || !ValidEvidenceId(text.Id) || text.Page <= 0 || string.IsNullOrWhiteSpace(text.Text) ||
                !evidence.TryAdd(text.Id, new(text.Id, text.Page, text.LineKey, IsImage: false)))
                return false;
        }

        foreach (var image in input.Images)
        {
            if (image is null || !ValidEvidenceId(image.Id) || image.Page <= 0 ||
                !image.Bytes.Span.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                !evidence.TryAdd(image.Id, new(image.Id, image.Page, null, IsImage: true)))
                return false;
        }

        return true;
    }

    private static bool ValidEvidenceId(string id) => id is { Length: > 0 and <= 80 } &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static AiReportOutput? ReadReport(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || HasDuplicateProperties(document.RootElement))
                return null;

            var report = document.RootElement.Deserialize<AiReportOutput>();
            return report is { RequiresHumanReview: true, Observations: not null, KeyFindings: not null } &&
                report.Observations.All(row => row is not null && ValidSourceRefs(row.SourceRefs)) &&
                report.KeyFindings.All(row => row is not null && !string.IsNullOrWhiteSpace(row.Text) &&
                    ValidSourceRefs(row.SourceRefs))
                ? report
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ValidSourceRefs(string[]? references) =>
        references is not null && references.All(reference => reference is not null);

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray().Any(HasDuplicateProperties);
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().Any(property => !seen.Add(property.Name) || HasDuplicateProperties(property.Value));
    }
}
