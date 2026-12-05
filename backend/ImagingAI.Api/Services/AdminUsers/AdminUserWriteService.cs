using System.Data;
using System.Data.Common;
using System.Security.Claims;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ImagingAI.Api.Services.AdminUsers;

internal sealed class AdminUserWriteService(ImagingAiDbContext database, AuthService auth,
    AuthSessionStore sessions, AdminSessionAntiforgery antiforgery, AdminUserEntityTag entityTag,
    IOptions<JsonOptions> json, ILogger<AdminUserWriteService> logger)
{
    internal sealed record Result(int Status, AdminUserProblem? Problem = null,
        Guid? OperationId = null, bool CommitUnknown = false);

    internal async Task<Result> UpdateDisplayNameAsync(HttpContext context, long targetUserId,
        UpdateAdminUserProfileRequest request) => await WriteAsync(context, targetUserId, request.DisplayName);

    internal async Task<Result> WriteAsync(HttpContext context, long targetUserId, string? name,
        AdminUserSecurityChange? security = null)
    {
        var cancellationToken = context.RequestAborted;
        if (!AuthRegistration.IsLocalHttps(context))
            return Reject(AdminUserError.Forbidden);

        var authentication = await context.AuthenticateAsync(AuthRegistration.Scheme);
        if (AuthRegistration.IsAccountStoreUnavailable(context))
            return Reject(AdminUserError.Unavailable);
        if (!authentication.Succeeded || authentication.Principal is not { } principal)
            return Reject(AdminUserError.Unauthenticated);
        if (!SystemAdminAuthorization.TryGetActor(principal, out var actorId))
            return Reject(AdminUserError.Forbidden);

        context.User = principal;
        if (!await antiforgery.ValidateAsync(context))
            return Reject(AdminUserError.InvalidAdminCsrf);
        var session = sessions.FindSession(principal.FindFirstValue(AuthRegistration.SessionClaim));
        if (session is null || session.UserId != actorId || session.ActiveRoleCode != "SYSTEM_ADMIN")
            return Reject(AdminUserError.Unauthenticated);

        var headers = context.Request.Headers.IfMatch;
        if (headers.Count > 1)
            return Reject(AdminUserError.InvalidIfMatch);
        if (AdminUserContractValidation.ValidateIfMatch(headers.Count == 0 ? null : headers[0]) is { } invalidTag)
            return new(invalidTag.Status, invalidTag);
        if (!AdminUserContractValidation.IsUserIdValid(targetUserId) ||
            !AdminUserContractValidation.TryNormalizeDisplayName(name, out var displayName))
            return Reject(AdminUserError.InvalidRequest);

        var operationId = Guid.NewGuid();
        var committing = false;
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted, cancellationToken);
            await database.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'", cancellationToken);
            // All application account-security writes must take this database-local lock first.
            await database.Database.ExecuteSqlRawAsync(
                "SELECT pg_catalog.pg_advisory_xact_lock(854, 863)", cancellationToken);
            await database.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT user_id FROM system.user_account
                WHERE user_id IN ({actorId}, {targetUserId})
                ORDER BY user_id FOR NO KEY UPDATE
                """, cancellationToken);

            var roleStatus = await auth.RevalidateSessionAsync(session, cancellationToken);
            if (roleStatus == Models.RoleConfirmationStatus.AccountStoreUnavailable)
                return Reject(AdminUserError.Unavailable);
            var actor = await EmailOtpService.ReadAccountAsync(database, actorId, cancellationToken);
            if (actor is not { IsEligible: true } || actor != session.OtpBinding ||
                roleStatus != Models.RoleConfirmationStatus.RoleConfirmed ||
                !actor.MatchesRoles(session.RoleCodes) ||
                !ReferenceEquals(sessions.FindSession(session.Id), session))
                return Reject(AdminUserError.Unauthenticated);

            var detail = await new EfAdminUserReadStore(database).GetAsync(targetUserId, cancellationToken);
            if (detail is null)
                return Reject(AdminUserError.NotFound);
            if (detail.User.IsProtectedServiceAccount)
                return Reject(AdminUserError.ProtectedAccount);

            var (_, currentTag) = AdminUserReadEndpoints.CreateRepresentation(detail, entityTag,
                json.Value.SerializerOptions);
            if (!string.Equals(currentTag, headers[0]!.Trim(' ', '\t'), StringComparison.Ordinal))
                return Reject(AdminUserError.StaleVersion);
            if (security is not null)
            {
                var staged = await StageSecurityChangeAsync(context, session, detail, security, currentTag,
                    operationId, cancellationToken);
                if (staged.Result is not null)
                    return staged.Result;
                if (!ReferenceEquals(sessions.FindSession(session.Id), session))
                    return Reject(AdminUserError.Unauthenticated);
                committing = true;
                await CommitThenCleanupAsync(() => transaction.CommitAsync(cancellationToken),
                    staged.Cleanup, logger, operationId);
                return new(204, OperationId: operationId);
            }
            if (string.Equals(detail.User.DisplayName, displayName, StringComparison.Ordinal))
                return new(204);

            var changed = await database.UserAccounts
                .Where(user => user.UserId == targetUserId && user.AuthVersion == detail.AuthVersion)
                .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.DisplayName, displayName),
                    cancellationToken);
            if (changed != 1)
                return Reject(AdminUserError.StaleVersion);

            await new AdminUserAuditWriter(database).AppendDisplayNameChangeAsync(actorId, targetUserId,
                operationId, cancellationToken);
            if (!ReferenceEquals(sessions.FindSession(session.Id), session))
                return Reject(AdminUserError.Unauthenticated);

            committing = true;
            await CommitThenCleanupAsync(() => transaction.CommitAsync(cancellationToken),
                cleanup: null, logger, operationId);
            return new(204, OperationId: operationId);
        }
        catch (PostgresException error) when (!committing && error.SqlState == PostgresErrorCodes.UniqueViolation &&
            error.ConstraintName == "ux_user_account_email_normalized")
        {
            return Reject(AdminUserError.Conflict);
        }
        catch (Exception error) when (committing || error is DbException or TimeoutException or DbUpdateException or InvalidOperationException)
        {
            logger.LogWarning("Account profile write unavailable. Operation {OperationId}. Commit uncertain: {CommitUnknown}",
                operationId, committing);
            return Reject(AdminUserError.Unavailable) with { OperationId = operationId, CommitUnknown = committing };
        }
    }

    private async Task<(Result? Result, Action? Cleanup)> StageSecurityChangeAsync(HttpContext context,
        AuthSessionStore.DevelopmentSession session, AdminUserDetailResult detail, AdminUserSecurityChange change,
        string currentTag, Guid operationId, CancellationToken token)
    {
        var id = detail.User.UserId;
        var account = await EmailOtpService.ReadInitializationAccountAsync(database, id, token);
        if (account is null || account.AuthVersion != detail.AuthVersion)
            return (Reject(AdminUserError.StaleVersion), null);

        var edit = change.Operation == "USER_EDIT";
        var primary = edit ? change.PrimaryRoleCode : account.PrimaryRole;
        var secondary = edit ? change.SecondaryRoleCode : account.SecondaryRole;
        var email = edit ? change.Email ?? account.Email : account.Email;
        var emailChanged = email != account.Email;
        var roleChanged = primary != account.PrimaryRole || secondary != account.SecondaryRole;
        var active = change.IsActive ?? account.Active;
        var reset = change.Operation == "USER_RESET_MFA";
        var legacy = auth.IsEligible(account.Username);
        if (reset && !account.CanResetMfa(legacy))
            return (Reject(AdminUserError.MfaResetNotReady), null);
        if (!account.Active && active && !account.IsEligibleForActivation(legacy))
            return (Reject(AdminUserError.ActivationNotReady), null);
        var admitted = change.Operation == "USER_ACTIVE" && !legacy ? active : account.DevelopmentAdmitted;
        var securityChanged = roleChanged || emailChanged || reset || active != account.Active ||
            admitted != account.DevelopmentAdmitted;
        if (!securityChanged && (!edit || detail.User.DisplayName == change.DisplayName))
            return (new(204), null);

        var hadAdmin = HasAdministrator(account.PrimaryRole, account.SecondaryRole);
        var hasAdmin = HasAdministrator(primary, secondary);
        if (session.UserId == id && (!active || hadAdmin && !hasAdmin))
            return (Reject(AdminUserError.SelfAccountChange), null);
        if (securityChanged && (hadAdmin || hasAdmin) &&
            !context.RequestServices.GetRequiredService<IConfiguration>()
                .GetValue<bool>("AdminUsers:EnableAdministratorChanges"))
            return (Reject(AdminUserError.AdministratorGate), null);

        long primaryId = 0;
        var secondaryId = account.SecondaryRoleId;
        if (edit)
        {
            var roles = await database.Roles.AsNoTracking()
                .Where(role => role.RoleCode == primary || role.RoleCode == secondary)
                .ToDictionaryAsync(role => role.RoleCode, role => role.RoleId, token);
            if (primary is null || !roles.TryGetValue(primary, out primaryId) ||
                secondary is not null && !roles.ContainsKey(secondary))
                return (Reject(AdminUserError.InvalidRequest), null);
            secondaryId = secondary is null ? null : roles[secondary];
        }

        var verified = emailChanged || reset ? null : account.VerifiedAt;
        var wasEligible = hadAdmin && auth.CanSignIn(account);
        var remainsEligible = hasAdmin && auth.CanSignIn(account with
        {
            Active = active, Email = email, VerifiedAt = verified, DevelopmentAdmitted = admitted,
            PrimaryRole = primary, SecondaryRole = secondary, SecondaryRoleId = secondaryId
        });
        var otherAdmins = 0;
        if (wasEligible && !remainsEligible)
        {
            foreach (var otherId in await database.UserAccounts.AsNoTracking().Where(user => user.UserId != id &&
                user.IsActive && (user.Role.RoleCode == "SYSTEM_ADMIN" ||
                    (user.SecondaryRole != null && user.SecondaryRole.RoleCode == "SYSTEM_ADMIN")))
                .Select(user => user.UserId).ToListAsync(token))
            {
                if (await EmailOtpService.ReadInitializationAccountAsync(database, otherId, token) is { } other &&
                    HasAdministrator(other.PrimaryRole, other.SecondaryRole) && auth.CanSignIn(other))
                {
                    otherAdmins = 1;
                    break;
                }
            }
        }
        if (!CanChangeSecurity(session.UserId, id, detail.User.IsProtectedServiceAccount,
                !active, hadAdmin && !hasAdmin, wasEligible, remainsEligible, otherAdmins))
            return (Reject(AdminUserError.LastEligibleAdministrator), null);

        var intents = context.RequestServices.GetRequiredService<AdminUserWriteEndpoints.CreateIntents>();
        var digest = change.Digest(id, currentTag);
        if (intents.Find(session.Id, digest) is not { Proof: not null } entry)
            return (Reject(AdminUserError.StepUpRestartRequired), null);
        var stepUp = context.RequestServices.GetRequiredService<AdminUserStepUpStore>();
        var proofStatus = await stepUp.ConsumeAsync(session, change.Operation, id, digest,
            intents.Take(session.Id, entry), token);
        if (proofStatus != EmailOtpStatus.Verified)
            return (Reject(proofStatus == EmailOtpStatus.Unavailable ? AdminUserError.Unavailable : AdminUserError.StepUpRestartRequired), null);

        var version = account.AuthVersion;
        if (securityChanged && !TryAdvanceVersion(account.AuthVersion, out version))
            return (Reject(AdminUserError.Conflict), null);
        var rows = database.UserAccounts.Where(user => user.UserId == id && user.AuthVersion == account.AuthVersion);
        int updated;
        if (edit)
        {
            updated = await rows.ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.DisplayName, change.DisplayName)
                .SetProperty(user => user.RoleId, primaryId)
                .SetProperty(user => user.SecondaryRoleId, secondaryId)
                .SetProperty(user => user.Email, email)
                .SetProperty(user => user.EmailVerifiedAt, verified)
                .SetProperty(user => user.AuthVersion, version), token);
        }
        else if (reset)
            updated = await rows.ExecuteUpdateAsync(setters => setters.SetProperty(user => user.EmailVerifiedAt, verified)
                .SetProperty(user => user.AuthVersion, version), token);
        else
            updated = await rows.ExecuteUpdateAsync(setters => setters.SetProperty(user => user.IsActive, active)
                .SetProperty(user => user.DevelopmentAdmitted, admitted).SetProperty(user => user.AuthVersion, version), token);
        if (updated != 1)
            return (Reject(AdminUserError.StaleVersion), null);

        await new AdminUserAuditWriter(database).AppendSecurityChangeAsync(session.UserId, id, operationId,
            change.Operation, roleChanged, emailChanged, active, token);
        return (null, securityChanged ? CleanupOlderCredentials(sessions,
            context.RequestServices.GetRequiredService<EmailOtpService>(), id, version) : null);
    }

    private static bool HasAdministrator(string? primary, string? secondary) =>
        primary == "SYSTEM_ADMIN" || secondary == "SYSTEM_ADMIN";

    // Evaluate against current and projected eligibility while holding the account-security lock.
    internal static bool CanChangeSecurity(long actorId, long targetId, bool protectedAccount,
        bool selfDisabled, bool selfAdminRemoved, bool targetWasEligibleAdmin,
        bool targetRemainsEligibleAdmin, long otherEligibleAdmins) =>
        !protectedAccount && (actorId != targetId || (!selfDisabled && !selfAdminRemoved)) &&
        (!targetWasEligibleAdmin || targetRemainsEligibleAdmin || otherEligibleAdmins > 0);

    internal static bool TryAdvanceVersion(long current, out long next)
    {
        next = current is > 0 and < long.MaxValue ? current + 1 : 0;
        return next > 0;
    }

    internal static async Task CommitThenCleanupAsync(Func<Task> commit, Action? cleanup,
        ILogger logger, Guid operationId)
    {
        await commit();
        try
        {
            cleanup?.Invoke();
        }
        catch (Exception)
        {
            logger.LogWarning("Account credential cleanup failed after commit. Operation {OperationId}.",
                operationId);
        }
    }

    internal static Action CleanupOlderCredentials(AuthSessionStore sessions, EmailOtpService otp,
        long targetId, long committedVersion) =>
        () =>
        {
            try { sessions.RevokeOlderVersions(targetId, committedVersion); }
            finally { otp.RevokeOlderVersions(targetId, committedVersion); }
        };

    private static Result Reject(AdminUserError error)
    {
        var problem = AdminUserProblem.Create(error);
        return new(problem.Status, problem);
    }
}
