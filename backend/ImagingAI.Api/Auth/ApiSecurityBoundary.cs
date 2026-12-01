using ImagingAI.Api.Controllers;
using ImagingAI.Api.Services;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace ImagingAI.Api.Auth;

internal static class ApiSecurityBoundary
{
    private static readonly IReadOnlyDictionary<string, (string Method, string Action)> AuthRoutes =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["/api/auth/csrf"] = (HttpMethods.Get, nameof(AuthController.Csrf)),
            ["/api/auth/login"] = (HttpMethods.Post, nameof(AuthController.Login)),
            ["/api/auth/otp/verify"] = (HttpMethods.Post, nameof(AuthController.VerifyOtp)),
            ["/api/auth/otp/resend"] = (HttpMethods.Post, nameof(AuthController.ResendOtp)),
            ["/api/auth/select-role"] = (HttpMethods.Post, nameof(AuthController.SelectRole)),
            ["/api/auth/me"] = (HttpMethods.Get, nameof(AuthController.Me)),
            ["/api/auth/logout"] = (HttpMethods.Post, nameof(AuthController.Logout))
        };

    internal static void UseApiSecurityBoundary(this IApplicationBuilder app, bool developmentAuthEnabled) =>
        app.Use((context, next) =>
        {
            if (developmentAuthEnabled && AuthRegistration.IsLocalHttps(context) &&
                !context.Request.PathBase.HasValue &&
                ((HttpMethods.IsGet(context.Request.Method) && AdminUserReadEndpoints.IsAdminReadEndpoint(context)) ||
                 AdminUserWriteEndpoints.IsAllowed(context) || AccountInitializationEndpoints.IsAllowed(context)))
            {
                return next(context);
            }

            if (developmentAuthEnabled && AuthRegistration.IsLocalHttps(context) &&
                context.Request.Path.Value is { } path && AuthRoutes.TryGetValue(path, out var route) &&
                context.Request.Method == route.Method &&
                context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action &&
                action.ControllerTypeInfo.AsType() == typeof(AuthController) &&
                action.MethodInfo.Name == route.Action)
            {
                return next(context);
            }

            return WriteProblemAsync(context, StatusCodes.Status404NotFound, "not_found");
        });

    internal static Task WriteProblemAsync(HttpContext context, int status, string code)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(AuthRegistration.Problem(status, code), options: null,
            contentType: "application/problem+json", cancellationToken: context.RequestAborted);
    }
}
