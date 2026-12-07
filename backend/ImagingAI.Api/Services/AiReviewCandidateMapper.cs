using ImagingAI.Api.Models;

namespace ImagingAI.Api.Services;

internal sealed class AiReviewCandidateMapper
{
    internal AiReviewCandidate Map(AiReportOutput output, IReadOnlyDictionary<string, AiEvidenceLocation> evidence)
    {
        var observations = output.Observations.Select(row => new AiObservationCandidate(
            row.Item, row.Value, row.Unit, Resolve(row.SourceRefs, evidence))).ToArray();

        // A shared page may contain multiple readings. Only a shared source line can identify a conflict here.
        var conflictingRows = observations.SelectMany((row, index) => row.Evidence.Locations
                .Where(location => !location.IsImage && !string.IsNullOrWhiteSpace(location.LineKey) &&
                    !string.IsNullOrWhiteSpace(row.Item) && !string.IsNullOrWhiteSpace(row.Value))
                .Select(location => new { Index = index, Row = row,
                    Key = (location.Page, location.LineKey, row.Item!.Trim().ToUpperInvariant()) }))
            .GroupBy(entry => entry.Key)
            .Where(group => group.Select(entry => (entry.Row.Value!.Trim(), entry.Row.Unit?.Trim()))
                .Distinct().Skip(1).Any())
            .SelectMany(group => group.Select(entry => entry.Index))
            .ToHashSet();

        var crossMode = observations.SelectMany((row, index) => row.Evidence.Locations
                .Where(source => !string.IsNullOrWhiteSpace(row.Item) && !string.IsNullOrWhiteSpace(row.Value))
                .Select(source => new { Index = index, Row = row, Source = source }))
            .GroupBy(entry => (entry.Source.Page, entry.Row.Item!.Trim().ToUpperInvariant()))
            .Where(group => group.Any(text => !text.Source.IsImage && group.Any(image => image.Source.IsImage &&
                (image.Row.Value!.Trim(), image.Row.Unit?.Trim()) != (text.Row.Value!.Trim(), text.Row.Unit?.Trim()))))
            .SelectMany(group => group.Select(entry => entry.Index));
        conflictingRows.UnionWith(crossMode);

        foreach (var index in conflictingRows)
        {
            var row = observations[index];
            observations[index] = row with { Evidence = row.Evidence with
            {
                Issues = [.. row.Evidence.Issues, AiEvidenceIssue.ConflictingValues]
            } };
        }

        return new(output.ReportType, new(output.Summary, output.Conclusion), observations,
            output.KeyFindings.Select(row => new AiFindingCandidate(row.Text, Resolve(row.SourceRefs, evidence))).ToArray(),
            output.RequiresHumanReview);
    }

    private static AiCandidateEvidence Resolve(string[] references, IReadOnlyDictionary<string, AiEvidenceLocation> evidence)
    {
        var locations = new List<AiEvidenceLocation>();
        var issues = new List<AiEvidenceIssue>();
        foreach (var reference in references.Distinct(StringComparer.Ordinal))
        {
            if (evidence.TryGetValue(reference, out var location))
                locations.Add(location);
            else if (!issues.Contains(AiEvidenceIssue.UnknownReference))
                issues.Add(AiEvidenceIssue.UnknownReference);
        }

        if (locations.Count == 0) issues.Add(AiEvidenceIssue.MissingReference);
        return new(locations, issues);
    }
}
