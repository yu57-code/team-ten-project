using System.Globalization;
using System.Security.Cryptography;

namespace ImagingAI.Api.Services;

internal interface IEmailOtpSender
{
    Task SendAsync(string email, string code, CancellationToken cancellationToken);
}

internal sealed record EmailOtpOptions
{
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ResendInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan LimitWindow { get; init; } = TimeSpan.FromMinutes(15);
    public int Attempts { get; init; } = 5;
    public int TotalSends { get; init; } = 3;
    public int ChallengeCapacity { get; init; } = 256;
    public int LimitCapacity { get; init; } = 2048;
    public int AccountCreates { get; init; } = 3;
    public int SourceCreates { get; init; } = 15;
    public int GlobalCreates { get; init; } = 120;
    public int AccountSends { get; init; } = 3;
    public int SourceSends { get; init; } = 30;
    public int GlobalSends { get; init; } = 240;
}

internal enum EmailOtpStatus
{
    Pending, Verified, Rejected, Expired, AttemptsExhausted, RateLimited,
    Busy, Unavailable, DeliveryFailed, PasswordRejected
}

// A null scope is reserved for the existing login flow.
internal sealed record EmailOtpStepUpScope(string SessionId, long ActorId, long AuthVersion,
    string Operation, long TargetId, string IntentDigest, DateTimeOffset ExpiresAt, bool IsInitialization = false)
{
    public override string ToString() => nameof(EmailOtpStepUpScope);
}

internal sealed record EmailOtpResult(EmailOtpStatus Status, string? ChallengeId = null)
{
    internal object? Proof { get; init; }
    internal int ExpiresInSeconds { get; init; }
    internal int RetryAfterSeconds { get; init; }
}

internal sealed record EmailOtpAccount(long Id, string Username, bool Active, string? Email,
    DateTime? VerifiedAt, string? PrimaryRole, long? SecondaryRoleId, string? SecondaryRole, long AuthVersion = 1,
    bool PasswordInitialized = false, bool DevelopmentAdmitted = false)
{
    internal bool IsInitializationEligible => Id > 0 && AuthVersion is > 0 and < long.MaxValue && !Active &&
        !PasswordInitialized && !DevelopmentAdmitted && VerifiedAt is null && IsRole(PrimaryRole) &&
        (SecondaryRoleId.HasValue ? IsRole(SecondaryRole) && PrimaryRole != SecondaryRole : SecondaryRole is null) &&
        GmailSmtpOptions.Mailbox(Email) is not null &&
        !string.Equals(Username, "dev_uploader", StringComparison.OrdinalIgnoreCase);

    internal bool IsEmailReverificationEligible => Id > 0 && AuthVersion is > 0 and < long.MaxValue &&
        VerifiedAt is null && IsRole(PrimaryRole) &&
        (SecondaryRoleId.HasValue ? IsRole(SecondaryRole) && PrimaryRole != SecondaryRole : SecondaryRole is null) &&
        GmailSmtpOptions.Mailbox(Email) is not null &&
        !string.Equals(Username, "dev_uploader", StringComparison.OrdinalIgnoreCase);

    internal bool IsEligibleForActivation(bool legacy) => (this with { Active = true }).IsEligible &&
        CanResetMfa(legacy);

    internal bool CanResetMfa(bool legacy) => (legacy || PasswordInitialized) &&
        GmailSmtpOptions.Mailbox(Email) is not null;

    internal bool IsEligibleFor(EmailOtpStepUpScope? scope) =>
        scope?.IsInitialization == true
            ? scope.TargetId == Id && (scope.Operation switch
            {
                "INITIAL_PASSWORD" => IsInitializationEligible,
                "EMAIL_REVERIFY" => IsEmailReverificationEligible,
                _ => false
            })
            : IsEligible;
    internal bool IsEligible => Id > 0 && AuthVersion > 0 && Active && !string.IsNullOrWhiteSpace(Username) &&
        !string.Equals(Username, "dev_uploader", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(Email) && VerifiedAt.HasValue && IsRole(PrimaryRole) &&
        (SecondaryRoleId.HasValue
            ? IsRole(SecondaryRole) && PrimaryRole != SecondaryRole
            : SecondaryRole == null);

    internal bool MatchesRoles(IReadOnlyList<string> roles) =>
        roles.Count == (SecondaryRoleId.HasValue ? 2 : 1) &&
        roles.Contains(PrimaryRole, StringComparer.Ordinal) &&
        (!SecondaryRoleId.HasValue || roles.Contains(SecondaryRole, StringComparer.Ordinal));

    private static bool IsRole(string? role) => role is "MEDICAL_REVIEWER" or "SYSTEM_ADMIN";

    public override string ToString() => nameof(EmailOtpAccount);
}

internal static class EmailOtpCode
{
    internal static string Generate() => Format(RandomNumberGenerator.GetInt32(1_000_000));
    internal static string Format(int number) => number.ToString("D6", CultureInfo.InvariantCulture);
    internal static bool IsValid(string? value) =>
        value is { Length: 6 } && value.All(c => c is >= '0' and <= '9');
}
