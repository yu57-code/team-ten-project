using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;

namespace ImagingAI.Api.Auth;

internal sealed class ReviewerSessionAntiforgery : IDisposable
{
    internal const string CookieName = "__Host-ImagingAI.ReviewerCsrf";
    internal const string HeaderName = "X-REVIEWER-CSRF-TOKEN";

    private readonly ServiceProvider resources;
    private readonly IAntiforgery antiforgery;

    public ReviewerSessionAntiforgery(AuthProtection protection)
    {
        // The login and reviewer antiforgery services have independent options and protectors.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(protection.Provider.CreateProtector("ImagingAI.ReviewerCsrf.v1"));
        services.AddSingleton<IAntiforgeryAdditionalDataProvider, ReviewerSessionBinding>();
        services.AddAntiforgery(options =>
        {
            options.HeaderName = HeaderName;
            options.Cookie.Name = CookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
        });
        resources = services.BuildServiceProvider();
        antiforgery = resources.GetRequiredService<IAntiforgery>();
    }

    internal string Issue(HttpContext context)
    {
        if (!AuthRegistration.IsLocalHttps(context) || MedicalReviewerAuthorization.GetActor(context.User) is null)
            throw new InvalidOperationException("A verified reviewer session is required.");
        return antiforgery.GetAndStoreTokens(context).RequestToken!;
    }

    internal async Task<bool> ValidateAsync(HttpContext context)
    {
        if (!AuthRegistration.IsLocalHttps(context) || MedicalReviewerAuthorization.GetActor(context.User) is null ||
            !context.Request.Headers.TryGetValue(HeaderName, out var tokens) ||
            tokens.Count != 1 || string.IsNullOrWhiteSpace(tokens[0]) ||
            !HasSameOrigin(context) || HttpMethods.IsGet(context.Request.Method) ||
            HttpMethods.IsHead(context.Request.Method) || HttpMethods.IsOptions(context.Request.Method) ||
            HttpMethods.IsTrace(context.Request.Method))
        {
            return false;
        }

        return await antiforgery.IsRequestValidAsync(context);
    }

    internal static bool HasSameOrigin(HttpContext context) =>
        context.Request.Headers.TryGetValue("Origin", out var origins) && origins.Count == 1 &&
        Uri.TryCreate(origins[0], UriKind.Absolute, out var origin) &&
        origin.Scheme == Uri.UriSchemeHttps && origin.UserInfo.Length == 0 &&
        origin.PathAndQuery == "/" && origin.Fragment.Length == 0 &&
        new HostString(origin.Host, origin.Port).Equals(
            new HostString(context.Request.Host.Host, context.Request.Host.Port ?? 443));

    public void Dispose() => resources.Dispose();

    private sealed class ReviewerSessionBinding : IAntiforgeryAdditionalDataProvider
    {
        public string GetAdditionalData(HttpContext context) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                "reviewer:" + context.User.FindFirstValue(AuthRegistration.SessionClaim))));

        public bool ValidateAdditionalData(HttpContext context, string additionalData) =>
            string.Equals(GetAdditionalData(context), additionalData, StringComparison.Ordinal);
    }
}
