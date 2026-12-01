namespace ImagingAI.Api.Models;

public sealed record AuditEntryApiDto(
    string Id,
    DateTime Time,
    string Actor,
    string Kind,
    string ActionCode,
    string? CaseId,
    string Version,
    string Note,
    string BeforeJson,
    string AfterJson);

public sealed record HistoryRecordApiDto(
    DateTime Time,
    string Action,
    string CaseId,
    string Description,
    string CaseState);

public sealed record HistoryStatsApiDto(
    int Uploads,
    int Reviews,
    int Exceptions,
    int Edits);