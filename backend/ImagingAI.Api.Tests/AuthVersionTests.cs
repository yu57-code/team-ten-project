using System.Net;
using System.Text.Json;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

internal static class AuthVersionTests
{
    internal static void Register(Action<string, Func<Task>> register)
    {
        register("Phase85_password_and_smtp_must_keep_original_version", PasswordAndDelivery);
        register("Phase85_resend_verify_and_proof_reject_stale_version", ChallengeAndProof);
        register("Phase85_pending_selection_rejects_version_change", PendingSelection);
        register("Phase85_account_revocation_preserves_new_and_other_sessions", Sessions);
        register("Phase8_reverification_cleanup_revokes_old_session_and_proof_after_commit", ReverificationCleanup);
        register("Phase85_version_bounds_and_store_unavailable", Bounds);
    }

    private static async Task PasswordAndDelivery()
    {
        using var f = new Fixture();
        var oldAccount = await f.VerifyPassword();
        f.Version++;
        Check((await f.Otp.CreateAsync(oldAccount, IPAddress.Loopback)).Status == EmailOtpStatus.Rejected);
        Check(f.Sender.Count == 0);
        f.Sender.Delivery = _ => { f.Version++; return Task.CompletedTask; };
        var duringSend = await f.Otp.CreateAsync(await f.VerifyPassword(), IPAddress.Loopback);
        Check(duringSend is { Status: EmailOtpStatus.Rejected, ChallengeId: null } && f.Sender.Count == 1);
    }

    private static async Task ChallengeAndProof()
    {
        using var f = new Fixture();
        var first = await f.Challenge();
        f.Version++;
        Check((await f.Otp.ResendAsync(first, IPAddress.Loopback)).Status == EmailOtpStatus.Rejected && f.Sender.Count == 1);
        var second = await f.Challenge();
        f.Version++;
        Check((await f.Otp.VerifyAsync(second, IPAddress.Loopback, f.Sender.Code)).Status == EmailOtpStatus.Rejected);
        var proof = await f.Proof();
        f.Version++;
        Check((await f.Auth.CompleteOtpAsync(f.Otp, proof, default)).Status == RoleConfirmationStatus.InvalidSelection);
        Check((await f.Auth.CompleteOtpAsync(f.Otp, proof, default)).Status == RoleConfirmationStatus.InvalidSelection);
    }

    private static async Task PendingSelection()
    {
        using var f = new Fixture { Dual = true };
        var pending = await f.Auth.CompleteOtpAsync(f.Otp, await f.Proof(), default);
        Check(pending is { Status: RoleConfirmationStatus.RoleSelectionRequired, PendingRoleToken: not null });
        f.Version++;
        var result = await f.Auth.ConfirmSelectedRoleAsync(f.Otp, pending.PendingRoleToken, "SYSTEM_ADMIN");
        Check(result.Status == RoleConfirmationStatus.InvalidSelection && f.Store.Find(pending.PendingRoleToken) is null);
    }

    private static async Task Sessions()
    {
        using var f = new Fixture();
        var old = await f.Session();
        var second = await f.Session();
        var other = await f.Session(Fixture.Other);
        f.Version++;
        var current = await f.Session();
        Check(await f.Auth.RevalidateSessionAsync(old, default, f.Otp) == RoleConfirmationStatus.InvalidSelection);
        Check(f.Store.FindSession(old.Id) is null && f.Store.FindSession(second.Id) is null);
        f.Store.RevokeOlderVersions(Fixture.Id, f.Version - 1);
        Check(ReferenceEquals(f.Store.FindSession(current.Id), current) &&
            ReferenceEquals(f.Store.FindSession(other.Id), other));
        Check(await f.Auth.RevalidateSessionAsync(current, default, f.Otp) == RoleConfirmationStatus.RoleConfirmed);
        Check(await f.Auth.RevalidateSessionAsync(other, default, f.Otp) == RoleConfirmationStatus.RoleConfirmed);
        Check(new AuthSessionStore().FindSession(current.Id) is null);
    }

    private static async Task Bounds()
    {
        using var f = new Fixture { Version = 0 };
        Check((await f.Auth.VerifyCredentialsAsync(Fixture.Request())).Status == CredentialVerificationStatus.InvalidCredentials);
        f.Version = -1;
        Check((await f.Auth.VerifyCredentialsAsync(Fixture.Request())).Status == CredentialVerificationStatus.InvalidCredentials);
        f.Version = long.MaxValue;
        var grant = await f.VerifyPassword();
        Check(grant.AuthVersion == long.MaxValue &&
            !JsonSerializer.Serialize(grant).Contains("authVersion", StringComparison.OrdinalIgnoreCase));
        var session = await f.Session();
        f.Fail = true;
        Check(await f.Auth.RevalidateSessionAsync(session, default, f.Otp) == RoleConfirmationStatus.AccountStoreUnavailable);
    }

