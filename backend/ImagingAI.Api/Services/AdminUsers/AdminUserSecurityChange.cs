using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImagingAI.Api.Contracts.AdminUsers;

namespace ImagingAI.Api.Services.AdminUsers;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AdminUserSecurityChange(string Operation, string? DisplayName,
    string? PrimaryRoleCode, string? SecondaryRoleCode, string? Email, bool? IsActive)
{
    internal AdminUserSecurityChange? Normalize()
    {
        if (Operation == "USER_EDIT" && IsActive is null &&
            AdminUserContractValidation.AreRolesValid(new(PrimaryRoleCode, SecondaryRoleCode)) &&
            AdminUserContractValidation.TryNormalizeDisplayName(DisplayName, out var name) &&
            (Email is null || AdminUserContractValidation.IsEmailValid(Email.Trim())))
            return this with { DisplayName = name, Email = Email?.Trim() };

        if (DisplayName is null && PrimaryRoleCode is null && SecondaryRoleCode is null && Email is null &&
            (Operation == "USER_ACTIVE" && IsActive.HasValue || Operation == "USER_RESET_MFA" && IsActive is null))
            return this;
        return null;
    }

    internal string Digest(long userId, string etag) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { userId, etag, change = this })));
}
