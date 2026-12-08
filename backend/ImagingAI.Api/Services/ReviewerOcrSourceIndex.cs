using ImagingAI.Api.Models;

namespace ImagingAI.Api.Services;

internal sealed class ReviewerOcrSourceIndex(string publicationVersion, Guid ocrAttemptId,
    IReadOnlyDictionary<(int Page, string BlockId), ReviewOcrSourceDto> blocks)
{
    public IEnumerable<ReviewOcrSourceDto> Blocks => blocks.Values;

    public bool Matches(CaseReviewDetailDto detail) =>
        ocrAttemptId != Guid.Empty && detail.OcrAttemptId == ocrAttemptId && detail.PublicationVersion == publicationVersion;

    public IReadOnlyList<ReviewOcrSourceDto> Resolve(AiCandidateEvidence evidence, bool includeConflictingValues = false) =>
        evidence.Issues.Any(issue => !includeConflictingValues || issue != AiEvidenceIssue.ConflictingValues) ? [] : evidence.Locations
            .Where(location => !location.IsImage && location.LineKey is not null)
            .Select(location => blocks.GetValueOrDefault((location.Page, location.LineKey!)))
            .OfType<ReviewOcrSourceDto>()
            .DistinctBy(block => (block.Page, block.BlockId))
            .OrderBy(block => block.Page).ThenBy(block => block.Bbox[1]).ThenBy(block => block.Bbox[0])
            .ToArray();
}
