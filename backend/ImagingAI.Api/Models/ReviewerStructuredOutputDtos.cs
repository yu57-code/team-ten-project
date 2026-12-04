using System.Text.Json;

namespace ImagingAI.Api.Models;

public sealed record ReviewerStructuredSummary(long ReportId, int Version, DateTime ArchivedAt,
    long ReviewerId, DateTime? ReviewedAt, string? ReportType, ReviewerFhirState Fhir,
    string MaskedMrn, string ReviewerDisplayName);

public sealed record ReviewerStructuredDetail(ReviewerStructuredSummary Summary, JsonElement Structured,
    ReviewerFhirState Fhir);

public sealed record ReviewerFhirState(bool SavedLocally, bool BasicBundleFormatValid,
    string TwCoreValidation, string ExternalSynchronization);
