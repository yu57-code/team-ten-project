using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImagingAI.Web.Models;
using ImagingAI.Web.Services.Interfaces;
using Microsoft.JSInterop;

namespace ImagingAI.Web.Services.Api;

public sealed class ApiCaseService(HttpClient http) : ICaseService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    internal sealed class ReviewerDashboard(IJSRuntime js, ILogger<ReviewerDashboard> logger)
    {
        internal sealed record Page(IReadOnlyList<CaseRecord> Items, string? NextCursor);
        private sealed record BrowserResponse(int Status, string Body);
        private sealed record CaseDetail(
            string CaseId, string MaskedMrn, string ReportType, DateTime UploadedAt,
            CaseStatus Status, string StatusLabel, int StageIndex, StageState StageState,
            Dictionary<int, string>? StageNotes, Dictionary<int, StageState>? StageStates,
            string? ExceptionId, string? ExceptionReason, bool ExceptionViewOnly)
        {
            public CaseRecord ToCase()
            {
                var record = new CaseRecord
                {
                    CaseId = CaseId, MaskedMrn = MaskedMrn, ReportType = ReportType, UploadedAt = UploadedAt,
                    Status = Status, StatusLabel = StatusLabel, StageIndex = StageIndex, StageState = StageState,
                    ExceptionId = ExceptionId, ExceptionReason = ExceptionReason, ExceptionViewOnly = ExceptionViewOnly
                };
                foreach (var (step, note) in StageNotes ?? []) record.StageNotes[step] = note;
                foreach (var (step, state) in StageStates ?? []) record.StageStates[step] = state;
                return record;
            }
        }

        internal Task<Page> GetPageAsync(string search, string filter, string? cursor, CancellationToken token)
        {
            var path = $"/api/dashboard/cases?search={Uri.EscapeDataString(search)}&filter={Uri.EscapeDataString(filter)}";
            if (cursor is not null) path += "&cursor=" + Uri.EscapeDataString(cursor);
            return ReadAsync<Page>(path, token);
        }

        internal Task<DashboardStats> GetStatsAsync(CancellationToken token) =>
            ReadAsync<DashboardStats>("/api/dashboard/stats", token);

        internal Task<IReadOnlyList<PendingReviewSummary>> GetReviewSummariesAsync(CancellationToken token) =>
            ReadAsync<IReadOnlyList<PendingReviewSummary>>("/api/ocr/reviews/pending-summaries", token);

        internal async Task<CaseReviewDetail?> GetReviewDetailAsync(string id, CancellationToken token)
        {
            try { return await ReadAsync<CaseReviewDetail>("/api/ocr/reviews/" + Uri.EscapeDataString(id), token); }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
        }

        internal Task<OperationResult> SaveReviewerDraftAsync(CaseReviewDetail detail, CancellationToken token) =>
            WriteReviewAsync(detail.CaseId, "draft", "PUT", new { detail }, token);

        internal Task<OperationResult> SubmitReviewerAsync(CaseReviewDetail detail, CancellationToken token) =>
            WriteReviewAsync(detail.CaseId, "submit", "POST", new { detail }, token);

        internal Task<OperationResult> ReturnReviewerAsync(CaseReviewDetail detail, string reason, CancellationToken token) =>
            WriteReviewAsync(detail.CaseId, "return", "POST", new
            {
                reason, expectedVersion = detail.Version, publicationVersion = detail.PublicationVersion ?? string.Empty
            }, token);

        internal async Task<CaseRecord?> GetCaseAsync(string id, CancellationToken token)
        {
            try
            {
                var detail = await ReadAsync<CaseDetail>("/api/dashboard/cases/" + Uri.EscapeDataString(id), token);
                if (!string.Equals(detail.CaseId, id, StringComparison.Ordinal))
                    throw new InvalidDataException("Dashboard returned another case.");
                return detail.ToCase();
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
        }

        private async Task<T> ReadAsync<T>(string path, CancellationToken token)
        {
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", token, "./js/reviewerDashboard.js");
            var id = Guid.NewGuid().ToString("N");
            BrowserResponse response;
            try
            {
                response = await module.InvokeAsync<BrowserResponse>("read", token, id, path);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try { await module.InvokeVoidAsync("cancel", id); }
                catch (JSDisconnectedException) { }
                throw;
            }
            if (response.Status != 200)
                throw new HttpRequestException("無法讀取病例總覽。", null, (HttpStatusCode)response.Status);
            return JsonSerializer.Deserialize<T>(response.Body, JsonOptions)
                ?? throw new InvalidDataException("Dashboard response is missing.");
        }

        private async Task<OperationResult> WriteReviewAsync<T>(string caseId, string action, string method,
            T request, CancellationToken token)
        {
            var id = Guid.NewGuid().ToString("N");
            var diagnostic = action is "draft" or "submit";
            var stage = "module-import";
            try
            {
                if (diagnostic) logger.LogInformation("ReviewDiag {Action} {DiagnosticId} started", action, id);
                await using var module = await js.InvokeAsync<IJSObjectReference>("import", token, "./js/reviewerDashboard.js");
                stage = "js-interop";
                BrowserResponse response;
                try { response = await module.InvokeAsync<BrowserResponse>("writeReview", token, id, caseId, action, method, request); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    try { await module.InvokeVoidAsync("cancel", id); }
                    catch (JSDisconnectedException) { }
                    throw;
                }
                if (diagnostic) logger.LogInformation("ReviewDiag {Action} {DiagnosticId} HTTP {Status}", action, id, response.Status);
                if (response.Status is 401 or 403)
                    return OperationResult.Fail("登入或安全驗證已失效，請重新登入後再試。");
                if (response.Status is not (200 or 409))
                    return OperationResult.Fail(response.Status switch
                    {
                        400 => "覆核請求格式不符（HTTP 400）。",
                        404 or 405 => $"覆核端點無法使用（HTTP {response.Status}）。",
                        503 => "覆核服務暫時無法處理（HTTP 503）。請先確認病例或草稿狀態。",
                        _ => $"覆核操作未取得成功回應（HTTP {response.Status}）。請先確認病例或草稿狀態。"
                    });
                stage = "response-json";
                var result = JsonSerializer.Deserialize<OperationResult>(response.Body, JsonOptions);
                if (diagnostic) logger.LogInformation("ReviewDiag {Action} {DiagnosticId} JSON parsed", action, id);
                return result is not null && !string.IsNullOrWhiteSpace(result.Message)
                    && result.Succeeded == (response.Status == 200)
                    ? result
                    : OperationResult.Fail($"覆核回應格式不符（HTTP {response.Status}）。請先確認病例或草稿狀態。");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is JSException or JsonException or InvalidDataException)
            {
                if (diagnostic) logger.LogWarning("ReviewDiag {Action} {DiagnosticId} {Stage} failed ({Type})",
                    action, id, stage, error.GetType().Name);
                return OperationResult.Fail("無法完成覆核操作，請重新載入病例後再試。");
            }
        }
    }

    public async Task<IReadOnlyList<CaseRecord>> GetCasesAsync()
    {
        var rows = new List<CaseRecord>();
        string? cursor = null;
        do
        {
            var url = cursor is null ? "api/dashboard/cases" : "api/dashboard/cases?cursor=" + Uri.EscapeDataString(cursor);
            var body = await http.GetFromJsonAsync<JsonElement>(url, JsonOptions);
            if (body.ValueKind == JsonValueKind.Array)
                return body.Deserialize<List<CaseRecord>>(JsonOptions) ?? throw new InvalidDataException();
            var page = body.Deserialize<ReviewerDashboard.Page>(JsonOptions) ?? throw new InvalidDataException();
            rows.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);
        return rows;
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
        var url = $"api/dashboard/stats?userName={Uri.EscapeDataString(currentUserName ?? string.Empty)}";
        return await http.GetFromJsonAsync<DashboardStats>(url, JsonOptions)
            ?? throw new InvalidDataException("Dashboard statistics response is missing.");
    }

    public async Task<IReadOnlyList<string>> GetPendingReviewIdsAsync()
    {
        var ids = await http.GetFromJsonAsync<List<string>>("api/ocr/reviews/pending-ids", JsonOptions);
        return ids ?? [];
    }

    public async Task<IReadOnlyList<PendingReviewSummary>> GetPendingReviewSummariesAsync()
    {
        try
        {
            var items = await http.GetFromJsonAsync<List<PendingReviewSummary>>("api/ocr/reviews/pending-summaries", JsonOptions);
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
        var items = await http.GetFromJsonAsync<List<ArchivedCaseViewModel>>("api/ocr/reviews/completed", JsonOptions);
        return items ?? [];
    }

    public async Task<IReadOnlyList<string>> GetReportTypesAsync()
    {
        try
        {
            var types = await http.GetFromJsonAsync<List<string>>("api/ocr/reviews/report-types", JsonOptions);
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
            ? "api/ocr/reviews/next"
            : $"api/ocr/reviews/{Uri.EscapeDataString(caseId)}";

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
            $"api/ocr/reviews/{Uri.EscapeDataString(detail.CaseId)}/draft",
            payload,
            JsonOptions);

        return await ReadOperationResultAsync(response);
    }

    public async Task<OperationResult> SubmitReviewAsync(CaseReviewDetail detail, string reviewer)
    {
        var payload = new { Detail = detail, ReviewerName = reviewer };
        using var response = await http.PostAsJsonAsync(
            $"api/ocr/reviews/{Uri.EscapeDataString(detail.CaseId)}/submit",
            payload,
            JsonOptions);

        return await ReadOperationResultAsync(response);
    }

    public async Task<OperationResult> ReturnToExceptionQueueAsync(string caseId, string reason, string reviewer)
    {
        var payload = new { Reason = reason, ReviewerName = reviewer };
        using var response = await http.PostAsJsonAsync(
            $"api/ocr/reviews/{Uri.EscapeDataString(caseId)}/return",
            payload,
            JsonOptions);

        return await ReadOperationResultAsync(response);
    }

    public async Task<string> ExportFhirBundleAsync(string caseId)
    {
        using var response = await http.GetAsync($"api/ocr/reviews/{Uri.EscapeDataString(caseId)}/fhir");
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
