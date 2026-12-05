using System.Text.Json.Serialization;
using ImagingAI.Api.Contracts.AdminUsers;

namespace ImagingAI.Api.Services.AdminUsers;

internal interface IAdminUserReadStore
{
    Task<AdminUserListResponse> ListAsync(AdminUserListQuery query, CancellationToken cancellationToken);
    Task<AdminUserDetailResult?> GetAsync(long userId, CancellationToken cancellationToken);
    Task<AdminRoleListResponse> ListRolesAsync(CancellationToken cancellationToken);
}

internal sealed record AdminUserDetailResult(AdminUserDetail User, [property: JsonIgnore] long AuthVersion);
