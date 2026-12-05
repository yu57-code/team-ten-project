using System.Text.Json.Serialization;

namespace ImagingAI.Api.Contracts.AdminUsers;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AdminRoleAssignment(string? PrimaryRoleCode, string? SecondaryRoleCode);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AdminUserListQuery(
    string? Search = null, string? RoleCode = null, bool? IsActive = null, int Page = 1, int PageSize = 25);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateAdminUserRequest(
    string? Username, string? DisplayName, string? PrimaryRoleCode, string? SecondaryRoleCode, string? Email = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateAdminUserProfileRequest([property: JsonRequired] string? DisplayName);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetAdminUserActiveRequest([property: JsonRequired] bool IsActive);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplaceAdminUserRolesRequest(string? PrimaryRoleCode, string? SecondaryRoleCode);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplaceAdminUserEmailRequest(string? Email);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResetAdminUserMfaRequest(string? ReasonCode);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StartAdminUserPasswordResetRequest(string? ReasonCode);
