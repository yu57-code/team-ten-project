using System.Diagnostics;
using System.Text.Json.Serialization;
using ImagingAI.Api.Services;

namespace ImagingAI.Api.Contracts.AdminUsers;

public static class AdminUserContractValidation
{
    public const int MaxSearchLength = 100;

    public static bool IsUsernameValid(string? username) =>
        username is { Length: >= 3 and <= 32 } &&
        username.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    public static bool TryNormalizeDisplayName(string? value, out string? normalized)
    {
        normalized = null;
        if (value is null)
            return true;
        if (value.Any(char.IsControl))
            return false;

        var trimmed = value.Trim();
        if (trimmed.Length > 100)
            return false;
        normalized = trimmed.Length == 0 ? null : trimmed;
        return true;
    }

    public static bool IsRoleCodeValid(string? code) => code is "SYSTEM_ADMIN" or "MEDICAL_REVIEWER";

    public static bool AreRolesValid(AdminRoleAssignment assignment) =>
        IsRoleCodeValid(assignment.PrimaryRoleCode) &&
        (assignment.SecondaryRoleCode is null ||
            (IsRoleCodeValid(assignment.SecondaryRoleCode) &&
             assignment.PrimaryRoleCode != assignment.SecondaryRoleCode));

    // Keep the accepted address spelling. PostgreSQL lower(email) determines uniqueness.
    public static bool IsEmailValid(string? email) => GmailSmtpOptions.Mailbox(email) is not null;

    public static bool TryGetPageOffset(AdminUserListQuery query, out int offset)
    {
        offset = 0;
        if (query.Page < 1 || query.PageSize is < 1 or > 100)
            return false;

        var candidate = ((long)query.Page - 1) * query.PageSize;
        if (candidate > int.MaxValue)
            return false;
        offset = (int)candidate;
        return true;
    }

    public static bool IsSearchValid(string? search) =>
        search is null || (search.Length <= MaxSearchLength && !search.Any(char.IsControl));

    public static bool IsUserIdValid(long userId) => userId > 0;

    public static bool IsResetReasonValid(string? reason) =>
        reason is "userRequest" or "suspectedCompromise" or "accountRecovery";

    public static bool IsValid(CreateAdminUserRequest request) =>
        IsUsernameValid(request.Username) && TryNormalizeDisplayName(request.DisplayName, out _) &&
        AreRolesValid(new(request.PrimaryRoleCode, request.SecondaryRoleCode));

    public static bool IsValid(UpdateAdminUserProfileRequest request) =>
        TryNormalizeDisplayName(request.DisplayName, out _);

    public static bool IsValid(ReplaceAdminUserRolesRequest request) =>
        AreRolesValid(new(request.PrimaryRoleCode, request.SecondaryRoleCode));

    public static bool IsValid(ReplaceAdminUserEmailRequest request) => IsEmailValid(request.Email);

    public static bool IsValid(ResetAdminUserMfaRequest request) => IsResetReasonValid(request.ReasonCode);

    public static bool IsValid(StartAdminUserPasswordResetRequest request) => IsResetReasonValid(request.ReasonCode);

    public static bool IsValid(AdminUserListQuery query) =>
        TryGetPageOffset(query, out _) && IsSearchValid(query.Search) &&
        (query.RoleCode is null || IsRoleCodeValid(query.RoleCode));

    public static AdminUserProblem? ValidateIfMatch(string? header)
    {
        if (header is null)
            return AdminUserProblem.Create(AdminUserError.IfMatchRequired);

        var tag = header.Trim(' ', '\t');
        if (tag.Length < 2 || tag[0] != '"' || tag[^1] != '"')
            return AdminUserProblem.Create(AdminUserError.InvalidIfMatch);

        foreach (var c in tag.AsSpan(1, tag.Length - 2))
        {
            if (c is < '!' or > '~' or '"')
                return AdminUserProblem.Create(AdminUserError.InvalidIfMatch);
        }

        return null;
    }
}

public enum AdminUserError
{
    InvalidRequest,
    InvalidEmail,
    InvalidIfMatch,
    Unauthenticated,
    Forbidden,
    InvalidAdminCsrf,
    StepUpPasswordRejected,
    StepUpCodeRejected,
    StepUpRestartRequired,
    ProtectedAccount,
    SelfAccountChange,
    AdministratorGate,
    LastEligibleAdministrator,
    ActivationNotReady,
    MfaResetNotReady,
    NotFound,
    Conflict,
    StaleVersion,
    IfMatchRequired,
    RateLimited,
    Unavailable
}

public sealed class AdminUserProblem
{
    public const string ContentType = "application/problem+json";

    private AdminUserProblem(int status, string code, string title,
        IReadOnlyDictionary<string, string[]>? errors)
    {
        Status = status;
        Code = code;
        Title = title;
        TraceId = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity
            ? activity.TraceId.ToHexString()
            : Guid.NewGuid().ToString("N");
        Errors = errors;
    }

    public string Type => "urn:imagingai:admin-users:" + Code;
    public string Title { get; }
    public int Status { get; }
    public string Code { get; }
    public string TraceId { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string[]>? Errors { get; }

    public static AdminUserProblem Create(AdminUserError error) => error switch
    {
        AdminUserError.InvalidRequest => new(400, "invalid_request", "Invalid request.", null),
        AdminUserError.InvalidEmail => new(400, "invalid_email", "Invalid request.",
            new Dictionary<string, string[]> { ["email"] = ["Enter a valid email address."] }),
        AdminUserError.InvalidIfMatch => new(400, "invalid_if_match", "Invalid If-Match header.", null),
        AdminUserError.Unauthenticated => new(401, "unauthenticated", "Authentication required.", null),
        AdminUserError.Forbidden => new(403, "forbidden", "Access denied.", null),
        AdminUserError.InvalidAdminCsrf => new(403, "invalid_admin_csrf", "The request origin or antiforgery token is invalid.", null),
        AdminUserError.StepUpPasswordRejected => new(403, "step_up_password_rejected", "The current administrator password was rejected.", null),
        AdminUserError.StepUpCodeRejected => new(403, "step_up_code_rejected", "The verification code is invalid or expired.", null),
        AdminUserError.StepUpRestartRequired => new(403, "step_up_restart_required", "Start a new verification for this operation.", null),
        AdminUserError.ProtectedAccount => new(403, "protected_account", "This service account is protected.", null),
        AdminUserError.SelfAccountChange => new(403, "self_account_change", "Your administrator access is protected.", null),
        AdminUserError.AdministratorGate => new(403, "administrator_gate", "Administrator changes are disabled.", null),
        AdminUserError.LastEligibleAdministrator => new(403, "last_eligible_administrator", "The last eligible administrator must retain access.", null),
        AdminUserError.ActivationNotReady => new(403, "activation_not_ready", "Account is not eligible for activation.", null),
        AdminUserError.MfaResetNotReady => new(403, "mfa_reset_not_ready", "Account is not eligible for MFA reset.", null),
        AdminUserError.NotFound => new(404, "not_found", "Resource not found.", null),
        AdminUserError.Conflict => new(409, "conflict", "The change conflicts with current state.", null),
        AdminUserError.StaleVersion => new(412, "stale_version", "The resource has changed.", null),
        AdminUserError.IfMatchRequired => new(428, "if_match_required", "If-Match header required.", null),
        AdminUserError.RateLimited => new(429, "rate_limited", "Too many requests.", null),
        AdminUserError.Unavailable => new(503, "unavailable", "The service is unavailable.", null),
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };
}
