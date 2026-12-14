using System.Text.Json;
using ImagingAI.Web.Models;

namespace ImagingAI.Web.Services;

internal sealed class ReviewerSubmission
{
    internal const string StudyNumberRequired = "未辨識到檢查單號，請核對原始報告並補填。";
    private const string Saving = "正在儲存覆核資料……";
    private const string Verifying = "正在驗證資料版本與來源……";
    private const string Submitting = "正在送出審核並轉換 FHIR……";
    private const string ReloadFailed = "草稿已儲存，但無法重新載入覆核明細。請重試驗證或重新載入病例。";
    private const string DraftVersionInvalid = "草稿儲存回應的版本不符。請重新載入病例確認草稿後再試。";

    private sealed record PendingDraft(int Version, string Edits, bool RequiresWorkflow);

    private string? _savedEdits;
    private string? _savedLegacyEdits;
    private bool _savedUsesWorkflow;
    private PendingDraft? _pendingDraft;
    private bool _reloadRequired;

    public string? Progress { get; private set; }
    public string? Error { get; private set; }
    public bool IsBusy => Progress is not null;
    public bool NeedsVerification => _pendingDraft is not null || _reloadRequired;
    public bool ReloadRequired => _reloadRequired;

    public void Reset(CaseReviewDetail? detail)
    {
        _pendingDraft = null;
        _reloadRequired = false;
        Error = null;
        SetSaved(detail);
    }

    private void SetSaved(CaseReviewDetail? detail)
    {
        _savedUsesWorkflow = detail is not null && UsesWorkflow(detail);
        _savedEdits = detail is null ? null : CaptureEdits(detail, includeDecisions: true);
        _savedLegacyEdits = detail is null ? null : CaptureEdits(detail, includeDecisions: false);
    }

    public void ClearError() => Error = null;

    public static bool UsesWorkflow(CaseReviewDetail detail) => detail.AggregateSummaryPending ||
        detail.Observations.Count > 0 || detail.ImportantResults.Count > 0 ||
        !string.IsNullOrWhiteSpace(Summary(detail)) || !string.IsNullOrWhiteSpace(detail.Comment) ||
        detail.RequiredFields.Any(field => field.Key == "case_summary" &&
            field.Hint is "GPT 待人工確認" or "僅供草稿覆核，來源證據不足");

    public bool RequiresWorkflow(CaseReviewDetail detail) => _savedUsesWorkflow || UsesWorkflow(detail);

    public bool HasUnsavedChanges(CaseReviewDetail detail) => RequiresWorkflow(detail)
        ? _savedEdits != CaptureEdits(detail, includeDecisions: true)
        : _savedLegacyEdits != CaptureEdits(detail, includeDecisions: false);

    public static string Summary(CaseReviewDetail detail) =>
        detail.RequiredFields.FirstOrDefault(field => field.Key == "case_summary")?.Value ?? "";

    public static bool NeedsEvidenceReview(ImportantResult item) => item.ProjectionOnly && item.MeasurementKey is null;

