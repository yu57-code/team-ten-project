using System.Text.Json.Serialization;

namespace ImagingAI.Api.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReviewCaseStatus
{
    Processing,
    PendingReview,
    Exception,
    Completed,
    Duplicate,
    Closed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReviewFieldKind
{
    Text,
    Mono,
    Select,
    TextArea
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReviewSignificance
{
    Significant,
    Moderate,
    Normal,
    Procedure,
    Outcome,
    Undetermined
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReviewObservationFlag
{
    None,
    Normal,
    High,
    Low
}

public sealed class ReviewExtractedFieldDto
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string Value { get; set; } = string.Empty;
    public double? Confidence { get; init; }
    public string Hint { get; init; } = string.Empty;
    public IReadOnlyList<ReviewSourceCandidateDto> Sources { get; init; } = [];
    public bool HintPositive { get; init; }
    public ReviewFieldKind Kind { get; init; } = ReviewFieldKind.Text;
    public IReadOnlyList<string> Options { get; set; } = [];
    public int Rows { get; init; } = 2;
    public bool Wide => Kind == ReviewFieldKind.TextArea;
}

public sealed record ReviewSourceCandidateDto(string Source, int Page, string BlockId,
    IReadOnlyList<int> Bbox, double Confidence);

public sealed class ReviewImportantResultDto
{
    public required string Key { get; init; }
    public required string Title { get; set; }
    public required string Source { get; init; }
    public ReviewSignificance Significance { get; init; }
    public double? Confidence { get; init; }
    public bool Confirmed { get; set; }
    public bool Rejected { get; set; }
    public string? ReviewedTitle { get; set; }
    public string? OriginalTitle { get; set; }
    public bool EvidenceReviewed { get; set; }
    public string? SourceLineKey { get; init; }
    public int SourcePage { get; init; } = 1;
    public bool ProjectionOnly { get; init; }
    public string? MeasurementKey { get; init; }
    public string? EvidenceNote { get; init; }
    public string? ComparisonSourceKey { get; init; }
}

public sealed record ReviewObservationRowDto
{
    public bool Confirmed { get; set; }
    public bool Rejected { get; set; }
    public string? ReviewedValue { get; set; }
    public string? OriginalValue { get; set; }
    public string? Key { get; init; }
    public int? SourcePage { get; init; }
    public string? SourceLineKey { get; init; }
    public required string Item { get; init; }
    public required string Value { get; set; }
    public required string Unit { get; init; }
    public string ReferenceRange { get; init; } = "—";
    public ReviewObservationFlag Flag { get; init; }
    public bool CodeMapped { get; set; }
    public string? TestCode { get; init; }
    public string? CodingSystem { get; init; }
    public string? AiSourceNote { get; init; }
    public bool ProjectionOnly { get; init; }
    public string? MeasurementKey { get; init; }
}

public sealed record ReviewFhirCheckDto(string Resource, bool Passed, string Label);

public sealed record ReviewDocLineDto(
    string Text,
    string? Key = null,
    bool IsHeading = false,
    bool IsCenter = false,
    bool IsPlaceholder = false);

public sealed record ReviewDocPageDto(int Number, IReadOnlyList<ReviewDocLineDto> Lines);

public sealed record ReviewOcrSourceDto(int Page, string BlockId, IReadOnlyList<int> Bbox, string LineKey)
{
    internal string Text { get; init; } = string.Empty;
}
public sealed record ReviewOcrSourcesDto(IReadOnlyList<int> Pages, IReadOnlyList<ReviewOcrSourceDto> Blocks);

public sealed record ReviewAiSuggestionDto(string Label, string Text, IReadOnlyList<int> Pages, string SourceNote);

public sealed class CaseReviewDetailDto
{
    public string? PublicationVersion { get; init; }
    public string? FieldSourceVersion { get; init; }
    public Guid OcrAttemptId { get; init; }
    public required string CaseId { get; init; }
    public required string MaskedMrn { get; init; }
    public string ReportType { get; init; } = "心導管檢查報告";
    public DateTime UploadedAt { get; init; }
    public string BatchId { get; init; } = string.Empty;
    public int Version { get; set; } = 1;
    public ReviewCaseStatus Status { get; set; } = ReviewCaseStatus.PendingReview;
    public double? OcrQuality { get; init; }
    public int? MaskedCount { get; init; }
    public double? ReportTypeConfidence { get; init; }
    public double ConfidenceThreshold { get; set; } = 0.85;
    public List<ReviewDocPageDto> Pages { get; init; } = [];
    public List<ReviewExtractedFieldDto> RequiredFields { get; init; } = [];
    public List<ReviewImportantResultDto> ImportantResults { get; init; } = [];
    public List<ReviewObservationRowDto> Observations { get; init; } = [];
    public List<ReviewAiSuggestionDto> AiSuggestions { get; init; } = [];
    public Dictionary<string, ReviewOcrSourcesDto> OcrSources { get; init; } = new(StringComparer.Ordinal);
    public List<ReviewFhirCheckDto> FhirChecks { get; init; } = [];
    public string? FhirErrorTarget { get; set; }
    public string? FhirErrorMessage { get; set; }
    public DateTime? LastFhirSubmitAt { get; set; }
    public string Comment { get; set; } = string.Empty;
    public bool DraftSourceConflict { get; set; }
    public bool AggregateSummaryPending { get; set; }
    public string? ReviewedSummary { get; set; }
    public bool ReviewDraftVerified { get; set; }
    public string? DecisionApprovalBlock { get; set; }
    public IReadOnlyList<ReviewApprovalBlockDto> ApprovalBlocks { get; set; } = [];
    public Dictionary<string, ReviewOcrSourcesDto> ManualReviewFindingSources { get; } = new(StringComparer.Ordinal);
    internal Services.ReviewerMeasurementProjection? PressureEvidence { get; set; }
    internal Services.ReviewerOcrSourceIndex? SummaryEvidence { get; set; }
    internal string? OriginalAiSummary { get; set; }
    internal bool DevelopmentManualReview { get; set; }
}

public sealed record SaveReviewRequest(CaseReviewDetailDto Detail, string ReviewerName);

public sealed record ReviewerSaveRequest(CaseReviewDetailDto Detail);

public sealed record ReturnReviewRequest(string Reason, string ReviewerName);

public sealed record ReviewerReturnRequest(string Reason, int ExpectedVersion, string PublicationVersion);

public sealed record ReviewApprovalBlockDto(string Code, string Message, string? FieldKey = null,
    string? RowKey = null, string? Item = null);

public sealed record ReviewOperationResponse(bool Succeeded, string Message)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DraftVersion { get; init; }
    public IReadOnlyList<ReviewApprovalBlockDto> ApprovalBlocks { get; init; } = [];
}

public sealed record StructuredFieldItemDto(string Label, string Value, bool IsManuallyEdited);

public sealed record ArchivedStructuredCaseDto(
    string CaseId,
    string MedicalRecordNumber,
    string ReportType,
    DateTime ArchivedAt,
    string ReviewedBy,
    bool IsFhirSynced,
    List<StructuredFieldItemDto> Fields,
    string FhirJson);

/// <summary>待覆核案件清單摘要（供側邊抽屜快速瀏覽與搜尋）。</summary>
public sealed record PendingReviewSummaryDto(
    string CaseId,
    string MaskedMrn,
    string ReportType,
    string? Specialty,
    DateTime UploadedAt,
    int? ResultCount,
    bool HasLowConfidence);
