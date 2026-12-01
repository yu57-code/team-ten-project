using System.Net.Http.Json;
using ImagingAI.Web.Models;
using ImagingAI.Web.Services.Interfaces;

namespace ImagingAI.Web.Services.Api;

public sealed class ApiAuditService(HttpClient http) : IAuditService
{
    private sealed record AuditEntryDto(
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

    private sealed record HistoryRecordDto(
        DateTime Time,
        string Action,
        string CaseId,
        string Description,
        string CaseState);

    private sealed record HistoryStatsDto(
        int Uploads,
        int Reviews,
        int Exceptions,
        int Edits);

    public DateTime Now => DateTime.Now;

    public async Task<IReadOnlyList<AuditEntry>> GetEntriesAsync(AuditQuery query)
    {
        var qs = new List<string>
        {
            $"caseRelatedOnly={query.CaseRelatedOnly.ToString().ToLowerInvariant()}",
            $"actor={Uri.EscapeDataString(query.Actor.ToString())}"
        };

        if (query.Since is { } since)
            qs.Add($"since={Uri.EscapeDataString(since.ToString("O"))}");
        if (!string.IsNullOrWhiteSpace(query.CurrentUserName))
            qs.Add($"currentUserName={Uri.EscapeDataString(query.CurrentUserName)}");
        if (query.Kind is { } kind)
            qs.Add($"kind={Uri.EscapeDataString(kind.ToString())}");
        if (!string.IsNullOrWhiteSpace(query.CaseIdKeyword))
            qs.Add($"caseIdKeyword={Uri.EscapeDataString(query.CaseIdKeyword)}");

        var url = $"api/audit/entries?{string.Join("&", qs)}";
        var items = await http.GetFromJsonAsync<List<AuditEntryDto>>(url) ?? [];

        return items.Select(e => new AuditEntry(
            Id: e.Id,
            Time: e.Time,
            Actor: e.Actor,
            Kind: Enum.TryParse<AuditKind>(e.Kind, true, out var k) ? k : AuditKind.Maintenance,
            ActionCode: e.ActionCode,
            CaseId: e.CaseId,
            Version: e.Version,
            Note: e.Note,
            BeforeJson: e.BeforeJson,
            AfterJson: e.AfterJson)).ToList();
    }

    public async Task<IReadOnlyList<HistoryRecord>> GetHistoryAsync(string userName)
    {
        var url = $"api/audit/history?userName={Uri.EscapeDataString(userName ?? string.Empty)}";
        var items = await http.GetFromJsonAsync<List<HistoryRecordDto>>(url) ?? [];

        return items.Select(r => new HistoryRecord(
            Time: r.Time,
            Action: Enum.TryParse<HistoryAction>(r.Action, true, out var act) ? act : HistoryAction.Edit,
            CaseId: r.CaseId,
            Description: r.Description,
            CaseState: Enum.TryParse<HistoryCaseState>(r.CaseState, true, out var st) ? st : HistoryCaseState.Processing)).ToList();
    }

    public async Task<HistoryStats> GetHistoryStatsAsync(string userName, HistoryRange range)
    {
        var url = $"api/audit/history/stats?userName={Uri.EscapeDataString(userName ?? string.Empty)}&range={range}";
        var dto = await http.GetFromJsonAsync<HistoryStatsDto>(url);
        return dto is null
            ? new HistoryStats(0, 0, 0, 0)
            : new HistoryStats(dto.Uploads, dto.Reviews, dto.Exceptions, dto.Edits);
    }
}