    private static async Task ReverificationCleanup()
    {
        using var f = new Fixture();
        var old = await f.Session();
        var proof = await f.Proof();
        var other = await f.Session(Fixture.Other);
        var cleanup = AdminUserWriteService.CleanupOlderCredentials(f.Store, f.Otp, Fixture.Id, 2);
        await AdminUserWriteService.CommitThenCleanupAsync(() =>
        {
            Check(ReferenceEquals(f.Store.FindSession(old.Id), old));
            f.Version = 2;
            return Task.CompletedTask;
        }, cleanup, NullLogger.Instance, Guid.NewGuid());
        Check(f.Store.FindSession(old.Id) is null && f.Otp.ConsumeProof(proof) is null);
        Check(ReferenceEquals(f.Store.FindSession(other.Id), other));
        var current = await f.Session();
        cleanup();
        Check(ReferenceEquals(f.Store.FindSession(current.Id), current));
    }

    private static void Check(bool result)
    {
        if (!result) throw new InvalidOperationException("AuthVersion assertion failed");
    }

    private sealed class Fixture : IDisposable
    {
        internal const long Id = 413570438;
        internal const long Other = 413570359;
        private const string Password = "version-fixture-password";
        private static readonly string Hash = new PasswordHasher<object>().HashPassword(new(), Password);
        internal long Version { get; set; } = 1;
        internal bool Dual { get; set; }
        internal bool Fail { get; set; }
        internal AuthSessionStore Store { get; } = new();
        internal TestOtpSender Sender { get; } = new();
        internal AuthService Auth { get; }
        internal EmailOtpService Otp { get; }
        private readonly EmailOtpChallengeStore challenges;

        internal Fixture()
        {
            var options = new EmailOtpOptions { AccountCreates = 20, AccountSends = 20 };
            challenges = new(TimeProvider.System, options);
            Auth = new((name, _) => Task.FromResult<AuthService.AccountCredentials?>(Row(long.Parse(name))),
                new DevelopmentEnvironment(), NullLogger<AuthService>.Instance, (id, _) =>
                {
                    if (Fail) throw new TimeoutException();
                    var row = Row(id);
                    return Task.FromResult<AuthService.AccountRoles?>(new(id, row.Username, row.IsActive,
                        row.PrimaryRoleCode, row.HasSecondaryRole, row.SecondaryRoleCode, row.AuthVersion));
                }, Store);
            Otp = new((id, _) => Task.FromResult<EmailOtpAccount?>(TestOtpSender.Binding(Row(id))),
                challenges, Sender, TimeProvider.System, options, Store);
        }

        private AuthService.AccountCredentials Row(long id) =>
            new(id, id.ToString(), Hash, true, "SYSTEM_ADMIN", id == Id && Dual,
                id == Id && Dual ? "MEDICAL_REVIEWER" : null, id == Id ? Version : 1);

        internal static LoginRequest Request(long id = Id) => new() { Username = id.ToString(), Password = Password };

        internal async Task<VerifiedAccount> VerifyPassword(long id = Id)
        {
            var result = await Auth.VerifyCredentialsAsync(Request(id));
            Check(result.Status == CredentialVerificationStatus.CredentialsVerified && result.Account is not null);
            return result.Account!;
        }

        internal async Task<string> Challenge(long id = Id)
        {
            var pending = await Otp.CreateAsync(await VerifyPassword(id), IPAddress.Loopback);
            Check(pending.Status == EmailOtpStatus.Pending && pending.ChallengeId is not null);
            return pending.ChallengeId!;
        }

        internal async Task<object> Proof(long id = Id)
        {
            var challenge = await Challenge(id);
            var verified = await Otp.VerifyAsync(challenge, IPAddress.Loopback, Sender.Code);
            Check(verified.Status == EmailOtpStatus.Verified && verified.Proof is not null);
            return verified.Proof!;
        }

        internal async Task<AuthSessionStore.DevelopmentSession> Session(long id = Id)
        {
            var result = await Auth.CompleteOtpAsync(Otp, await Proof(id), default);
            var session = Store.TryCreateSession(result);
            Check(session is not null && Store.TryCreateSession(result) is null);
            return session!;
        }

        public void Dispose() => challenges.Dispose();
    }

    private sealed class DevelopmentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
