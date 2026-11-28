namespace ImagingAI.Web.Models;

public sealed record StructuredFieldItem(string Label, string Value, bool IsManuallyEdited);

public sealed record ArchivedCaseViewModel(
    string CaseId,
    string MedicalRecordNumber,
    string ReportType,
    DateTime ArchivedAt,
    string ReviewedBy,
    bool IsFhirSynced,
    List<StructuredFieldItem> Fields,
    string FhirJson);