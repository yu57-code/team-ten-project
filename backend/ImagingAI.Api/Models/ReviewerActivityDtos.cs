namespace ImagingAI.Api.Models;

internal sealed record ReviewerHistoryItem
{
    public long EventId { get; init; }
    public long ReportId { get; init; }
    public DateTime Time { get; init; }
    public required string Action { get; init; }
    public required string CaseState { get; init; }
}
internal sealed record ReviewerHistoryStats(int Uploads, int Reviews, int Exceptions, int Edits);
internal sealed record ReviewerHistoryResponse(IReadOnlyList<ReviewerHistoryItem> Items,
    ReviewerHistoryStats Stats, bool HasMore);
internal sealed record ReviewerAuditItem
{
    public long AuditId { get; init; }
    public long ReportId { get; init; }
    public long ActorId { get; init; }
    public DateTime Time { get; init; }
    public required string Action { get; init; }
    public int? DataVersion { get; init; }
}
internal sealed record ReviewerAuditResponse(IReadOnlyList<ReviewerAuditItem> Items, bool HasMore);