    public IReadOnlyList<string> GetBlockers(CaseReviewDetail detail, bool formal)
    {
        var reasons = new List<string>();
        if (_reloadRequired) reasons.Add(DraftVersionInvalid);
        if (detail.DraftSourceConflict) reasons.Add("既有草稿來源無法核對，原草稿已保留。請依目前資料重新覆核並儲存草稿，再送出審核。");
        if (!detail.RequiredFields.Any(field => field.Key == "study_number" && !string.IsNullOrWhiteSpace(field.Value)))
            reasons.Add(StudyNumberRequired);

        var conflicts = detail.Observations.Where(row => !row.Rejected && row.MeasurementKey is not null)
            .GroupBy(row => row.MeasurementKey!).Where(group => group.Count() > 1).ToArray();
        var conflictKeys = conflicts.Select(group => group.Key).ToHashSet();
        if (conflicts.Length > 0)
            reasons.Add($"待裁決衝突（{conflicts.Length} 組）｜{string.Join("、", conflicts.Select(group => group.First().Item))}");

        var results = detail.ImportantResults.Where(item => !item.Rejected &&
            (item.MeasurementKey is null || !conflictKeys.Contains(item.MeasurementKey))).ToArray();
        const string emptyApproval = "尚無採用的檢查數值、重要結果或結論。";
        if (formal && !detail.ImportantResults.Any(item => !item.Rejected) &&
            !detail.Observations.Any(row => !row.Rejected) &&
            Summary(detail).Split('\n').All(line => line.Trim() is "" or "【GPT 摘要】" or "【原報告結論】"))
            reasons.Add(emptyApproval);
        var missingEvidence = results.Count(item => NeedsEvidenceReview(item) && !item.EvidenceReviewed);
        if (missingEvidence > 0)
            reasons.Add($"有 {missingEvidence} 筆重要結果須核對原文後勾選確認。");

        var workflow = formal && RequiresWorkflow(detail);
        var unconfirmedResults = results.Count(item => !item.Confirmed);
        if (unconfirmedResults > 0) reasons.Add($"有 {unconfirmedResults} 筆重要結果待確認。");
        var outdatedResults = results.Count(item => workflow && item.Confirmed && item.ReviewedTitle != item.Title);
        if (outdatedResults > 0) reasons.Add($"有 {outdatedResults} 筆重要結果須重新確認。請取消勾選後再勾選。");
        var unconfirmedRows = detail.Observations.Count(row => !row.Rejected &&
            (row.MeasurementKey is null || !conflictKeys.Contains(row.MeasurementKey)) &&
            (!row.Confirmed || workflow && row.ReviewedValue != row.Value));
        if (unconfirmedRows > 0) reasons.Add($"有 {unconfirmedRows} 筆檢查數值待確認。");

        if (workflow && detail.ReviewedSummary != Summary(detail))
            reasons.Add("請明確核對摘要／結論，留空時也須確認。");
        if (workflow && detail.ReviewDraftVerified && !NeedsVerification &&
            !HasUnsavedChanges(detail))
        {
            if (detail.ApprovalBlocks.Count > 0)
                reasons.AddRange(detail.ApprovalBlocks.Select(block => BlockMessage(detail, block))
                    .Where(reason => reason != emptyApproval || !reasons.Contains(emptyApproval)));
            else if (detail.DecisionApprovalBlock is { } approvalBlock)
                reasons.AddRange(approvalBlock.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(reason => !reasons.Contains(reason)));
        }

        return reasons;
    }

    private static string BlockMessage(CaseReviewDetail detail, ReviewApprovalBlock block)
    {
        if (block.FieldKey == "importantResults" && block.RowKey is { } key)
        {
            var position = detail.ImportantResults.FindIndex(item => item.Key == key);
            if (position >= 0) return $"重要結果第 {position + 1} 筆｜{block.Message}";
        }
        return block.Message;
    }

    private static string FailureMessage(CaseReviewDetail detail, OperationResult result) =>
        result.ApprovalBlocks.Count == 0 ? result.Message :
            string.Join('\n', result.ApprovalBlocks.Select(block => BlockMessage(detail, block)));

