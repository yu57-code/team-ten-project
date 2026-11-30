using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImagingAI.Web.Models;
using ImagingAI.Web.Services.Interfaces;
using ImagingAI.Web.Services.Mock;

namespace ImagingAI.Web.Services.Api;

public sealed class ApiCaseService(HttpClient http, MockCaseService mockFallback) : ICaseService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<IReadOnlyList<CaseRecord>> GetCasesAsync()
    {
        try
        {
            var items = await http.GetFromJsonAsync<List<CaseRecord>>("api/dashboard/cases", JsonOptions);
            if (items is not null)
            {
                return items;
            }
        }
        catch
        {
            // 後端暫未連線或端點尚未就緒時退回本地備援
        }

        return await mockFallback.GetCasesAsync();
    }

    public async Task<CaseRecord?> GetCaseProgressAsync(string caseId, CancellationToken token)
    {
        try
        {
            var result = await http.GetFromJsonAsync<CaseRecord>(
                $"api/dashboard/cases/{Uri.EscapeDataString(caseId)}", JsonOptions, token);
            return result?.CaseId == caseId ? result : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<DashboardStats> GetDashboardStatsAsync(string currentUserName)
    {
        try
        {
            var url = $"api/dashboard/stats?userName={Uri.EscapeDataString(currentUserName ?? string.Empty)}";
            var stats = await http.GetFromJsonAsync<DashboardStats>(url, JsonOptions);
            if (stats is not null)
            {
                return stats;
            }
        }
        catch
        {
            // 後端暫未連線或端點尚未就緒時退回本地備援
        }

        return await mockFallback.GetDashboardStatsAsync(currentUserName ?? string.Empty);
    }

    public async Task<IReadOnlyList<string>> GetPendingReviewIdsAsync()
    {
        var ids = await http.GetFromJsonAsync<List<string>>("api/reviews/pending-ids", JsonOptions);
        return ids ?? [];
    }

    public async Task<IReadOnlyList<PendingReviewSummary>> GetPendingReviewSummariesAsync()
    {
        try
        {
            var items = await http.GetFromJsonAsync<List<PendingReviewSummary>>("api/reviews/pending-summaries", JsonOptions);
            if (items is not null)
            {
                return items;
            }
        }
        catch
        {
            // 若後端尚未更新端點，退回以 pending-ids 組成基本摘要
        }

        var ids = await GetPendingReviewIdsAsync();
        return ids.Select(id => new PendingReviewSummary(id, "—", "待覆核病例", null, DateTime.Now, 0, false)).ToList();
    }

    public async Task<IReadOnlyList<ArchivedCaseViewModel>> GetCompletedStructuredCasesAsync()
    {
        var items = await http.GetFromJsonAsync<List<ArchivedCaseViewModel>>("api/reviews/completed", JsonOptions);
        return items ?? [];
    }

    public async Task<IReadOnlyList<string>> GetReportTypesAsync()
    {
        try
        {
            var types = await http.GetFromJsonAsync<List<string>>("api/reviews/report-types", JsonOptions);
            if (types is { Count: > 0 })
            {
                return types;
            }
        }
        catch
        {
            // 若後端暫時未連線則回傳基礎預設清單
        }

        return
        [
            "心導管檢查報告",
            "心臟超音波報告",
            "電腦斷層（CT）檢查報告",
            "胸部 X 光檢查報告"
        ];
    }

    public async Task<CaseReviewDetail?> GetReviewAsync(string? caseId)
    {
        var url = string.IsNullOrWhiteSpace(caseId)
            ? "api/reviews/next"
            : $"api/reviews/{Uri.EscapeDataString(caseId)}";

        using var response = await http.GetAsync(url);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CaseReviewDetail>(JsonOptions);
    }

    public async Task<OperationResult> SaveReviewDraftAsync(CaseReviewDetail detail, string reviewer)
    {
        var payload = new { Detail = detail, ReviewerName = reviewer };
        using var response = await http.PutAsJsonAsync(
            $"api/reviews/{Uri.EscapeDataString(detail.CaseId)}/draft",
            payload,
            JsonOptions);

        return await ReadOperationResultAsync(response);
    }

    public async Task<OperationResult> SubmitReviewAsync(CaseReviewDetail detail, string reviewer)
    {
        var payload = new { Detail = detail, ReviewerName = reviewer };
        using var response = await http.PostAsJsonAsync(
            $"api/reviews/{Uri.EscapeDataString(detail.CaseId)}/submit",
            payload,
            JsonOptions);

        return await ReadOperationResultAsync(response);
    }

    public async Task<OperationResult> ReturnToExceptionQueueAsync(string caseId, string reason, string reviewer)
    {
        var payload = new { Reason = reason, ReviewerName = reviewer };
        using var response = await http.PostAsJsonAsync(
            $"api/reviews/{Uri.EscapeDataString(caseId)}/return",
            payload,
            JsonOptions);

        return await ReadOperationResultAsync(response);
    }

    public async Task<string> ExportFhirBundleAsync(string caseId)
    {
        using var response = await http.GetAsync($"api/reviews/{Uri.EscapeDataString(caseId)}/fhir");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return "{}";
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<OperationResult> ReadOperationResultAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                var result = JsonSerializer.Deserialize<OperationResult>(raw, JsonOptions);
                if (result is not null && !string.IsNullOrWhiteSpace(result.Message))
                {
                    return result;
                }
            }
            catch
            {
                // 後端回傳非 JSON（例如 500 純文字例外堆疊），改取第一行核心錯誤訊息顯示
            }

            var firstLine = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? raw;
            if (firstLine.Length > 240) firstLine = firstLine[..240] + "...";
            return new OperationResult(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}：{firstLine}");
        }

        return new OperationResult(
            response.IsSuccessStatusCode,
            response.IsSuccessStatusCode ? "操作成功" : $"操作失敗（HTTP {(int)response.StatusCode}）");
    }
}
