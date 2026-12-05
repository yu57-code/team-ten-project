using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.JSInterop;

namespace ImagingAI.Web.Services.Api;

public sealed class ReviewerStructuredOutputClient(IJSRuntime js)
{
    private const string Root = "/api/reviewer/structured-outputs";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public sealed record Summary(long ReportId, int Version, DateTime ArchivedAt,
        long ReviewerId, DateTime? ReviewedAt, string? ReportType, FhirState? Fhir = null,
        string? MaskedMrn = null, string? ReviewerDisplayName = null);
    public sealed record FhirState(bool SavedLocally, bool BasicBundleFormatValid,
        string TwCoreValidation, string ExternalSynchronization);
    public sealed record Detail(Summary Summary, JsonElement Structured, FhirState Fhir);
    private sealed record BrowserResponse(int Status, string Body);

    public async Task<IReadOnlyList<Summary>> ListAsync(CancellationToken token)
    {
        var rows = Deserialize<Summary[]>(await ReadAsync(Root, token));
        if (rows.Any(row => !IsValid(row)) || rows.Select(row => row.ReportId).Distinct().Count() != rows.Length)
            throw new InvalidDataException("Invalid structured output list.");
        return rows;
    }

    public Task<Detail> DetailAsync(Summary selected, CancellationToken token)
    {
        if (!IsValid(selected)) throw new InvalidDataException("Invalid structured output selection.");
        return ReadDetailAsync(selected.ReportId, selected.Version, token);
    }

    internal Task<Detail> ApprovedDetailAsync(long reportId, CancellationToken token) =>
        ReadDetailAsync(reportId, null, token);

    private async Task<Detail> ReadDetailAsync(long reportId, int? expectedVersion, CancellationToken token)
    {
        if (reportId <= 0) throw new InvalidDataException("Invalid structured output selection.");
        var result = Deserialize<Detail>(await ReadAsync(Root + "/" + reportId.ToString(CultureInfo.InvariantCulture), token));
        if (!IsValid(result.Summary) || result.Summary.ReportId != reportId ||
            (expectedVersion is int version && result.Summary.Version != version) || result.Fhir is null ||
            result.Structured.ValueKind != JsonValueKind.Object ||
            !result.Structured.TryGetProperty("reportId", out var id) ||
            id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var embeddedId) || embeddedId != reportId)
            throw new InvalidDataException("Structured output selection changed or is invalid.");
        return result;
    }

    public async Task<string?> FhirAsync(Detail detail, CancellationToken token)
    {
        if (!detail.Fhir.SavedLocally || !detail.Fhir.BasicBundleFormatValid) return null;
        var path = ReportPath(detail.Summary) + "/versions/" +
            detail.Summary.Version.ToString(CultureInfo.InvariantCulture) + "/fhir";
        var json = await ReadAsync(path, token);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("resourceType", out var resource) ||
            resource.ValueKind != JsonValueKind.String || resource.GetString() != "Bundle")
            throw new InvalidDataException("Invalid FHIR bundle response.");
        return json;
    }

    private static bool IsValid(Summary? summary) =>
        summary is { ReportId: > 0, Version: > 0, ReviewerId: > 0 };

    private static string ReportPath(Summary summary) => IsValid(summary)
        ? Root + "/" + summary.ReportId.ToString(CultureInfo.InvariantCulture)
        : throw new InvalidDataException("Invalid structured output selection.");

    private static T Deserialize<T>(string json) where T : class =>
        JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new InvalidDataException("Missing response.");

    private async Task<string> ReadAsync(string path, CancellationToken token)
    {
        await using var module = await js.InvokeAsync<IJSObjectReference>("import", token, "./js/reviewerDashboard.js");
        var requestId = Guid.NewGuid().ToString("N");
        BrowserResponse response;
        try { response = await module.InvokeAsync<BrowserResponse>("read", token, requestId, path); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            try { await module.InvokeVoidAsync("cancel", requestId); }
            catch (JSDisconnectedException) { }
            throw;
        }

        token.ThrowIfCancellationRequested();
        if (response.Status != 200)
            throw new HttpRequestException("Structured output request failed.", null, (HttpStatusCode)response.Status);
        return response.Body ?? throw new InvalidDataException("Missing response body.");
    }
}
