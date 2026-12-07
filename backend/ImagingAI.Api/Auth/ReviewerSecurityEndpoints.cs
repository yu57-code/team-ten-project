using ImagingAI.Api.Data;
using ImagingAI.Api.Controllers;
using ImagingAI.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace ImagingAI.Api.Auth;

internal static class ReviewerSecurityEndpoints
{
    private const string CsrfPath = "/api/reviewer/csrf";

    internal static void MapReviewerSecurity(this IEndpointRouteBuilder endpoints)
    {
        MapRead(CsrfPath, (HttpContext context, ReviewerSessionAntiforgery csrf) =>
            {
                return context.Response.WriteAsJsonAsync(new { requestToken = csrf.Issue(context) },
                    cancellationToken: context.RequestAborted);
            });
        MapRead("/api/reviewer/uploads/report-types", async ([FromServices] ImagingAiDbContext db, CancellationToken token) =>
        {
            var catalog = await db.ReportTypes.AsNoTracking().Where(type => type.IsActive)
                .OrderBy(type => type.TypeCode).Select(type => type.TypeCode).ToListAsync(token);
            return UploadController.ProvisionalReportTypes.Concat(catalog).Distinct(StringComparer.Ordinal).ToArray();
        });
        MapRead("/api/reviewer/uploads/{reportId:long:min(1)}/status", ReadStatusAsync);

        void MapRead(string path, Delegate handler) => endpoints.MapGet(path, handler)
            .RequireAuthorization(MedicalReviewerAuthorization.PolicyName)
            .AddEndpointFilter(async (invocation, next) =>
            {
                var context = invocation.HttpContext;
                if (context.Request.Headers.ContainsKey("Origin") && !ReviewerSessionAntiforgery.HasSameOrigin(context))
                    return Results.Json(AuthRegistration.Problem(403, "forbidden"), statusCode: 403,
                        contentType: "application/problem+json");
                try
                {
                    return await next(invocation);
                }
                catch (Exception error) when (error is NpgsqlException or TimeoutException)
                {
                    return Results.Json(AuthRegistration.Problem(503, "case_store_unavailable"), statusCode: 503,
                        contentType: "application/problem+json");
                }
            })
            .WithMetadata(new ReviewerReadEndpoint(path));
    }

    private static async Task<IResult> ReadStatusAsync(long reportId, HttpContext context,
        [FromServices] ImagingAiDbContext db, [FromServices] ReviewerCaseScope scope, CancellationToken token)
    {
        if (MedicalReviewerAuthorization.GetActor(context.User) is not { } actor)
            return Results.Forbid();

        var row = await scope.Reports(db.ClinicalReports.AsNoTracking(), actor)
            .Where(report => report.ReportId == reportId)
            .Select(report => new { report.ProcessingStatus })
            .SingleOrDefaultAsync(token);
        if (row is null)
            return Results.NotFound(AuthRegistration.Problem(404, "not_found"));

        var (status, label, stageIndex, stageState) = DashboardService.MapPipelineProgress(row.ProcessingStatus);
        var logs = await db.ProcessingLogs.AsNoTracking().Where(log => log.ReportId == reportId &&
                (log.Status.StartsWith("AI_") || log.Status == DevAiParseService.Blocked))
            .OrderByDescending(log => log.ProcessingLogId).Select(log => log.Status).Take(24).ToListAsync(token);
        var (stageNotes, stageStates) = UploadAiProgress(row.ProcessingStatus, logs,
            context.RequestServices.GetService<AutoAiStore>()?.Enabled == true);
        return Results.Ok(new { status, statusLabel = label, stageIndex, stageState, stageNotes, stageStates });
    }

    internal static (Dictionary<int, string> Notes, Dictionary<int, string> States) UploadAiProgress(
        string status, IReadOnlyList<string> logs, bool enabled)
    {
        var notes = new Dictionary<int, string>();
        var states = new Dictionary<int, string>();
        void Set(int stage, string label, string state) { notes[stage] = label; states[stage] = state; }
        Set(2, "等待個資安全檢查", "Todo");
        Set(3, enabled ? "等待授權" : "雲端 AI 未啟用", "Todo");
        Set(4, "等待結構化資料驗證", "Todo");

        if (logs.FirstOrDefault(log => log.StartsWith("AI_DONE_", StringComparison.Ordinal)) is { } completed)
        {
            Set(2, "個資殘留檢查及雲端授權驗證通過", "Done");
            Set(3, completed switch
            {
                "AI_DONE_COMBINED" => "圖文雙軌解析完成",
                "AI_DONE_IMAGE" => "純圖片解析完成",
                "AI_DONE_TEXT_FALLBACK" => "純文字備援完成",
                _ => "純文字解析完成"
            }, "Done");
            Set(4, "結構化驗證完成，候選已保存", "Done");
        }
        else if (status is "PENDING_REVIEW" or "COMPLETED")
        {
            Set(2, enabled && !logs.Contains("AI_SKIPPED") ? "個資殘留檢查通過・雲端未授權" :
                "個資殘留檢查通過・雲端功能未啟用", "Done");
            Set(3, "已略過雲端解析", "Todo");
            Set(4, "未產生 AI 候選", "Todo");
        }
        else if (status == "DEID_FAILED")
            Set(2, "安全檢查失敗", "Failed");
        else if (status is AutoAiStore.QueuedStatus or AutoAiStore.RunningStatus)
        {
            var authorized = logs.Contains("AI_REQUEST_AUTHORIZED");
            Set(2, authorized ? "個資殘留檢查及雲端授權驗證通過" : "個資殘留檢查通過・雲端授權驗證中",
                authorized ? "Done" : "Running");
            Set(3, authorized ? "GPT 解析中" : "等待 AI 解析", authorized ? "Running" : "Waiting");
            if (logs.FirstOrDefault() is "AI_SCHEMA_VALIDATING" or "AI_MAPPING" or "AI_SCHEMA_VALIDATED" or
                "AI_MAPPING_COMPLETE" or "AI_CANDIDATE_SAVING")
            {
                Set(3, "GPT 回應已取得", "Done");
                Set(4, logs[0] switch
                {
                    "AI_CANDIDATE_SAVING" => "AI 候選保存中",
                    "AI_MAPPING_COMPLETE" => "Mapper 處理完成",
                    "AI_MAPPING" => "來源證據對照與 Mapper 處理中",
                    "AI_SCHEMA_VALIDATED" => "JSON Schema 已驗證",
                    _ => "JSON Schema 驗證中"
                }, "Running");
            }
        }
        else if (status == "EXCEPTION" && logs.FirstOrDefault() is { } error)
        {
            if (error == DevAiParseService.Blocked) Set(2, "安全檢查或雲端授權失敗", "Failed");
            else if (error is "AI_INVALID_JSON" or "AI_SOURCE_CONFLICT" or "AI_CANDIDATE_SAVE_FAILED")
            {
                Set(3, "GPT 回應已取得", "Done");
                Set(4, ExceptionService.SafeDescription(error), "Failed");
            }
            else if (error != AutoAiStore.ConsentStatus) Set(3, ExceptionService.SafeDescription(error), "Failed");
        }
        return (notes, states);
    }

    internal static bool IsAllowed(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ReviewerReadEndpoint>() is not { } endpoint)
            return false;

        var expectedPath = context.Request.RouteValues.TryGetValue("reportId", out var id)
            ? $"/api/reviewer/uploads/{id}/status"
            : endpoint.Path;
        if (context.Request.Path != expectedPath)
            return false;

        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private sealed record ReviewerReadEndpoint(string Path);
}
