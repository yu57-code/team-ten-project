using System.Net;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models;

namespace ImagingAI.Api.Services.AdminUsers;

// The existing challenge store also owns step-up proofs, capacity, expiry and atomic consumption.
internal sealed class AdminUserStepUpStore(AuthService auth, AuthSessionStore sessions,
    EmailOtpService otp, DevelopmentAuthRateLimiter limiter)
{
    internal async Task<EmailOtpResult> BeginAsync(AuthSessionStore.DevelopmentSession session,
        string operation, long targetId, string intentDigest, IPAddress source, string password,
        CancellationToken cancellationToken = default)
    {
        if (Bind(session, operation, targetId, intentDigest) is not { } scope ||
            password.Length is 0 or > 256 || string.IsNullOrWhiteSpace(password))
            return new(EmailOtpStatus.Rejected);

        var address = source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source;
        if (!limiter.TryAcquire("login-account", address + "|" + session.Username, out var retryAfter))
            return new(EmailOtpStatus.RateLimited) { RetryAfterSeconds = retryAfter };
        var status = await RevalidateAsync(session, cancellationToken);
        if (status != EmailOtpStatus.Verified)
            return new(status);

        var credentials = await auth.VerifyCredentialsAsync(
            new LoginRequest { Username = session.Username, Password = password }, cancellationToken);
        if (credentials.Status == CredentialVerificationStatus.AccountStoreUnavailable)
            return new(EmailOtpStatus.Unavailable);
        if (credentials.Status == CredentialVerificationStatus.InvalidCredentials)
            return new(EmailOtpStatus.PasswordRejected);
        if (credentials.Account is not { } account || account.UserId != session.UserId ||
            account.AuthVersion != scope.AuthVersion || !IsLiveAdmin(session))
            return new(EmailOtpStatus.Rejected);

        var result = await otp.CreateAsync(account, source, cancellationToken, scope);
        return IsLiveAdmin(session) ? result : new(EmailOtpStatus.Rejected);
    }

    internal Task<EmailOtpResult> ResendAsync(AuthSessionStore.DevelopmentSession session,
        string operation, long targetId, string intentDigest, IPAddress source, string challengeId,
        CancellationToken cancellationToken = default) =>
        WithScopeAsync(session, operation, targetId, intentDigest,
            scope => otp.ResendAsync(challengeId, source, cancellationToken, scope), cancellationToken);

    internal Task<EmailOtpResult> VerifyAsync(AuthSessionStore.DevelopmentSession session,
        string operation, long targetId, string intentDigest, IPAddress source, string challengeId, string code,
        CancellationToken cancellationToken = default) =>
        WithScopeAsync(session, operation, targetId, intentDigest,
            scope => otp.VerifyAsync(challengeId, source, code, cancellationToken, scope), cancellationToken);

    // Call inside the write transaction, after the locked actor, target and ETag checks.
    internal async Task<EmailOtpStatus> ConsumeAsync(AuthSessionStore.DevelopmentSession session,
        string operation, long targetId, string intentDigest, object? proof, CancellationToken cancellationToken)
    {
        if (Bind(session, operation, targetId, intentDigest) is not { } scope)
            return EmailOtpStatus.Rejected;
        var status = await RevalidateAsync(session, cancellationToken);
        if (status != EmailOtpStatus.Verified)
            return status;
        return otp.ConsumeProof(proof, scope) is not null && IsLiveAdmin(session)
            ? EmailOtpStatus.Verified : EmailOtpStatus.Rejected;
    }

    private async Task<EmailOtpResult> WithScopeAsync(AuthSessionStore.DevelopmentSession session,
        string operation, long targetId, string intentDigest, Func<EmailOtpStepUpScope, Task<EmailOtpResult>> action,
        CancellationToken cancellationToken)
    {
        if (Bind(session, operation, targetId, intentDigest) is not { } scope)
            return new(EmailOtpStatus.Rejected);
        var status = await RevalidateAsync(session, cancellationToken);
        if (status != EmailOtpStatus.Verified)
            return new(status);
        var result = await action(scope);
        return IsLiveAdmin(session) ? result : new(EmailOtpStatus.Rejected);
    }

    private EmailOtpStepUpScope? Bind(AuthSessionStore.DevelopmentSession session,
        string operation, long targetId, string intentDigest) =>
        IsLiveAdmin(session) && (targetId > 0 || (targetId == 0 && operation == "USER_CREATE")) &&
        operation.Length is > 0 and <= 50 &&
        intentDigest.Length == 64 && intentDigest.All(Uri.IsHexDigit)
            ? new(session.Id, session.UserId, session.OtpBinding.AuthVersion, operation, targetId,
                intentDigest, session.ExpiresAt)
            : null;

    private bool IsLiveAdmin(AuthSessionStore.DevelopmentSession session) =>
        session.ActiveRoleCode == "SYSTEM_ADMIN" && ReferenceEquals(sessions.FindSession(session.Id), session);

    private async Task<EmailOtpStatus> RevalidateAsync(AuthSessionStore.DevelopmentSession session,
        CancellationToken cancellationToken)
    {
        var status = await auth.RevalidateSessionAsync(session, cancellationToken, otp);
        if (status == RoleConfirmationStatus.RoleConfirmed)
            status = await otp.RevalidateAsync(session.OtpBinding, cancellationToken);
        if (status == RoleConfirmationStatus.AccountStoreUnavailable)
            return EmailOtpStatus.Unavailable;
        return status == RoleConfirmationStatus.RoleConfirmed && IsLiveAdmin(session)
            ? EmailOtpStatus.Verified : EmailOtpStatus.Rejected;
    }
}
