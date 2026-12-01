using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;

namespace ImagingAI.Api.Auth;

internal sealed class AccountInitializationAntiforgery : IDisposable
{
    private const string BrowserCookie = "__Host-ImagingAI.Initialization";
    private const string Header = "X-INITIALIZATION-CSRF-TOKEN";
    private readonly ServiceProvider resources;
    private readonly IAntiforgery antiforgery;

    public AccountInitializationAntiforgery(AuthProtection protection)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(protection.Provider.CreateProtector("ImagingAI.InitializationCsrf.v1"));
        services.AddAntiforgery(options =>
        {
            options.HeaderName = Header;
            options.Cookie.Name = "__Host-ImagingAI.InitializationCsrf";
            options.Cookie.Path = "/";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.HttpOnly = true;
        });
        resources = services.BuildServiceProvider();
        antiforgery = resources.GetRequiredService<IAntiforgery>();
    }

    internal string Issue(HttpContext context)
    {
        if (Browser(context) is null)
            context.Response.Cookies.Append(BrowserCookie, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                new CookieOptions { Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict });
        return antiforgery.GetAndStoreTokens(context).RequestToken!;
    }

    internal async Task<string?> ValidateAsync(HttpContext context)
    {
        if (!AuthRegistration.IsLocalHttps(context) || Browser(context) is not { } browser ||
            !context.Request.Headers.TryGetValue(Header, out var tokens) || tokens.Count != 1 ||
            string.IsNullOrWhiteSpace(tokens[0]) ||
            !context.Request.Headers.TryGetValue("Origin", out var origins) || origins.Count != 1 ||
            !Uri.TryCreate(origins[0], UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            !new HostString(origin.Host, origin.Port).Equals(
                new HostString(context.Request.Host.Host, context.Request.Host.Port ?? 443)))
            return null;
        return await antiforgery.IsRequestValidAsync(context) ? browser : null;
    }

    private static string? Browser(HttpContext context) =>
        context.Request.Cookies[BrowserCookie] is { Length: 64 } value && value.All(Uri.IsHexDigit) ? value : null;

    public void Dispose() => resources.Dispose();
}
