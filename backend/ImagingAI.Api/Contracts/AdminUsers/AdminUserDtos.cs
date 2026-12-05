namespace ImagingAI.Api.Contracts.AdminUsers;

public sealed record AdminUserListResponse(
    IReadOnlyList<AdminUserSummary> Items, int Page, int PageSize, long TotalCount);

public record AdminUserSummary(
    long UserId, string Username, string? DisplayName, bool IsActive,
    AdminRole PrimaryRole, AdminRole? SecondaryRole, AdminEmailStatus Email,
    DateTimeOffset? LastLoginAt)
{
    public DateTimeOffset? LastLoginAt { get; } = LastLoginAt?.ToUniversalTime();
}

public sealed record AdminUserDetail(
    long UserId, string Username, string? DisplayName, bool IsActive,
    AdminRole PrimaryRole, AdminRole? SecondaryRole, AdminEmailStatus Email,
    DateTimeOffset? LastLoginAt, bool DevelopmentAdmitted, bool PasswordInitialized,
    bool IsProtectedServiceAccount)
    : AdminUserSummary(UserId, Username, DisplayName, IsActive, PrimaryRole, SecondaryRole, Email, LastLoginAt);

public sealed record AdminRoleListResponse(IReadOnlyList<AdminRole> Items);
public sealed record AdminRole(string Code, string DisplayName);

public sealed class AdminEmailStatus
{
    public const string AddressMask = "***@***";

    public AdminEmailStatus(bool isBound, DateTimeOffset? verifiedAt)
    {
        MaskedAddress = isBound ? AddressMask : null;
        VerifiedAt = isBound ? verifiedAt?.ToUniversalTime() : null;
        State = !isBound ? "unbound" : VerifiedAt.HasValue ? "verified" : "pendingVerification";
    }

    public string State { get; }
    public string? MaskedAddress { get; }
    public DateTimeOffset? VerifiedAt { get; }
}
