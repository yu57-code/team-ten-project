using System.Net;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

internal static class AdminUserStepUpTests
{
    private const long UserId = 413570438;
    private const string Password = "synthetic-step-up-fixture";
    private static readonly string Digest = new('A', 64);
    private static readonly IPAddress Source = IPAddress.Loopback;

    internal static void Register(Action<string, Func<Task>> register)
    {
        register("Phase863_step_up_purpose_binding_and_atomic_consumption", PurposeAndConsumption);
        register("Phase863_step_up_expiry_revocation_and_shared_limit", ExpiryRevocationAndLimit);
        register("Phase87_init_otp_purpose_and_single_consumption", InitializationOtp);
        register("Phase8_create_roles_bind_step_up_and_initialization", CreateRoleBinding);
        register("Phase8_email_reverification_proof_is_purpose_bound", EmailReverificationOtp);
        register("Phase8_existing_second_admin_can_reverify_without_management_gate", () =>
        {
            var administrator = new EmailOtpAccount(43, "legacy-admin-fixture", true, "owner@example.invalid",
                null, "MEDICAL_REVIEWER", 2, "SYSTEM_ADMIN");
            Check(AccountInitializationService.GetPurpose(administrator, legacy: true) == "EMAIL_REVERIFY");
            Check(AccountInitializationService.GetPurpose(administrator with { Email = null }, legacy: true) is null);
            Check(AccountInitializationService.GetPurpose(administrator with { VerifiedAt = DateTime.UnixEpoch }, legacy: true) is null);
            Check(AccountInitializationService.GetPurpose(administrator, legacy: false) is null);
            Check(administrator.CanResetMfa(legacy: true));
            Check(!administrator.CanResetMfa(legacy: false));
            Check(!(administrator with { Email = "invalid" }).CanResetMfa(legacy: true));
            Check(!(administrator with { Active = false }).IsEligibleForActivation(legacy: true));
            return Task.CompletedTask;
        });
    }

    private static async Task EmailReverificationOtp()
    {
        var account = new EmailOtpAccount(43, "reverify-fixture", true, "review@example.invalid",
            null, "MEDICAL_REVIEWER", null, null, PasswordInitialized: true);
        var options = new EmailOtpOptions();
        var clock = TimeProvider.System;
        using var store = new EmailOtpChallengeStore(clock, options);
        var sender = new TestOtpSender();
        var otp = new EmailOtpService((_, _) => Task.FromResult<EmailOtpAccount?>(account), store, sender, clock, options);
        var user = new VerifiedAccount(account.Id, account.Username, ["MEDICAL_REVIEWER"]);
        var scope = new EmailOtpStepUpScope("fixture-browser", account.Id, 1, "EMAIL_REVERIFY",
            account.Id, "", clock.GetUtcNow().AddMinutes(5), IsInitialization: true);
        var initial = scope with { Operation = "INITIAL_PASSWORD" };
        Check((await otp.CreateAsync(user, Source, scope: initial)).Status == EmailOtpStatus.Rejected);
        var pending = await otp.CreateAsync(user, Source, scope: scope);
        Check(pending.Status == EmailOtpStatus.Pending && pending.ChallengeId is not null);
        Check((await otp.VerifyAsync(pending.ChallengeId!, Source, sender.Code, scope: initial)).Status == EmailOtpStatus.Rejected);
        var proof = await otp.VerifyAsync(pending.ChallengeId!, Source, sender.Code, scope: scope);
        Check(proof.Status == EmailOtpStatus.Verified && proof.Proof is not null);
        Check(otp.ConsumeProof(proof.Proof, initial) is null);
        Check(otp.ConsumeProof(proof.Proof, scope) == account);
        Check(otp.ConsumeProof(proof.Proof, scope) is null);
    }

    private static Task CreateRoleBinding()
    {
        var request = new ImagingAI.Api.Contracts.AdminUsers.CreateAdminUserRequest(
            "review-fixture", "Fixture", "MEDICAL_REVIEWER", null, "review@example.invalid");
        var reviewer = AdminUserCreateService.Normalize(request)!;
        var dual = AdminUserCreateService.Normalize(request with { SecondaryRoleCode = "SYSTEM_ADMIN" })!;
        Check(!reviewer.IncludesAdministrator && dual.IncludesAdministrator && reviewer.Digest != dual.Digest);
        Check(AdminUserCreateService.Normalize(request with { SecondaryRoleCode = "MEDICAL_REVIEWER" }) is null);
        var account = new EmailOtpAccount(42, "review-fixture", false, "review@example.invalid",
            null, "MEDICAL_REVIEWER", 2, "SYSTEM_ADMIN");
        Check(account.IsInitializationEligible && account.MatchesRoles(["MEDICAL_REVIEWER", "SYSTEM_ADMIN"]));
        Check(!(account with { SecondaryRole = "MEDICAL_REVIEWER" }).IsInitializationEligible);
        return Task.CompletedTask;
    }

