using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace ImagingAI.Api.Auth;

internal static class SystemAdminAuthorization
{
    internal const string PolicyName = "SystemAdminPolicy";

    internal static IServiceCollection AddSystemAdminAuthorization(this IServiceCollection services)
    {
        services.AddAuthorization(options => options.AddPolicy(PolicyName, policy =>
        {
            policy.AddAuthenticationSchemes(AuthRegistration.Scheme);
            policy.RequireAuthenticatedUser();
            policy.AddRequirements(new SystemAdminRequirement());
        }));
        services.AddSingleton<IAuthorizationHandler, SystemAdminHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, SystemAdminResultHandler>();
        return services;
    }

    internal static bool TryGetActor(ClaimsPrincipal principal, out long userId)
    {
        userId = 0;
        if (principal.Identities.Count() != 1 ||
            principal.Identity is not { IsAuthenticated: true, AuthenticationType: AuthRegistration.Scheme })
            return false;

        var ids = principal.FindAll(ClaimTypes.NameIdentifier).ToArray();
        var sessions = principal.FindAll(AuthRegistration.SessionClaim).ToArray();
        return ids.Length == 1 &&
            long.TryParse(ids[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out userId) && userId > 0 &&
            sessions.Length == 1 && !string.IsNullOrEmpty(sessions[0].Value) &&
            principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value).SequenceEqual(["SYSTEM_ADMIN"]) &&
            principal.FindAll("amr").Select(claim => claim.Value).SequenceEqual(["pwd", "email_otp"]);
    }

    private sealed class SystemAdminRequirement : IAuthorizationRequirement;

    private sealed class SystemAdminHandler : AuthorizationHandler<SystemAdminRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, SystemAdminRequirement requirement)
        {
            if (TryGetActor(context.User, out _))
                context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }

    private sealed class SystemAdminResultHandler : IAuthorizationMiddlewareResultHandler
    {
        private readonly AuthorizationMiddlewareResultHandler fallback = new();

        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
            PolicyAuthorizationResult result)
        {
            if (!policy.Requirements.OfType<SystemAdminRequirement>().Any())
                return fallback.HandleAsync(next, context, policy, result);

            context.Response.Headers.CacheControl = "no-store";
            return AuthRegistration.IsAccountStoreUnavailable(context)
                ? ApiSecurityBoundary.WriteProblemAsync(context, 503, "account_store_unavailable")
                : fallback.HandleAsync(next, context, policy, result);
        }
    }
}
