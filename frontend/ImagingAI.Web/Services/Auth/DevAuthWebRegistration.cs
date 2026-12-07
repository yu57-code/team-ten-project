using Yarp.ReverseProxy.Configuration;
using Microsoft.AspNetCore.Authentication;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using ImagingAI.Web.Services.Api;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static ImagingAI.Web.Services.Auth.DevAuthIdentityHandler;

namespace ImagingAI.Web.Services.Auth;

public static class DevAuthWebRegistration
{
    public sealed class EnabledMode;

    public const string IdentityPath = "/login?view=identity";
    private const string SecurityStepRoute = "/api/admin/users/{userId:long:min(1)}/step-up";
    private const string UploadStatusRoute = "/api/reviewer/uploads/{reportId:long:min(1)}/status";
    private const string DashboardCaseRoute = "/api/dashboard/cases/{caseId:long:min(1)}";
    private const string ExceptionDetailRoute = "/api/exceptions/{id:long:min(1)}";
    private const string ExceptionEvidenceRoute = ExceptionDetailRoute + "/evidence";
    private const string ExceptionOriginalRoute = ExceptionDetailRoute + "/original-file";
    private const string ExceptionCorrectionRoute = ExceptionDetailRoute + "/resolve";
    private const string ExceptionRevalidationRoute = ExceptionDetailRoute + "/revalidate";
    private const string ExceptionClosureRoute = ExceptionDetailRoute + "/unresolvable";
    private const string ReviewerPageImageRoute = "/api/ocr/reviews/{caseId:long:min(1)}/pages/{pageNumber:int:min(1)}/image";
    private const string ReviewerDetailRoute = "/api/ocr/reviews/{caseId:long:min(1)}";
    private const string ReviewerDraftRoute = ReviewerDetailRoute + "/draft";
    private const string ReviewerSubmitRoute = ReviewerDetailRoute + "/submit";
    private const string ReviewerReturnRoute = ReviewerDetailRoute + "/return";
    private const string DevAiParseRoute = "/api/dev/ai-parse/{caseId:long:min(1)}";
    private const string StructuredOutputsRoute = "/api/reviewer/structured-outputs";
    private const string StructuredOutputDetailRoute = StructuredOutputsRoute + "/{reportId:long:min(1)}";
    private const string StructuredOutputFhirRoute = StructuredOutputDetailRoute + "/versions/{version:int:min(1)}/fhir";
    private const string ReviewerAuditDetailRoute = "/api/reviewer/audit/{id:long:min(1)}";
    private const string SecurityWriteRoute = "/api/admin/users/{userId:long:min(1)}/security";

    private static bool IsEnabled(IHostEnvironment environment, IConfiguration configuration) =>
        environment.IsDevelopment() &&
        string.Equals(configuration["Auth:EnableDevelopmentLogin"], "true", StringComparison.OrdinalIgnoreCase);

