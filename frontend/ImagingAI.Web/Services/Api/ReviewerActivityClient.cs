using System.Globalization;
using System.Net;
using System.Text.Json;
using ImagingAI.Web.Models;
using Microsoft.JSInterop;

namespace ImagingAI.Web.Services.Api;

public sealed class ReviewerActivityClient(IJSRuntime js)
{
    public sealed record HistoryItem(long EventId, long ReportId, DateTime Time, string Action, string CaseState);
    public sealed record HistoryResponse(HistoryItem[] Items, HistoryStats Stats, bool HasMore);
    public sealed record AuditItem(long AuditId, long ReportId, long ActorId, DateTime Time, string Action, int? DataVersion);
    public sealed record AuditResponse(AuditItem[] Items, bool HasMore);
    private sealed record BrowserResponse(int Status, string Body);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public const string ApprovedAction = "REVIEW_APPROVED_FHIR_GENERATED";

    public async Task<HistoryResponse> HistoryAsync(HistoryRange range, CancellationToken token)
    {
        var key = range switch
        {
            HistoryRange.ThisWeek => "week", HistoryRange.ThisMonth => "month",
            HistoryRange.Last90Days => "last90Days", _ => throw new ArgumentOutOfRangeException(nameof(range))
        };
        var result = await ReadAsync<HistoryResponse>("/api/reviewer/history?range=" + key, token);
        if (result.Items is null || result.Stats is null || result.Items.Length > 200 ||
            result.Items.Any(row => row is not { EventId: > 0, ReportId: > 0 } || Describe(row.Action) is null ||
                string.IsNullOrWhiteSpace(row.CaseState)) ||
            result.Stats.Uploads < 0 || result.Stats.Reviews < 0 || result.Stats.Exceptions < 0 || result.Stats.Edits < 0)
            throw new InvalidDataException("Invalid history response.");
        return result;
    }

    public async Task<AuditResponse> AuditAsync(string range, CancellationToken token)
    {
        if (range is not ("all" or "last24Hours" or "last7Days")) throw new ArgumentOutOfRangeException(nameof(range));
        var result = await ReadAsync<AuditResponse>("/api/reviewer/audit?range=" + range, token);
        if (result.Items is null || result.Items.Length > 200 || result.Items.Any(row => !ValidAudit(row)) ||
            result.Items.Select(row => row.AuditId).Distinct().Count() != result.Items.Length)
            throw new InvalidDataException("Invalid audit response.");
        return result;
    }

    public async Task<AuditItem> DetailAsync(long id, CancellationToken token)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        var row = await ReadAsync<AuditItem>("/api/reviewer/audit/" + id.ToString(CultureInfo.InvariantCulture), token);
        if (!ValidAudit(row) || row.AuditId != id) throw new InvalidDataException("Invalid audit detail.");
        return row;
    }

    private static bool ValidAudit(AuditItem? row) =>
        row is { AuditId: > 0, ReportId: > 0, ActorId: > 0 } && row.Action != "UPLOADED" && Describe(row.Action) is not null;

    public static bool CanExport(HistoryItem history, AuditItem audit, ReviewerStructuredOutputClient.Summary output) =>
        history.CaseState == "COMPLETED" && history.Action == ApprovedAction && audit.Action == ApprovedAction &&
        history.EventId == audit.AuditId && history.ReportId == audit.ReportId &&
        output.ReportId == audit.ReportId && audit.DataVersion is > 0 && output.Version == audit.DataVersion &&
        output.Fhir is { SavedLocally: true, BasicBundleFormatValid: true };

    internal static (HistoryAction History, AuditKind Audit, string Note)? Describe(string action) => action switch
    {
        "UPLOADED" => (HistoryAction.Upload, AuditKind.Upload, "上傳病例"),
        ApprovedAction => (HistoryAction.Review, AuditKind.Review, "覆核完成，產生本機 FHIR JSON"),
        "REVIEW_DRAFT_SAVED" => (HistoryAction.Edit, AuditKind.Edit, "儲存覆核草稿"),
        "MRN_CORRECTION_SAVED" => (HistoryAction.Edit, AuditKind.Edit, "保存病歷號修正"),
        "REVIEW_RETURNED_TO_EXCEPTION" => (HistoryAction.Exception, AuditKind.Review, "退回異常佇列"),
        "MRN_REVALIDATION_PASSED" => (HistoryAction.Exception, AuditKind.Review, "病歷號重新驗證通過"),
        "MRN_REVALIDATION_FAILED" => (HistoryAction.Exception, AuditKind.Review, "病歷號重新驗證未通過"),
        "EXCEPTION_UNRESOLVABLE" => (HistoryAction.Unresolvable, AuditKind.Review, "標記無法處理"),
        _ => null
    };

    internal static bool SessionEnded(Exception error) =>
        error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    internal static bool IsReadFailure(Exception error) =>
        error is HttpRequestException or JSException or JsonException or InvalidDataException;

    private async Task<T> ReadAsync<T>(string path, CancellationToken token) where T : class
    {
        await using var module = await js.InvokeAsync<IJSObjectReference>("import", token, "./js/reviewerDashboard.js");
        var id = Guid.NewGuid().ToString("N");
        BrowserResponse response;
        try { response = await module.InvokeAsync<BrowserResponse>("read", token, id, path); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            try { await module.InvokeVoidAsync("cancel", id); }
            catch (JSDisconnectedException) { }
            throw;
        }
        token.ThrowIfCancellationRequested();
        if (response.Status != 200)
            throw new HttpRequestException("Reviewer activity request failed.", null, (HttpStatusCode)response.Status);
        return JsonSerializer.Deserialize<T>(response.Body ?? string.Empty, JsonOptions)
            ?? throw new InvalidDataException("Missing reviewer activity response.");
    }
}
