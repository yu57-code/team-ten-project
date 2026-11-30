using System.Data;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services.AdminUsers;

internal sealed class EfAdminUserReadStore(ImagingAiDbContext db) : IAdminUserReadStore
{
    public async Task<AdminUserListResponse> ListAsync(AdminUserListQuery query, CancellationToken cancellationToken)
    {
        if (!AdminUserContractValidation.IsValid(query) ||
            !AdminUserContractValidation.TryGetPageOffset(query, out var offset))
        {
            throw new ArgumentException("Invalid admin user list query.", nameof(query));
        }

        var filtered = Filter(db, query);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);

        var totalCount = await filtered.LongCountAsync(cancellationToken);
        var rows = await PageQuery(filtered, offset, query.PageSize).ToListAsync(cancellationToken);
        await transaction.RollbackAsync(cancellationToken);

        return new(rows.Select(row => row.ToSummary()).ToArray(), query.Page, query.PageSize, totalCount);
    }

    public async Task<AdminUserDetailResult?> GetAsync(long userId, CancellationToken cancellationToken)
    {
        if (!AdminUserContractValidation.IsUserIdValid(userId))
            throw new ArgumentOutOfRangeException(nameof(userId));

        var row = await DetailQuery(db, userId).SingleOrDefaultAsync(cancellationToken);
        if (row is null)
            return null;

        var summary = row.Summary;
        var result = new AdminUserDetail(
            summary.UserId, summary.Username, summary.DisplayName, summary.IsActive,
            summary.PrimaryRole, summary.SecondaryRole, summary.EmailStatus, AsUtc(summary.LastLoginAt),
            row.DevelopmentAdmitted, row.PasswordInitialized,
            string.Equals(summary.Username, "dev_uploader", StringComparison.OrdinalIgnoreCase));
        return new(result, row.AuthVersion);
    }

    public async Task<AdminRoleListResponse> ListRolesAsync(CancellationToken cancellationToken) =>
        new(await RoleQuery(db).ToListAsync(cancellationToken));

    internal static IQueryable<UserAccount> Filter(ImagingAiDbContext db, AdminUserListQuery query)
    {
        var accounts = db.UserAccounts.AsNoTracking();
        if (!string.IsNullOrEmpty(query.Search))
        {
            var pattern = "%" + query.Search.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
            accounts = accounts.Where(user =>
                EF.Functions.Like(EF.Functions.Collate(user.Username, "C").ToLower(),
                    EF.Functions.Collate(pattern, "C").ToLower(), "!") ||
                (user.DisplayName != null && EF.Functions.Like(user.DisplayName, pattern, "!")));
        }

        if (query.RoleCode is { } roleCode)
            accounts = accounts.Where(user => user.Role.RoleCode == roleCode ||
                (user.SecondaryRole != null && user.SecondaryRole.RoleCode == roleCode));

        if (query.IsActive is { } active)
            accounts = accounts.Where(user => user.IsActive == active);

        return accounts;
    }

    internal static IQueryable<UserRow> PageQuery(IQueryable<UserAccount> filtered, int offset, int pageSize) =>
        filtered.OrderBy(user => EF.Functions.Collate(user.Username, "C").ToLower()).ThenBy(user => user.UserId)
            .Skip(offset).Take(pageSize)
            .Select(user => new UserRow(user.UserId, user.Username, user.DisplayName, user.IsActive,
                user.Role.RoleCode, user.Role.RoleName,
                user.SecondaryRole == null ? null : user.SecondaryRole.RoleCode,
                user.SecondaryRole == null ? null : user.SecondaryRole.RoleName,
                user.Email != null, user.EmailVerifiedAt, user.LastLoginAt));

    internal static IQueryable<DetailRow> DetailQuery(ImagingAiDbContext db, long userId) =>
        db.UserAccounts.AsNoTracking().Where(user => user.UserId == userId)
            .Select(user => new DetailRow(
                new UserRow(user.UserId, user.Username, user.DisplayName, user.IsActive,
                    user.Role.RoleCode, user.Role.RoleName,
                    user.SecondaryRole == null ? null : user.SecondaryRole.RoleCode,
                    user.SecondaryRole == null ? null : user.SecondaryRole.RoleName,
                    user.Email != null, user.EmailVerifiedAt, user.LastLoginAt),
                user.DevelopmentAdmitted, user.PasswordInitialized, user.AuthVersion));

    internal static IQueryable<AdminRole> RoleQuery(ImagingAiDbContext db) =>
        db.Roles.AsNoTracking().Where(role =>
                role.RoleCode == "SYSTEM_ADMIN" || role.RoleCode == "MEDICAL_REVIEWER")
            .OrderBy(role => EF.Functions.Collate(role.RoleCode, "C"))
            .Select(role => new AdminRole(role.RoleCode, role.RoleName));

    private static DateTimeOffset? AsUtc(DateTime? value) =>
        value is { } time ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null;

    internal sealed record UserRow(
        long UserId, string Username, string? DisplayName, bool IsActive,
        string PrimaryRoleCode, string PrimaryRoleName, string? SecondaryRoleCode, string? SecondaryRoleName,
        bool EmailBound, DateTime? EmailVerifiedAt, DateTime? LastLoginAt)
    {
        internal AdminRole PrimaryRole => new(PrimaryRoleCode, PrimaryRoleName);
        internal AdminRole? SecondaryRole => SecondaryRoleCode is null ? null : new(SecondaryRoleCode, SecondaryRoleName!);
        internal AdminEmailStatus EmailStatus => new(EmailBound, AsUtc(EmailVerifiedAt));

        internal AdminUserSummary ToSummary() =>
            new(UserId, Username, DisplayName, IsActive, PrimaryRole, SecondaryRole, EmailStatus, AsUtc(LastLoginAt));
    }

    internal sealed record DetailRow(UserRow Summary, bool DevelopmentAdmitted, bool PasswordInitialized, long AuthVersion);
}
