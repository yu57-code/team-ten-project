using ImagingAI.Web.Models;

namespace ImagingAI.Web.Services.Interfaces;

/// <summary>提供側邊選單上的數字徽章（待覆核、異常佇列、失敗任務），並支援即時狀態更新通知。</summary>
public interface INavBadgeService
{
    event Action? OnChange;

    void NotifyStateChanged();

    Task<ReviewerNavCounts> GetReviewerCountsAsync();

    Task<AdminNavCounts> GetAdminCountsAsync();
}