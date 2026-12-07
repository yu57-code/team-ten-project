using System.Text.Json.Serialization;

namespace ImagingAI.Api.Models;

// A future caller must authorize the exact de-identified payload before supplying it here.
internal sealed record AiParseInput(IReadOnlyList<AiTextEvidence> Text, IReadOnlyList<AiPngEvidence> Images)
{
    internal bool ConfirmedSyntheticCase { get; init; }
}

internal sealed record AiTextEvidence(string Id, int Page, string? LineKey, string Text);

internal sealed record AiPngEvidence(string Id, int Page, ReadOnlyMemory<byte> Bytes);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AiReportOutput
{
    [JsonPropertyName("report_type")] public required string? ReportType { get; init; }
    [JsonPropertyName("summary")] public required string? Summary { get; init; }
    [JsonPropertyName("observations")] public required AiObservationOutput[] Observations { get; init; }
    [JsonPropertyName("key_findings")] public required AiFindingOutput[] KeyFindings { get; init; }
    [JsonPropertyName("conclusion")] public required string? Conclusion { get; init; }
    [JsonPropertyName("requires_human_review")] public required bool RequiresHumanReview { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AiObservationOutput
{
    [JsonPropertyName("item")] public required string? Item { get; init; }
    [JsonPropertyName("value")] public required string? Value { get; init; }
    [JsonPropertyName("unit")] public required string? Unit { get; init; }
    [JsonPropertyName("source_refs")] public required string[] SourceRefs { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AiFindingOutput
{
    [JsonPropertyName("text")] public required string Text { get; init; }
    [JsonPropertyName("source_refs")] public required string[] SourceRefs { get; init; }
}

internal enum AiParseError
{
    Disabled,
    MissingConfiguration,
    InvalidInput,
    Refusal,
    ApiError,
    Timeout,
    Incomplete,
    InvalidJson,
    ImageInputUnsupported,
    Cancelled
}

internal enum AiEvidenceIssue
{
    MissingReference,
    UnknownReference,
    ConflictingValues
}

internal sealed record AiParseResult(AiReviewCandidate? Candidate, AiParseError? Error)
{
    internal AiReportOutput? Report { get; init; }
    internal AiResponseMetadata? Metadata { get; init; }

    public static AiParseResult Failure(AiParseError error) => new(null, error);
}

internal sealed record AiResponseMetadata(string? Model, int? InputTokens, int? OutputTokens, int? TotalTokens);

internal sealed record AiReviewCandidate(string? ReportType, AiCaseSummaryCandidate CaseSummary,
    IReadOnlyList<AiObservationCandidate> Observations, IReadOnlyList<AiFindingCandidate> ImportantResults,
    bool RequiresHumanReview);

internal sealed record AiCaseSummaryCandidate(string? Summary, string? Conclusion);

internal sealed record AiObservationCandidate(string? Item, string? Value, string? Unit, AiCandidateEvidence Evidence);

internal sealed record AiFindingCandidate(string Text, AiCandidateEvidence Evidence);

internal sealed record AiCandidateEvidence(IReadOnlyList<AiEvidenceLocation> Locations, IReadOnlyList<AiEvidenceIssue> Issues);

internal sealed record AiEvidenceLocation(string Id, int Page, string? LineKey, bool IsImage);
