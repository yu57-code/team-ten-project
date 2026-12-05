using System.Net;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

internal sealed class EmailOtpService(
    Func<long, CancellationToken, Task<EmailOtpAccount?>> lookup,
    EmailOtpChallengeStore store, IEmailOtpSender? sender, TimeProvider clock, EmailOtpOptions options, AuthSessionStore? sessions = null)
{
    internal static Task<EmailOtpAccount?> ReadAccountAsync(ImagingAiDbContext database, long id,
        CancellationToken cancellationToken) =>
        database.UserAccounts.AsNoTracking().Where(user => user.UserId == id)
            .Select(user => new EmailOtpAccount(user.UserId, user.Username, user.IsActive,
                user.Email, user.EmailVerifiedAt, user.Role.RoleCode, user.SecondaryRoleId,
                user.SecondaryRole == null ? null : user.SecondaryRole.RoleCode, user.AuthVersion, false, false))
            .SingleOrDefaultAsync(cancellationToken);

    internal static Task<EmailOtpAccount?> ReadInitializationAccountAsync(ImagingAiDbContext database, long id,
        CancellationToken cancellationToken) =>
        database.UserAccounts.AsNoTracking().Where(user => user.UserId == id)
            .Select(user => new EmailOtpAccount(user.UserId, user.Username, user.IsActive,
                user.Email, user.EmailVerifiedAt, user.Role.RoleCode, user.SecondaryRoleId,
                user.SecondaryRole == null ? null : user.SecondaryRole.RoleCode, user.AuthVersion,
                user.PasswordInitialized, user.DevelopmentAdmitted))
            .SingleOrDefaultAsync(cancellationToken);

    internal async Task<EmailOtpResult> CreateAsync(VerifiedAccount verified, IPAddress source,
        CancellationToken cancellationToken = default, EmailOtpStepUpScope? scope = null)
    {
        if (sender is null) return new(EmailOtpStatus.Unavailable);
        source = Normalize(source);
        var (ok, account) = await ReadAsync(verified.UserId, cancellationToken);
        if (!ok) return new(EmailOtpStatus.Unavailable);
        if (!CheckVersion(verified.UserId, verified.AuthVersion, account) || account is null || !account.IsEligibleFor(scope) || account.Id != verified.UserId ||
            account.Username != verified.Username || !account.MatchesRoles(verified.RoleCodes))
            return new(EmailOtpStatus.Rejected);
        var (status, delivery) = store.Create(account, source, scope);
        return delivery is null ? new(status) : await SendAsync(account, delivery, cancellationToken, scope);
    }

    internal async Task<EmailOtpResult> ResendAsync(string id, IPAddress source,
        CancellationToken cancellationToken = default, EmailOtpStepUpScope? scope = null)
    {
        if (sender is null) return new(EmailOtpStatus.Unavailable);
        source = Normalize(source);
        if (store.FindAccount(id, source, scope) is not { } original) return new(EmailOtpStatus.Rejected);
        var (ok, account) = await ReadAsync(original.Id, cancellationToken);
        if (!ok)
        {
            store.Revoke(id, source, scope);
            return new(EmailOtpStatus.Unavailable);
        }
        if (!CheckVersion(original.Id, original.AuthVersion, account))
        {
            store.Revoke(id, source, scope);
            return new(EmailOtpStatus.Rejected);
        }
        var (status, delivery) = store.Resend(id, source, account, scope);
        return delivery is null
            ? new(status) { RetryAfterSeconds = status == EmailOtpStatus.RateLimited ? store.ResendRetryAfter(id, source, scope) : 0 }
            : await SendAsync(account!, delivery, cancellationToken, scope);
    }

    internal async Task<EmailOtpResult> VerifyAsync(string id, IPAddress source, string? code,
        CancellationToken cancellationToken = default, EmailOtpStepUpScope? scope = null)
    {
        source = Normalize(source);
        if (store.FindAccount(id, source, scope) is not { } original) return new(EmailOtpStatus.Rejected);
        var (ok, account) = await ReadAsync(original.Id, cancellationToken);
        if (!ok)
        {
            store.Revoke(id, source, scope);
            return new(EmailOtpStatus.Unavailable);
        }
        if (!CheckVersion(original.Id, original.AuthVersion, account))
        {
            store.Revoke(id, source, scope);
            return new(EmailOtpStatus.Rejected);
        }
        return store.Verify(id, source, account, code, scope);
    }

    private async Task<(bool, EmailOtpAccount?)> ReadAsync(long id, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await lookup(id, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return (true, result);
        }
        catch (Exception) { return (false, null); }
    }

    internal EmailOtpAccount? ConsumeProof(object? proof, EmailOtpStepUpScope? scope = null) => store.ConsumeProof(proof, scope);

    internal void Revoke(string id, IPAddress source) => store.Revoke(id, Normalize(source));

    internal async Task<RoleConfirmationStatus> RevalidateAsync(EmailOtpAccount binding, CancellationToken token,
        EmailOtpStepUpScope? scope = null)
    {
        var (ok, account) = await ReadAsync(binding.Id, token);
        return !ok ? RoleConfirmationStatus.AccountStoreUnavailable
            : CheckVersion(binding.Id, binding.AuthVersion, account) && account is not null && account.IsEligibleFor(scope) && account == binding
                ? RoleConfirmationStatus.RoleConfirmed : RoleConfirmationStatus.InvalidSelection;
    }

    internal void RevokeOlderVersions(long userId, long currentVersion) =>
        store.RevokeOlderVersions(userId, currentVersion);

    private bool CheckVersion(long userId, long expected, EmailOtpAccount? current)
    {
        if (current is null || current.Id != userId)
            return false;
        if (current.AuthVersion > expected && current.AuthVersion > 0)
        {
            RevokeOlderVersions(userId, current.AuthVersion);
            sessions?.RevokeOlderVersions(userId, current.AuthVersion);
        }
        return expected > 0 && current.AuthVersion == expected;
    }

    private async Task<EmailOtpResult> SendAsync(EmailOtpAccount account, EmailOtpChallengeStore.Delivery delivery,
        CancellationToken cancellationToken, EmailOtpStepUpScope? scope)
    {
        using var timeout = new CancellationTokenSource(options.SendTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            await sender!.SendAsync(account.Email!, delivery.Code, linked.Token).WaitAsync(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
        }
        catch (Exception)
        {
            // Delivery may have happened. Never make this version usable in that case.
            return store.Complete(delivery, sent: false, scope);
        }
        var status = await RevalidateAsync(account, linked.Token, scope);
        if (status != RoleConfirmationStatus.RoleConfirmed)
        {
            store.Complete(delivery, sent: false, scope);
            return new(status == RoleConfirmationStatus.AccountStoreUnavailable
                ? EmailOtpStatus.Unavailable : EmailOtpStatus.Rejected);
        }
        return store.Complete(delivery, sent: true, scope);
    }

    private static IPAddress Normalize(IPAddress source) =>
        source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source;
}
