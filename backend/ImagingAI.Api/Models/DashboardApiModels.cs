namespace ImagingAI.Api.Models;

public sealed record ReviewerDashboardPageDto(
    IReadOnlyList<CaseOverviewItemDto> Items, string? NextCursor);

public sealed record DashboardStatsDto(
    int PendingReview,
    int OpenExceptions,
    int ExceptionCategoryCount,
    int ExceptionsAssignedToMe,
    int Processing,
    int ProcessingLocal,
    int ProcessingCloud,
    int WrittenToFhirToday);

public sealed record CaseOverviewItemDto(
    string CaseId,
    string MaskedMrn,
    string ReportType,
    DateTime UploadedAt,
    string Status,
    string StatusLabel,
    int StageIndex,
    string StageState,
    Dictionary<int, string> StageNotes,
    string? ExceptionId = null,
    string? ExceptionReason = null,
    Dictionary<int, string>? StageStates = null,
    bool ExceptionViewOnly = false);
