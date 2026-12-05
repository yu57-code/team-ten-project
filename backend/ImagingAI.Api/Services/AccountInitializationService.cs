using System.Data;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

internal sealed class AccountInitializationService(ImagingAiDbContext db, AuthService auth,
    EmailOtpChallengeStore challenges, TimeProvider clock, EmailOtpOptions options, IServiceProvider services,
    AccountInitializationService.Flows flows)
{
    private readonly EmailOtpService otp = new((id, token) => EmailOtpService.ReadInitializationAccountAsync(db, id, token),
        challenges, services.GetService<IEmailOtpSender>(), clock, options);

    internal async Task SendAsync(Work work, CancellationToken token)
    {
        if (!flows.IsCurrent(work.Browser, work.Entry))
            return;
        var id = await db.UserAccounts.AsNoTracking()
            .Where(u => u.Username == work.Username && u.Email != null && u.Email.ToLower() == work.Email.ToLower())
            .Select(u => (long?)u.UserId).SingleOrDefaultAsync(token);
        if (id is null)
            return;
        var account = await EmailOtpService.ReadInitializationAccountAsync(db, id.Value, token);
        if (account is null ||
            !string.Equals(account.Email, work.Email, StringComparison.OrdinalIgnoreCase))
            return;
        var operation = GetPurpose(account, auth.IsEligible(account.Username));
        if (operation is null)
            return;

        var scope = new EmailOtpStepUpScope(work.Browser, account.Id, account.AuthVersion,
            operation, account.Id, "", work.Entry.Expires, IsInitialization: true);
        var roles = account.SecondaryRole is { } secondary
            ? new[] { account.PrimaryRole!, secondary }
            : new[] { account.PrimaryRole! };
        var result = await otp.CreateAsync(new VerifiedAccount(account.Id, account.Username, roles)
            { AuthVersion = account.AuthVersion }, work.Source, token, scope);
        if (result is { Status: EmailOtpStatus.Pending, ChallengeId: not null })
            flows.SetChallenge(work.Browser, work.Entry, new(scope, result.ChallengeId));
    }

    internal async Task<string?> VerifyAsync(string browser, IPAddress source, string? code, CancellationToken token)
    {
        if (!EmailOtpCode.IsValid(code) || flows.Find(browser) is not { Challenge: { } challenge } entry)
            return null;
        var result = await otp.VerifyAsync(challenge.Id, source, code, token, challenge.Scope);
        return result is { Status: EmailOtpStatus.Verified, Proof: not null } &&
            flows.SetProof(browser, entry, result.Proof) ? challenge.Scope.Operation : null;
    }

    internal async Task<(int Status, Guid? Operation)> CompleteAsync(string browser, string? password, CancellationToken token)
    {
        if (flows.Find(browser) is not { Challenge: { } challenge, Proof: not null } entry)
            return (403, null);
        var scope = challenge.Scope;
        var reverification = scope.Operation == "EMAIL_REVERIFY";
        if (reverification ? password is not null : !IsValidPassword(password))
            return (400, null);
        var operation = Guid.NewGuid();
        var committing = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'", token);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_catalog.pg_advisory_xact_lock(854, 863)", token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT user_id FROM system.user_account WHERE user_id={scope.TargetId} FOR NO KEY UPDATE
                """, token);
            var account = await EmailOtpService.ReadInitializationAccountAsync(db, scope.TargetId, token);
            if (account is not null && (string.Equals(password, account.Username, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(password, account.Email, StringComparison.OrdinalIgnoreCase)))
                return (400, null);
            if (account is null || !account.IsEligibleFor(scope) ||
                GetPurpose(account, auth.IsEligible(account.Username)) != scope.Operation ||
                account.AuthVersion != scope.AuthVersion ||
                !flows.Take(browser, entry) || otp.ConsumeProof(entry.Proof, scope) != account)
                return (403, null);

            var verifiedAt = DateTime.UtcNow;
            var version = account.AuthVersion + 1;
            var target = db.UserAccounts.Where(u => u.UserId == account.Id && u.AuthVersion == scope.AuthVersion
                && u.EmailVerifiedAt == null);
            int updated;
            if (reverification)
            {
                updated = await target.ExecuteUpdateAsync(setters => setters.SetProperty(u => u.EmailVerifiedAt, verifiedAt)
                    .SetProperty(u => u.AuthVersion, version), token);
            }
            else
            {
                var hash = AuthService.HashPassword(password!);
                updated = await target.Where(u => !u.IsActive && !u.PasswordInitialized && !u.DevelopmentAdmitted)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.EmailVerifiedAt, verifiedAt)
                        .SetProperty(u => u.PasswordHash, hash).SetProperty(u => u.PasswordInitialized, true)
                        .SetProperty(u => u.AuthVersion, version), token);
            }
            if (updated != 1)
                return (403, null);
            var action = reverification ? "EMAIL_REVERIFIED" : "PASSWORD_INITIALIZED";
            var snapshot = JsonSerializer.Serialize(new { targetUserId = account.Id, operationId = operation,
                emailVerified = true, passwordInitialized = reverification ? account.PasswordInitialized : true });
            if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO system.audit_trail (actor_id, report_id, action, action_at, after_json, data_version)
                VALUES ({account.Id}, NULL, {action}, pg_catalog.timezone('UTC', CURRENT_TIMESTAMP), {snapshot}, 1)
                """, token) != 1)
                return (503, null);
            var cleanup = AdminUserWriteService.CleanupOlderCredentials(
                services.GetRequiredService<AuthSessionStore>(), otp, account.Id, version);
            committing = true;
            await AdminUserWriteService.CommitThenCleanupAsync(() => tx.CommitAsync(token),
                cleanup, services.GetRequiredService<ILogger<AccountInitializationService>>(), operation);
            return (204, null);
        }
        catch (Exception error) when (committing || error is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
        {
            return (503, committing ? operation : null);
        }
    }

    internal static string? GetPurpose(EmailOtpAccount account, bool legacy) =>
        (account.PasswordInitialized || legacy) && account.IsEmailReverificationEligible
            ? "EMAIL_REVERIFY"
            : !legacy && account.IsInitializationEligible ? "INITIAL_PASSWORD" : null;

    internal static bool IsValidPassword(string? value) => value is { Length: >= 15 and <= 256 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    internal sealed record Challenge(EmailOtpStepUpScope Scope, string Id);
    internal sealed class Entry(DateTimeOffset expires)
    {
        internal DateTimeOffset Expires { get; } = expires;
        internal Challenge? Challenge { get; set; }
        internal object? Proof { get; set; }
    }

    internal sealed class Flows(TimeProvider clock)
    {
        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
        internal Entry? Begin(string browser)
        {
            lock (entries)
            {
                var now = clock.GetUtcNow();
                foreach (var pair in entries.Where(pair => pair.Value.Expires <= now).ToArray())
                    entries.Remove(pair.Key);
                if (entries.Count >= 256 && !entries.ContainsKey(browser))
                    return null;
                return entries[browser] = new(now.AddMinutes(5));
            }
        }

        internal Entry? Find(string browser)
        {
            lock (entries)
                return entries.GetValueOrDefault(browser) is { } entry && entry.Expires > clock.GetUtcNow() ? entry : null;
        }

        internal bool IsCurrent(string browser, Entry entry) => ReferenceEquals(Find(browser), entry);

        internal void SetChallenge(string browser, Entry entry, Challenge challenge)
        {
            lock (entries)
                if (IsCurrent(browser, entry)) entry.Challenge = challenge;
        }

        internal bool SetProof(string browser, Entry entry, object proof)
        {
            lock (entries)
            {
                if (!IsCurrent(browser, entry) || entry.Proof is not null) return false;
                entry.Proof = proof;
                return true;
            }
        }

        internal bool Take(string browser, Entry entry)
        {
            lock (entries)
                return IsCurrent(browser, entry) && entries.Remove(browser);
        }
    }

    // Process matching and SMTP asynchronously with a bounded queue so responses do not reveal whether
    // an address matched based on SMTP latency. All work scopes use the existing OTP sender and budgets.
    internal sealed record Work(string Browser, Entry Entry, string Username, string Email, IPAddress Source)
    {
        public override string ToString() => nameof(Work);
    }

    internal sealed class DeliveryQueue(IServiceScopeFactory scopes) : BackgroundService
    {
        private readonly Channel<Work> channel = Channel.CreateBounded<Work>(64);
        internal void Enqueue(Work work) => channel.Writer.TryWrite(work);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var work in channel.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<AccountInitializationService>().SendAsync(work, stoppingToken);
                }
                catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
                {
                    // Never log input or the underlying exception, which can contain provider details.
                }
            }
        }
    }
}
