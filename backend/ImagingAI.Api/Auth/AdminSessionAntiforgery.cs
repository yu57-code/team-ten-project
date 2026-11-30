using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;

namespace ImagingAI.Api.Auth;

internal sealed class AdminSessionAntiforgery : IDisposable
{
    internal const string CookieName = "__Host-ImagingAI.AdminCsrf";
    internal const string HeaderName = "X-ADMIN-CSRF-TOKEN";

    private readonly ServiceProvider resources;
    private readonly IAntiforgery antiforgery;

    public AdminSessionAntiforgery(AuthProtection protection)
    {
        // The login and admin antiforgery services have independent options and protectors.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(protection.Provider.CreateProtector("ImagingAI.AdminCsrf.v1"));
        services.AddSingleton<IAntiforgeryAdditionalDataProvider, AdminSessionBinding>();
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
        if (!AuthRegistration.IsLocalHttps(context) || !SystemAdminAuthorization.TryGetActor(context.User, out _))
            throw new InvalidOperationException("A verified admin session is required.");
        return antiforgery.GetAndStoreTokens(context).RequestToken!;
    }

    internal async Task<bool> ValidateAsync(HttpContext context)
    {
        if (!AuthRegistration.IsLocalHttps(context) || !SystemAdminAuthorization.TryGetActor(context.User, out _) ||
            !context.Request.Headers.TryGetValue(HeaderName, out var tokens) ||
            tokens.Count != 1 || string.IsNullOrWhiteSpace(tokens[0]) ||
            !context.Request.Headers.TryGetValue("Origin", out var origins) || origins.Count != 1 ||
            !Uri.TryCreate(origins[0], UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            !new HostString(origin.Host, origin.Port).Equals(
                new HostString(context.Request.Host.Host, context.Request.Host.Port ?? 443)))
        {
            return false;
        }

        return await antiforgery.IsRequestValidAsync(context);
    }

    public void Dispose() => resources.Dispose();

    private sealed class AdminSessionBinding : IAntiforgeryAdditionalDataProvider
    {
        public string GetAdditionalData(HttpContext context) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                "admin:" + context.User.FindFirstValue(AuthRegistration.SessionClaim))));

        public bool ValidateAdditionalData(HttpContext context, string additionalData) =>
            string.Equals(GetAdditionalData(context), additionalData, StringComparison.Ordinal);
    }
}