    private static async Task InitializationOtp()
    {
        var account = new EmailOtpAccount(42, "review-fixture", false, "review@example.invalid",
            null, "MEDICAL_REVIEWER", null, null);
        var options = new EmailOtpOptions();
        var clock = TimeProvider.System;
        using var store = new EmailOtpChallengeStore(clock, options);
        var sender = new TestOtpSender();
        var otp = new EmailOtpService((_, _) => Task.FromResult<EmailOtpAccount?>(account), store, sender, clock, options);
        var user = new VerifiedAccount(account.Id, account.Username, ["MEDICAL_REVIEWER"]);
        var scope = new EmailOtpStepUpScope("fixture-browser", account.Id, 1, "INITIAL_PASSWORD",
            account.Id, "", clock.GetUtcNow().AddMinutes(5), IsInitialization: true);
        Check((await otp.CreateAsync(user, Source)).Status == EmailOtpStatus.Rejected);
        var pending = await otp.CreateAsync(user, Source, scope: scope);
        Check(pending.Status == EmailOtpStatus.Pending && pending.ChallengeId is not null);
        var id = pending.ChallengeId!;
        Check((await otp.VerifyAsync(id, Source, sender.Code)).Status == EmailOtpStatus.Rejected);
        Check((await otp.VerifyAsync(id, Source, sender.Code, scope: scope with { SessionId = "another-browser" }))
            .Status == EmailOtpStatus.Rejected);
        Check((await otp.VerifyAsync(id, Source, sender.Code, scope: scope with { IsInitialization = false }))
            .Status == EmailOtpStatus.Rejected);
        var proof = await otp.VerifyAsync(id, Source, sender.Code, scope: scope);
        Check(proof.Status == EmailOtpStatus.Verified && proof.Proof is not null);
        Check(otp.ConsumeProof(proof.Proof) is null);
        Check(otp.ConsumeProof(proof.Proof, scope with { Operation = "EMAIL_REVERIFY" }) is null);
        Check(otp.ConsumeProof(proof.Proof, scope) == account);
        Check(otp.ConsumeProof(proof.Proof, scope) is null);
        var flows = new AccountInitializationService.Flows(clock);
        var first = flows.Begin("browser")!;
        var second = flows.Begin("browser")!;
        Check(!flows.SetProof("browser", first, new object()) && !flows.Take("another", second));
        Check(flows.SetProof("browser", second, new object()));
        var attempts = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => flows.Take("browser", second))));
        Check(attempts.Count(x => x) == 1);
        Check(!AccountInitializationService.IsValidPassword("short") &&
            AccountInitializationService.IsValidPassword("synthetic fixture password"));
    }

    private static async Task PurposeAndConsumption()
    {
        using var f = new Fixture();
        var session = await f.SessionAsync();
        var other = await f.SessionAsync();
        Check((await f.StepUp.BeginAsync(session, "ROLE_CHANGE", 7, Digest, Source, "incorrect")).Status
            == EmailOtpStatus.PasswordRejected && f.Sender.Count == 2);

        var login = await f.Otp.CreateAsync(await f.PasswordAsync(), Source);
        var loginCode = f.Sender.Code;
        Check((await f.StepUp.VerifyAsync(session, "ROLE_CHANGE", 7, Digest, Source, login.ChallengeId!, loginCode)).Status
            == EmailOtpStatus.Rejected);
        var loginProof = (await f.Otp.VerifyAsync(login.ChallengeId!, Source, loginCode)).Proof;
        Check(await f.StepUp.ConsumeAsync(session, "ROLE_CHANGE", 7, Digest, loginProof, default) == EmailOtpStatus.Rejected);
        Check(f.Otp.ConsumeProof(loginProof) is not null);

        var challenge = await f.StepUp.BeginAsync(session, "ROLE_CHANGE", 7, Digest, Source, Password);
        Check(challenge.Status == EmailOtpStatus.Pending);
        var id = challenge.ChallengeId!;
        var code = f.Sender.Code;
        Check((await f.Otp.VerifyAsync(id, Source, code)).Status == EmailOtpStatus.Rejected);
        Check((await f.Otp.ResendAsync(id, Source)).Status == EmailOtpStatus.Rejected);
        Check((await f.StepUp.ResendAsync(other, "ROLE_CHANGE", 7, Digest, Source, id)).Status == EmailOtpStatus.Rejected);
        Check((await f.StepUp.VerifyAsync(session, "ROLE_CHANGE", 8, Digest, Source, id, code)).Status == EmailOtpStatus.Rejected);
        var proof = await f.StepUp.VerifyAsync(session, "ROLE_CHANGE", 7, Digest, Source, id, code);
        Check(proof.Status == EmailOtpStatus.Verified && proof.Proof is not null);
        Check(f.Otp.ConsumeProof(proof.Proof) is null);
        Check(await f.StepUp.ConsumeAsync(other, "ROLE_CHANGE", 7, Digest, proof.Proof, default) == EmailOtpStatus.Rejected);
        Check(await f.StepUp.ConsumeAsync(session, "EMAIL_CHANGE", 7, Digest, proof.Proof, default) == EmailOtpStatus.Rejected);
        Check(await f.StepUp.ConsumeAsync(session, "ROLE_CHANGE", 8, Digest, proof.Proof, default) == EmailOtpStatus.Rejected);
        Check(await f.StepUp.ConsumeAsync(session, "ROLE_CHANGE", 7, new string('B', 64), proof.Proof, default) == EmailOtpStatus.Rejected);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            f.StepUp.ConsumeAsync(session, "ROLE_CHANGE", 7, Digest, proof.Proof, default))));
        Check(results.Count(status => status == EmailOtpStatus.Verified) == 1);
    }

    private static async Task ExpiryRevocationAndLimit()
    {
        using var f = new Fixture(accountLimit: 2);
        var session = await f.SessionAsync();
        var pending = await f.StepUp.BeginAsync(session, "ROLE_CHANGE", 7, Digest, Source, Password);
        var proof = await f.StepUp.VerifyAsync(session, "ROLE_CHANGE", 7, Digest, Source,
            pending.ChallengeId!, f.Sender.Code);
        Check(proof.Status == EmailOtpStatus.Verified);
        Check((await f.Otp.CreateAsync(await f.PasswordAsync(), Source)).Status == EmailOtpStatus.RateLimited);
        f.Clock.Now += TimeSpan.FromMinutes(5);
        Check(await f.StepUp.ConsumeAsync(session, "ROLE_CHANGE", 7, Digest, proof.Proof, default) == EmailOtpStatus.Rejected);
        f.Clock.Now += TimeSpan.FromMinutes(11);
        pending = await f.StepUp.BeginAsync(session, "ROLE_CHANGE", 7, Digest, Source, Password);
        proof = await f.StepUp.VerifyAsync(session, "ROLE_CHANGE", 7, Digest, Source,
            pending.ChallengeId!, f.Sender.Code);
        Check(proof.Status == EmailOtpStatus.Verified);
        f.Version++;
        Check(await f.StepUp.ConsumeAsync(session, "ROLE_CHANGE", 7, Digest, proof.Proof, default) == EmailOtpStatus.Rejected);
    }

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Step-up assertion failed.");
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly string Hash = new PasswordHasher<object>().HashPassword(new(), Password);
        internal ClockSource Clock { get; } = new();
        internal TestOtpSender Sender { get; } = new();
        internal EmailOtpService Otp { get; }
        internal AdminUserStepUpStore StepUp { get; }
        internal long Version { get; set; } = 1;
        private readonly AuthService auth;
        private readonly AuthSessionStore sessions;
        private readonly EmailOtpChallengeStore challenges;

        internal Fixture(int accountLimit = 20)
        {
            var options = new EmailOtpOptions { AccountCreates = accountLimit, AccountSends = accountLimit };
            sessions = new(Clock, 32);
            challenges = new(Clock, options);
            auth = new((_, _) => Task.FromResult<AuthService.AccountCredentials?>(Row()),
                new DevelopmentEnvironment(), NullLogger<AuthService>.Instance,
                (id, _) => Task.FromResult<AuthService.AccountRoles?>(new(id, UserId.ToString(), true,
                    "SYSTEM_ADMIN", false, null, Version)), sessions);
            Otp = new((_, _) => Task.FromResult<EmailOtpAccount?>(TestOtpSender.Binding(Row())),
                challenges, Sender, Clock, options, sessions);
            StepUp = new(auth, sessions, Otp, new DevelopmentAuthRateLimiter(Clock));
        }

        private AuthService.AccountCredentials Row() =>
            new(UserId, UserId.ToString(), Hash, true, "SYSTEM_ADMIN", false, null, Version);

        internal async Task<VerifiedAccount> PasswordAsync() => (await auth.VerifyCredentialsAsync(
            new LoginRequest { Username = UserId.ToString(), Password = Password })).Account!;

        internal async Task<AuthSessionStore.DevelopmentSession> SessionAsync()
        {
            var pending = await Otp.CreateAsync(await PasswordAsync(), Source);
            var proof = await Otp.VerifyAsync(pending.ChallengeId!, Source, Sender.Code);
            return sessions.TryCreateSession(await auth.CompleteOtpAsync(Otp, proof.Proof, default))!;
        }

        public void Dispose() => challenges.Dispose();
    }

    private sealed class ClockSource : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.UtcTicks;
    }

    private sealed class DevelopmentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