    public static bool AddDevelopmentWebIdentity(this IServiceCollection services, IHostEnvironment environment,
        IConfiguration configuration)
    {
        if (!IsEnabled(environment, configuration))
            return false;

        // Interactive component descriptors from Mock instances must not be accepted by this host.
        // The backend owns and validates its own login cookie and uses its own key ring.
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<EnabledMode>();
        services.AddScoped<ApiAuthService>();
        services.AddScoped<DevAuthFlow>();
        services.AddAuthentication(options =>
        {
            // The named scheme is selected explicitly by the Web identity boundary.
            AppContext.SetSwitch("Microsoft.AspNetCore.Authentication.SuppressAutoDefaultScheme", true);
        }).AddScheme<AuthenticationSchemeOptions, DevAuthIdentityHandler>(SchemeName, _ => { });
        services.AddCascadingAuthenticationState();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<DevAuthStateProvider>();
        services.AddScoped<AuthenticationStateProvider>(scope => scope.GetRequiredService<DevAuthStateProvider>());
        services.AddScoped<CircuitHandler, DevAuthCircuitHandler>();
        services.AddHttpClient<DevAuthIdentityClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 16 * 1024;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        })
        .RemoveAllLoggers();
        return true;
    }

    public static void UseDevelopmentWebLoopback(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (!IsLocalHttps(context))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });

    public static void UseDevelopmentWebIdentity(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var page = DevAuthPagePolicy.FromHttpRequest(request);
            if (page.Kind != DevAuthPagePolicy.PageKind.Unknown &&
                (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
            {
                if (page.Kind == DevAuthPagePolicy.PageKind.Initialization && !InitializationEnabled(context))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await AuthorizePage(context, next, page);
                return;
            }

            if (IsInteractiveTransport(context) && IsSameOrigin(request))
            {
                if (request.Path == "/_blazor")
                    await ContinueWithIdentity(context, next);
                else
                    await next(context);
                return;
            }

            // .NET 8 maps this script as an endpoint, after static-file middleware.
            if (request.Path == "/_framework/blazor.web.js" &&
                (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
            {
                await next(context);
                return;
            }

            if (IsAuthProxyRequest(context.Request))
            {
                await next(context);
                return;
            }

            // This stage exposes only the isolated root and the authentication endpoints.
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });

    private static async Task AuthorizePage(HttpContext context, RequestDelegate next, DevAuthPagePolicy.Target page)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!page.IsOpen)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var identity = await context.AuthenticateAsync(SchemeName);
        var verified = identity.Principal as RequestPrincipal;
        var unavailable = identity.Failure is { Message: not "Development identity rejected." };
        switch (DevAuthPagePolicy.Evaluate(page, verified, identityUnavailable: unavailable))
        {
            case DevAuthPagePolicy.Decision.Allow:
                if (verified is not null && DevAuthPagePolicy.TrustedRole(verified) is not null)
                {
                    context.User = verified;
                    if (page.Kind == DevAuthPagePolicy.PageKind.Identity)
                    {
                        var destination = GetPostLoginDestination(verified);
                        if (destination != IdentityPath)
                        {
                            context.Response.Redirect(destination);
                            return;
                        }
                    }
                }
                context.Items[typeof(DevAuthPagePolicy)] =
                    page.Kind == DevAuthPagePolicy.PageKind.Identity ? IdentityPath : page.Path;
                await next(context);
                break;
            case DevAuthPagePolicy.Decision.LoginRequired:
                context.Response.Redirect("/login");
                break;
            case DevAuthPagePolicy.Decision.Forbidden:
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                break;
            case DevAuthPagePolicy.Decision.Unavailable:
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                break;
            default:
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
    }

    public static string GetPostLoginDestination(ClaimsPrincipal user)
    {
        var home = DevAuthPagePolicy.TrustedRole(user) switch
        {
            nameof(Models.UserRole.MEDICAL_REVIEWER) => "/reviewer",
            nameof(Models.UserRole.SYSTEM_ADMIN) => "/admin",
            _ => null
        };
        if (home is null)
            return IdentityPath;

        var target = DevAuthPagePolicy.Resolve(home, null);
        return DevAuthPagePolicy.Evaluate(target, user) == DevAuthPagePolicy.Decision.Allow
            ? target.Path : IdentityPath;
    }

    private static async Task ContinueWithIdentity(HttpContext context, RequestDelegate next)
    {
        context.Response.Headers.CacheControl = "no-store";
        var result = await context.AuthenticateAsync(SchemeName);
        if (result.Succeeded)
            context.User = result.Principal!;

        await next(context);
    }

    private static bool IsInteractiveTransport(HttpContext context)
    {
        var request = context.Request;
        return (request.Path == "/_blazor/negotiate" && HttpMethods.IsPost(request.Method)) ||
            (request.Path == "/_blazor/initializers" && HttpMethods.IsGet(request.Method)) ||
            (request.Path == "/_blazor" && (HttpMethods.IsGet(request.Method) ||
                HttpMethods.IsPost(request.Method) || HttpMethods.IsDelete(request.Method) ||
                (HttpMethods.IsConnect(request.Method) &&
                    context.Features.Get<IHttpExtendedConnectFeature>() is { IsExtendedConnect: true, Protocol: "websocket" })));
    }

    private static bool IsSameOrigin(HttpRequest request)
    {
        if (request.Headers.TryGetValue("Origin", out var origin))
        {
            return origin.Count == 1 && Uri.TryCreate(origin[0], UriKind.Absolute, out var source) &&
                source.Scheme == Uri.UriSchemeHttps && source.UserInfo.Length == 0 &&
                source.PathAndQuery == "/" && source.Fragment.Length == 0 &&
                new HostString(source.Host, source.Port).Equals(
                    new HostString(request.Host.Host, request.Host.Port ?? 443));
        }

        // Browser same-origin GETs can omit Origin, including the SignalR initializer request.
        return request.Headers.TryGetValue("Sec-Fetch-Site", out var site) &&
            site.Count == 1 && site[0] == "same-origin";
    }

    internal const string AuthProxyCluster = "phase52-auth";
    internal static IReadOnlyList<RouteConfig> AuthProxyRoutes { get; } =
    [
        AuthRoute("/api/auth/csrf", HttpMethods.Get),
        AuthRoute("/api/auth/login", HttpMethods.Post),
        AuthRoute("/api/auth/otp/verify", HttpMethods.Post),
        AuthRoute("/api/auth/otp/resend", HttpMethods.Post),
        AuthRoute("/api/auth/select-role", HttpMethods.Post),
        AuthRoute("/api/auth/me", HttpMethods.Get),
        AuthRoute("/api/auth/logout", HttpMethods.Post),
        AuthRoute("/api/reviewer/csrf", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/upload", HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute("/api/reviewer/uploads/report-types", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(UploadStatusRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/dashboard/cases", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(DashboardCaseRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/dashboard/stats", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/exceptions", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/exceptions/summary", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ExceptionDetailRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ExceptionEvidenceRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ExceptionOriginalRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ExceptionCorrectionRoute, HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute(ExceptionRevalidationRoute, HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute(ExceptionClosureRoute, HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute("/api/ocr/reviews/pending-ids", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/ocr/reviews/pending-summaries", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ReviewerPageImageRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ReviewerDetailRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(StructuredOutputsRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(StructuredOutputDetailRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(StructuredOutputFhirRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/reviewer/history", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute("/api/reviewer/audit", HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ReviewerAuditDetailRoute, HttpMethods.Get, preserveOriginalHost: true),
        AuthRoute(ReviewerDraftRoute, HttpMethods.Put, preserveOriginalHost: true),
        AuthRoute(ReviewerSubmitRoute, HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute(ReviewerReturnRoute, HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute(DevAiParseRoute, HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute("/api/admin/users", HttpMethods.Get),
        AuthRoute("/api/admin/users/{userId}", HttpMethods.Get),
        AuthRoute("/api/admin/roles", HttpMethods.Get),
        AdminWriteRoute("/api/admin/csrf", HttpMethods.Get),
        AdminWriteRoute("/api/admin/users/create-step-up", HttpMethods.Post),
        AdminWriteRoute("/api/admin/users/create-step-up/verify", HttpMethods.Post),
        AdminWriteRoute("/api/admin/users", HttpMethods.Post),
        AdminWriteRoute("/api/admin/users/{userId:long:min(1)}", HttpMethods.Put),
        AdminWriteRoute(SecurityStepRoute, HttpMethods.Post),
        AdminWriteRoute(SecurityWriteRoute, HttpMethods.Put),
        AuthRoute("/api/account-initialization/csrf", HttpMethods.Get),
        AuthRoute("/api/account-initialization/challenge", HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute("/api/account-initialization/verify", HttpMethods.Post, preserveOriginalHost: true),
        AuthRoute("/api/account-initialization/complete", HttpMethods.Post, preserveOriginalHost: true)
    ];

    private static RouteConfig AdminWriteRoute(string path, string method) =>
        AuthRoute(path, method, preserveOriginalHost: true);

    private static RouteConfig AuthRoute(string path, string method, bool preserveOriginalHost = false) => new()
    {
        RouteId = method + ":" + path,
        ClusterId = AuthProxyCluster,
        Match = new() { Path = path, Methods = [method] },
        Transforms =
        [
            new Dictionary<string, string> { ["X-Forwarded"] = "Off" },
            new Dictionary<string, string> { ["RequestHeaderRemove"] = "Forwarded" },
            .. (preserveOriginalHost
                ? new[] { new Dictionary<string, string> { ["RequestHeaderOriginalHost"] = "true" } }
                : [])
        ]
    };

    private static bool IsAuthProxyRequest(HttpRequest request)
    {
        if (request.PathBase.HasValue) return false;
        var path = (request.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        return AuthProxyRoutes.Any(route =>
            (string.Equals(request.Path.Value, route.Match.Path, StringComparison.OrdinalIgnoreCase) ||
             (route.Match.Path is "/api/admin/users/{userId}" or "/api/admin/users/{userId:long:min(1)}" or
                 SecurityStepRoute or SecurityWriteRoute or UploadStatusRoute or DashboardCaseRoute or ExceptionDetailRoute or
                 ExceptionEvidenceRoute or ExceptionOriginalRoute or ExceptionCorrectionRoute or ExceptionRevalidationRoute or ExceptionClosureRoute or
                 ReviewerPageImageRoute or ReviewerDetailRoute or ReviewerDraftRoute or ReviewerSubmitRoute or ReviewerReturnRoute or DevAiParseRoute or
                 StructuredOutputDetailRoute or StructuredOutputFhirRoute or ReviewerAuditDetailRoute &&
              path == route.Match.Path)) &&
            string.Equals(request.Method, route.Match.Methods![0], StringComparison.Ordinal) &&
            (!route.Match.Path!.StartsWith("/api/account-initialization/", StringComparison.Ordinal) ||
             InitializationEnabled(request.HttpContext)) &&
            (!IsAdminWriteRoute(route) || request.HttpContext.RequestServices
                .GetRequiredService<IConfiguration>().GetValue<bool>("AdminUsers:EnableWrites")) &&
            (route.Match.Path is not (SecurityStepRoute or SecurityWriteRoute) || request.HttpContext.RequestServices
                .GetRequiredService<IConfiguration>().GetValue<bool>("AdminUsers:EnableLifecycle")));
    }

    internal static bool InitializationEnabled(HttpContext context) =>
        context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("AdminUsers:EnableInitialization");

    private static bool IsAdminWriteRoute(RouteConfig route) =>
        route.Match.Path!.StartsWith("/api/admin/", StringComparison.Ordinal) &&
        (route.Match.Methods![0] != HttpMethods.Get || route.Match.Path == "/api/admin/csrf");
}