    public async Task<OperationResult?> RunAsync(CaseReviewDetail detail, bool submit,
        Func<CaseReviewDetail, CancellationToken, Task<OperationResult>> save,
        Func<string, CancellationToken, Task<CaseReviewDetail?>> reload,
        Func<CaseReviewDetail, CancellationToken, Task<OperationResult>> send,
        Action<CaseReviewDetail> acceptReloaded, Action render, CancellationToken token)
    {
        if (IsBusy || detail.Status != CaseStatus.PendingReview) return null;
        Error = null;
        if (_reloadRequired || submit && GetBlockers(detail, formal: true).Count > 0)
            return OperationResult.Fail("請先處理畫面列出的覆核條件。");

        void SetProgress(string value)
        {
            Progress = value;
            render();
        }

        try
        {
            var requiresWorkflow = detail.DraftSourceConflict || RequiresWorkflow(detail);
            var saveMessage = "已驗證覆核草稿。";
            if (_pendingDraft is null && (!submit || HasUnsavedChanges(detail) || requiresWorkflow && !detail.ReviewDraftVerified))
            {
                var edits = CaptureEdits(detail, requiresWorkflow);
                SetProgress(Saving);
                var result = await save(detail, token);
                if (!result.Succeeded) return Fail(FailureMessage(detail, result));
                if (result.DraftVersion is not { } version || (long)version != (long)detail.Version + 1)
                {
                    _reloadRequired = true;
                    return OperationResult.Fail(DraftVersionInvalid);
                }

                _pendingDraft = new(version, edits, requiresWorkflow);
                saveMessage = result.Message;
            }

            if (_pendingDraft is { } pending)
            {
                SetProgress(Verifying);
                var refreshed = await reload(detail.CaseId, token);
                if (refreshed is null) return Fail(ReloadFailed);
                if (refreshed.CaseId != detail.CaseId || refreshed.Status != CaseStatus.PendingReview ||
                    refreshed.Version != pending.Version)
                    return Fail("重新載入的病例狀態或草稿版本與本次儲存不符。請重新載入病例確認。");
                if (refreshed.DraftSourceConflict)
                    return Fail("既有草稿來源無法核對，原草稿與人工修正已保留，請先人工處理。");
                if (refreshed.PublicationVersion != detail.PublicationVersion ||
                    refreshed.FieldSourceVersion != detail.FieldSourceVersion ||
                    refreshed.OcrAttemptId != detail.OcrAttemptId)
                    return Fail("草稿來源與儲存時的發布、欄位來源或 OCR 版本不符。請重新載入病例確認。");
                if (pending.RequiresWorkflow && !refreshed.ReviewDraftVerified)
                    return Fail("重新載入的草稿尚未通過完整覆核驗證。請重新載入病例確認。");
                if (CaptureEdits(refreshed, pending.RequiresWorkflow) != pending.Edits)
                    return Fail("重新載入的草稿內容與本次覆核不符。人工修正已保留，請重新載入病例確認。");

                detail = refreshed;
                SetSaved(refreshed);
                _pendingDraft = null;
                acceptReloaded(refreshed);
            }

            if (!submit) return OperationResult.Ok(saveMessage);

            var blockers = GetBlockers(detail, formal: true);
            if (blockers.Count > 0) return OperationResult.Fail(string.Join(" ", blockers));

            token.ThrowIfCancellationRequested();
            SetProgress(Submitting);
            var approved = await send(detail, token);
            if (!approved.Succeeded) return Fail(FailureMessage(detail, approved));
            detail.Status = CaseStatus.Completed;
            return approved;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            return Fail("登入或安全驗證已失效，請重新登入後確認覆核狀態。");
        }
        catch (Exception error) when (error is HttpRequestException or Microsoft.JSInterop.JSException or JsonException or InvalidDataException)
        {
            return Fail(Progress switch
            {
                Verifying => ReloadFailed,
                Submitting => "未取得送審結果。請重新載入病例確認狀態，已儲存的草稿仍保留。",
                _ => "未取得草稿儲存結果。請重新載入病例確認狀態。"
            });
        }
        finally
        {
            Progress = null;
        }
    }

    private OperationResult Fail(string message)
    {
        Error = message;
        return OperationResult.Fail(message);
    }

    private static string CaptureEdits(CaseReviewDetail detail, bool includeDecisions) => JsonSerializer.Serialize(new
    {
        Fields = detail.RequiredFields.Select(field => new
        {
            field.Key,
            Value = field.Key == "study_number" && string.IsNullOrWhiteSpace(field.Value) ? "" : field.Value
        }),
        Results = detail.ImportantResults.Select(item => new
        {
            item.Key, item.Title, item.Confirmed, Rejected = includeDecisions && item.Rejected,
            ReviewedTitle = includeDecisions ? item.ReviewedTitle : null,
            EvidenceReviewed = includeDecisions && item.EvidenceReviewed
        }),
        Observations = detail.Observations.Select(row => new
        {
            row.Key, row.Item, row.Value, row.CodeMapped, row.Confirmed, row.Rejected, row.ReviewedValue
        }),
        ReviewedSummary = includeDecisions ? detail.ReviewedSummary : null,
        detail.Comment
    });
}
