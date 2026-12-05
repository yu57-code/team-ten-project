using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;

namespace ImagingAI.Api.Auth;

internal static class MedicalReviewerAuthorization
{
    internal const string PolicyName = "MedicalReviewerPolicy";

    internal static IServiceCollection AddMedicalReviewerAuthorization(this IServiceCollection services)
    {
        services.AddAuthorization(options => options.AddPolicy(PolicyName, policy =>
        {
            policy.AddAuthenticationSchemes(AuthRegistration.Scheme);
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => GetActor(context.User) is not null);
        }));
        return services;
    }

    internal static Actor? GetActor(ClaimsPrincipal principal) => Actor.FromPrincipal(principal);

    internal sealed class Actor
    {
        private Actor(long userId) => UserId = userId;
        internal long UserId { get; }

        internal static Actor? FromPrincipal(ClaimsPrincipal principal)
        {
            if (principal.Identities.Count() != 1 ||
                principal.Identity is not { IsAuthenticated: true, AuthenticationType: AuthRegistration.Scheme })
                return null;

            var ids = principal.FindAll(ClaimTypes.NameIdentifier).ToArray();
            var sessions = principal.FindAll(AuthRegistration.SessionClaim).ToArray();
            return ids.Length == 1 &&
                long.TryParse(ids[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) && userId > 0 &&
                sessions.Length == 1 && !string.IsNullOrEmpty(sessions[0].Value) &&
                principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value).SequenceEqual(["MEDICAL_REVIEWER"]) &&
                principal.FindAll("amr").Select(claim => claim.Value).SequenceEqual(["pwd", "email_otp"])
                ? new Actor(userId)
                : null;
        }
    }
}
