using ImagingAI.Web.Models;
using ImagingAI.Web.Services.Interfaces;
using ImagingAI.Web.Services.Mock;

namespace ImagingAI.Web.Services.Api;

/// <summary>側邊選單徽章：向真實後端 API 查詢待覆核與未結案異常的即時筆數。</summary>
public sealed class ApiNavBadgeService(
    ICaseService caseService,
    IExceptionService exceptionService,
    MockDataStore mockStore) : INavBadgeService
{
    internal sealed class ReviewerDashboardBadges
    {
        internal DashboardStats? Stats { get; private set; }
        internal event Action? Changed;

        internal void Publish(DashboardStats? stats)
        {
            if (Equals(Stats, stats)) return;
            Stats = stats;
            Changed?.Invoke();
        }
    }

    public event Action? OnChange;

    public void NotifyStateChanged() => OnChange?.Invoke();

    public async Task<ReviewerNavCounts> GetReviewerCountsAsync()
    {
        var pendingCount = 0;
        var openExceptionCount = 0;

        try
        {
            var pendingIds = await caseService.GetPendingReviewIdsAsync();
            pendingCount = pendingIds.Count;
        }
        catch
        {
            // 若 API 暫時無法連線則維持 0，避免影響頁面渲染
        }

        try
        {
            var exceptions = await exceptionService.GetOpenExceptionsAsync();
            openExceptionCount = exceptions.Count(e =>
                e.Status is not (ExceptionStatus.Resolved or ExceptionStatus.Unresolvable));
        }
        catch
        {
            // 若 API 暫時無法連線則維持 0
        }

        return new ReviewerNavCounts(pendingCount, openExceptionCount);
    }

    public Task<AdminNavCounts> GetAdminCountsAsync()
    {
        lock (mockStore.Sync)
        {
            return Task.FromResult(new AdminNavCounts(
                mockStore.FailedTasks.Count(t => t.State == FailedTaskState.Failed)));
        }
    }
}
