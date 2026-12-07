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
                 AdminUserWriteEndpoints.IsAllowed(context) || AccountInitializationEndpoints.IsAllowed(context) ||
                 ReviewerSecurityEndpoints.IsAllowed(context) || IsReviewerUpload(context) || IsReviewerDashboard(context) ||
                 IsReviewerExceptionRead(context) || IsReviewerCorrection(context) || IsReviewerPendingRead(context) ||
                 IsReviewerReviewWrite(context) || ReviewerStructuredOutputEndpoints.IsAllowed(context) ||
                 ReviewerActivityEndpoints.IsAllowed(context) || DevAiParseEndpoints.IsAllowed(context)))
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

    private static bool IsReviewerCorrection(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action ||
            action.ControllerTypeInfo.AsType() != typeof(ExceptionsController))
            return false;
        var suffix = action.MethodInfo.Name switch
        {
            nameof(ExceptionsController.Resolve) => "resolve",
            nameof(ExceptionsController.RevalidateReviewer) => "revalidate",
            nameof(ExceptionsController.CloseReviewer) => "unresolvable",
            _ => null
        };
        if (suffix is null || context.Request.Path != $"/api/exceptions/{context.Request.RouteValues["id"]}/{suffix}")
            return false;
        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private static bool IsReviewerPendingRead(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action ||
            action.ControllerTypeInfo.AsType() != typeof(OcrReviewsController))
            return false;
        var path = action.MethodInfo.Name switch
        {
            nameof(OcrReviewsController.GetPendingIds) => "/api/ocr/reviews/pending-ids",
            nameof(OcrReviewsController.GetPendingSummaries) => "/api/ocr/reviews/pending-summaries",
            nameof(OcrReviewsController.GetReviewerDetail) => $"/api/ocr/reviews/{context.Request.RouteValues["caseId"]}",
            nameof(OcrReviewsController.GetReviewerPageImage) =>
                $"/api/ocr/reviews/{context.Request.RouteValues["caseId"]}/pages/{context.Request.RouteValues["pageNumber"]}/image",
            _ => null
        };
        if (path is null || context.Request.Path != path) return false;
        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private static bool IsReviewerReviewWrite(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action ||
            action.ControllerTypeInfo.AsType() != typeof(OcrReviewsController))
            return false;
        var expected = action.MethodInfo.Name switch
        {
            nameof(OcrReviewsController.SaveDraft) => (HttpMethods.Put, $"/api/ocr/reviews/{context.Request.RouteValues["caseId"]}/draft"),
            nameof(OcrReviewsController.SubmitReview) => (HttpMethods.Post, $"/api/ocr/reviews/{context.Request.RouteValues["caseId"]}/submit"),
            nameof(OcrReviewsController.ReturnToException) => (HttpMethods.Post, $"/api/ocr/reviews/{context.Request.RouteValues["caseId"]}/return"),
            _ => (string.Empty, string.Empty)
        };
        if (expected.Item1.Length == 0 || context.Request.Method != expected.Item1 || context.Request.Path != expected.Item2)
            return false;
        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private static bool IsReviewerExceptionRead(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action ||
            action.ControllerTypeInfo.AsType() != typeof(ExceptionsController))
            return false;
        var path = action.MethodInfo.Name switch
        {
            nameof(ExceptionsController.GetOpenExceptions) => "/api/exceptions",
            nameof(ExceptionsController.GetSummary) => "/api/exceptions/summary",
            nameof(ExceptionsController.GetById) => $"/api/exceptions/{context.Request.RouteValues["id"]}",
            nameof(ExceptionsController.GetEvidence) => $"/api/exceptions/{context.Request.RouteValues["id"]}/evidence",
            nameof(ExceptionsController.GetOriginalFile) => $"/api/exceptions/{context.Request.RouteValues["id"]}/original-file",
            _ => null
        };
        if (path is null || context.Request.Path != path) return false;
        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private static bool IsReviewerDashboard(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action ||
            action.ControllerTypeInfo.AsType() != typeof(DashboardController))
            return false;
        var path = action.MethodInfo.Name switch
        {
            nameof(DashboardController.GetCases) => "/api/dashboard/cases",
            nameof(DashboardController.GetStats) => "/api/dashboard/stats",
            nameof(DashboardController.GetCase) => $"/api/dashboard/cases/{context.Request.RouteValues["caseId"]}",
            _ => null
        };
        if (path is null || context.Request.Path != path) return false;
        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    private static bool IsReviewerUpload(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/api/upload" ||
            context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action ||
            action.ControllerTypeInfo.AsType() != typeof(UploadController) || action.MethodInfo.Name != nameof(UploadController.Upload))
            return false;

        context.Response.Headers.CacheControl = "no-store";
        return true;
    }

    internal static Task WriteProblemAsync(HttpContext context, int status, string code)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(AuthRegistration.Problem(status, code), options: null,
            contentType: "application/problem+json", cancellationToken: context.RequestAborted);
    }
}
