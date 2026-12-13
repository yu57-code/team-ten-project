using System.Security.Cryptography;
using System.Text.Json;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

/// <summary>Projects existing processing evidence after the caller has scoped the report to its owner.</summary>
public sealed class ReviewerAiProgress(ImagingAiDbContext db, ReviewService review, IServiceProvider services)
{
    private const string RequestAuthorized = "AI_REQUEST_AUTHORIZED";
    private const string FallbackAuthorized = "AI_TEXT_FALLBACK_AUTHORIZED";
    private static readonly string[] RunBoundaries =
        ["UPLOADED", "OCR_PROCESSING", "DEID_PROCESSING", "MRN_DEID_PROCESSING", "FORMAL_MRN_QUEUED", "AI_QUEUED"];

    internal sealed record Snapshot(Dictionary<int, string> Notes, Dictionary<int, string> States);

    internal async Task<Snapshot> ReadAsync(long caseId, long owner, string status, CancellationToken token)
    {
        var store = services.GetService<AutoAiStore>();
        var logs = db.ProcessingLogs.AsNoTracking().Where(row => row.ReportId == caseId &&
            row.Report.UploadedBy == owner && !row.Report.IsDeleted);
        var events = await logs.Where(row =>
                !logs.Any(boundary => boundary.ProcessingLogId > row.ProcessingLogId && RunBoundaries.Contains(boundary.Status)) &&
                ((row.Status.StartsWith("AI_") && row.Status != AutoAiStore.ConsentStatus) ||
                    row.Status == DevAiParseService.Blocked))
            .OrderByDescending(row => row.ProcessingLogId).Select(row => row.Status).ToListAsync(token);
        var latest = events.FirstOrDefault();
        var completed = CompletionMode(latest) is not null;
        var authorized = events.Contains(RequestAuthorized);
        var localOnly = (status is "PENDING_REVIEW" or "COMPLETED" or "CLOSED") && events.Count == 0;
        var verifyPublication = (authorized || completed || localOnly || latest == "AI_SKIPPED") &&
            status is not ("UPLOADED" or "OCR_PROCESSING" or "DEID_PROCESSING" or "MRN_DEID_PROCESSING" or "DEID_FAILED");
        var publicationVerified = false;
        StoredAiCandidate? candidate = null;
        string? mode = null;

        try
        {
            if (verifyPublication && await review.ReadReviewerPublicationAsync(caseId, token,
                    forAi: status == AutoAiStore.RunningStatus) is { } publication)
            {
                using var manifest = JsonDocument.Parse(publication.Manifest);
                publicationVerified = ReviewService.ValidatePreviewManifest(manifest.RootElement, 1, "page_001.png") is not null;
                if (publicationVerified && completed && authorized && store is not null)
                {
                    var sealedPublication = await store.OpenSealedAsync(caseId, publication.OcrAttemptId, publication.Directory, token);
                    publicationVerified = sealedPublication.Manifest.AsSpan().SequenceEqual(publication.Manifest);
                    if (publicationVerified)
                        candidate = await store.ReadCandidateAsync(caseId, owner, publication, token);
                }
            }
            if (authorized && status == AutoAiStore.RunningStatus && latest == RequestAuthorized)
            {
                var reference = await logs.Where(row => row.Status == AutoAiStore.ConsentStatus)
                    .Select(row => row.ErrorMessage).SingleOrDefaultAsync(token);
                if (reference is not null && store is not null)
                {
                    var intent = store.ReadIntent(caseId, reference);
                    if (intent.CaseId == caseId && intent.Owner == owner && AutoAiStore.ValidMode(intent.Mode))
                        mode = intent.Mode;
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            CryptographicException or JsonException or KeyNotFoundException or FormatException or
            ArgumentException or InvalidOperationException or MrnWorkflowException)
        {
            // Artifact problems change the projection only.
        }

        return Project(status, events, publicationVerified, candidate, mode, store?.Enabled == true);
    }

    internal static Snapshot Project(string status, IReadOnlyList<string> events, bool publicationVerified,
        StoredAiCandidate? candidate, string? mode, bool enabled)
    {
        var result = new Snapshot([], []);
        void Set(int index, string state, string note)
        {
            result.States[index] = state;
            result.Notes[index] = note;
        }

        Set(2, "Todo", "等待個資安全檢查");
        Set(3, "Todo", "等待雲端 AI 解析");
        Set(4, "Todo", "等待結構化資料驗證");

        var latest = events.FirstOrDefault();
        var parseMode = CompletionMode(latest);
        var authorized = events.Contains(RequestAuthorized);
        if (authorized)
        {
            var verified = publicationVerified && (parseMode is null || candidate is not null);
            Set(2, verified ? "Done" : "Failed", verified
                ? "個資殘留檢查通過・該次雲端授權已驗證" : "個資安全檢查成果無法確認");
        }

        if (parseMode is not null && status != "DEID_FAILED")
        {
            var fallback = latest == "AI_DONE_TEXT_FALLBACK";
            var verified = authorized && publicationVerified && candidate is { Status: "VALIDATED" } &&
                candidate.ActualMode == parseMode && (fallback
                    ? events.Contains(FallbackAuthorized) && candidate.FallbackReason == "AI_IMAGE_INPUT_UNSUPPORTED" &&
                        candidate.RequestedMode is "image" or "combined"
                    : candidate.FallbackReason is null && candidate.RequestedMode == parseMode);
            Set(3, verified ? "Done" : "Failed", verified ? latest switch
            {
                "AI_DONE_COMBINED" => "GPT 圖文解析完成",
                "AI_DONE_IMAGE" => "GPT 純圖片解析完成",
                "AI_DONE_TEXT_FALLBACK" => "GPT 文字備援解析完成",
                _ => "GPT 純文字解析完成"
            } : "解析成果無法確認");
            Set(4, verified ? "Done" : "Failed", verified
                ? "自動驗證完成・AI 候選已保存" : "驗證成果無法確認");
        }
        else if (status == "DEID_FAILED")
            Set(2, "Failed", "個資安全檢查失敗");
        else if (latest == DevAiParseService.Blocked)
        {
            Set(2, "Failed", "個資安全檢查或雲端授權未通過");
            Set(3, authorized ? "Failed" : "Todo", authorized ? "解析成果無法確認" : "未執行 AI 解析");
            var validating = events.Contains("AI_SCHEMA_VALIDATING");
            Set(4, validating ? "Failed" : "Todo", validating ? "驗證成果無法確認" : "未執行結構化驗證");
        }
        else if (latest is "AI_INVALID_JSON" or "AI_SOURCE_CONFLICT" or "AI_CANDIDATE_SAVE_FAILED" or
            "AI_REFUSAL" or "AI_INCOMPLETE" or "AI_TIMEOUT" or "AI_API_ERROR" or "AI_REQUEST_OUTCOME_UNKNOWN")
        {
            var validationFailure = latest switch
            {
                "AI_INVALID_JSON" => "JSON Schema 驗證失敗",
                "AI_SOURCE_CONFLICT" => "來源驗證失敗",
                "AI_CANDIDATE_SAVE_FAILED" => "AI 候選保存失敗",
                _ => null
            };
            Set(3, "Failed", validationFailure is null ? ExceptionService.SafeDescription(latest) : "解析成果無法確認");
            Set(4, validationFailure is null ? "Todo" : "Failed", validationFailure ?? "未執行結構化驗證");
        }
        else if (latest == "AI_SKIPPED" || status is "PENDING_REVIEW" or "COMPLETED" or "CLOSED" or "DUPLICATE")
        {
            if (!authorized)
                Set(2, "Todo", publicationVerified ? "個資殘留檢查通過・未執行雲端授權" : "未執行雲端授權");
            Set(3, "Todo", enabled && latest != "AI_SKIPPED" ? "未執行 AI 解析" : "未執行 AI 解析・雲端 AI 未啟用");
            Set(4, "Todo", "未執行結構化驗證");
        }
        else if (status is AutoAiStore.QueuedStatus or AutoAiStore.RunningStatus or AutoAiStore.ValidatingStatus)
        {
            if (!authorized)
                Set(2, "Running", status == AutoAiStore.QueuedStatus
                    ? "正在確認去識別化與個資殘留檢查成果" : "正在驗證雲端請求授權");
            Set(3, "Waiting", "AI 解析排隊中");
            if (latest == "AI_IMAGE_INPUT_UNSUPPORTED")
                Set(2, "Running", "正在驗證文字備援的雲端請求授權");
            if (authorized)
                Set(3, "Running", latest == "AI_IMAGE_INPUT_UNSUPPORTED" ? "等待文字備援授權" :
                    events.Contains(FallbackAuthorized) ? "正在進行文字備援解析" : mode switch
                {
                    "combined" => "正在進行 GPT 圖文解析",
                    "image" => "正在進行純圖片解析",
                    "text" => "正在進行純文字解析",
                    _ => "正在進行 GPT 解析"
                });

            var verification = latest switch
            {
                "AI_SCHEMA_VALIDATING" => "正在驗證 JSON Schema",
                "AI_MAPPING" => "正在進行欄位映射與來源證據對照",
                "AI_SCHEMA_VALIDATED" => "JSON Schema 已驗證・正在確認來源",
                "AI_MAPPING_COMPLETE" => "欄位映射完成・正在確認候選",
                "AI_CANDIDATE_SAVING" => "正在保存 AI 候選成果",
                _ when status == AutoAiStore.ValidatingStatus => "正在進行結構化資料驗證",
                _ => null
            };
            if (verification is not null)
            {
                Set(3, "Running", "AI 回應已取得，候選確認中");
                Set(4, "Running", verification);
            }
        }

        return result;
    }

    private static string? CompletionMode(string? status) => status switch
    {
        "AI_DONE_COMBINED" => "combined",
        "AI_DONE_IMAGE" => "image",
        "AI_DONE_TEXT" or "AI_DONE_TEXT_FALLBACK" => "text",
        _ => null
    };
}
